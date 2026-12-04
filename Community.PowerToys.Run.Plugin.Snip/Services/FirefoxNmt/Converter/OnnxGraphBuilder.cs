// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Buffers.Binary;
using FirefoxNmt.Internal;

namespace FirefoxNmt.Converter;

public enum QuantizationMode
{
    Fp32,
    QDecoder,
    QAll
}

/// <summary>
/// Pure C# Marian-to-ONNX graph builder and quantizer (replaces graph.ts + protobufjs).
/// </summary>
public static class OnnxGraphBuilder
{
    public static byte[] Build(ModelRelease release, QuantizationMode mode = QuantizationMode.QAll, bool shortlist = true)
    {
        var weights = release.Weights;
        var c = release.Config;

        int dim = GetInt(c, "dim-emb");
        int heads = GetInt(c, "transformer-heads");
        int encDepth = GetInt(c, "enc-depth");
        int decDepth = GetInt(c, "dec-depth");
        int ffnDepth = GetInt(c, "transformer-ffn-depth");
        bool tiedAll = GetBool(c, "tied-embeddings-all");
        string embName = tiedAll ? "Wemb" : "decoder_Wemb";

        if (!weights.TryGetValue(embName, out var emb) || emb.Dims.Length != 2 || emb.Dims[1] != dim || emb.Dims[0] < 9)
            throw new InvalidDataException("Invalid target embedding.");

        var root = new GraphDef("mozilla_release_greedy");
        var serial = new SerialCounter();
        var b = new Builder(root, root, serial, dim, heads, decDepth, ffnDepth, embName, weights, mode, shortlist);

        foreach (string name in weights.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var w = weights[name];
            float[] values = w.Values;
            if (name == "decoder_ff_logit_out_b")
            {
                values = (float[])values.Clone();
                if (values.Length < 2) throw new InvalidDataException("Invalid output bias.");
                values[1] = float.NegativeInfinity;
            }
            root.Initializer.Add(TensorDef.FromFloats(name, w.Dims, values));
        }

        var frequency = new float[dim];
        var offsets = new float[dim];
        for (int i = 0; i < dim; i++)
        {
            frequency[i] = MathF.Pow(1e-4f, (i % (dim / 2)) / (float)(dim / 2 - 1));
            offsets[i] = MathF.Floor(i / (float)(dim / 2)) * MathF.PI / 2f;
        }
        root.Initializer.Add(TensorDef.FromFloats("position_frequency", [dim], frequency));
        root.Initializer.Add(TensorDef.FromFloats("position_offset", [dim], offsets));

        if (!shortlist)
        {
            int n = emb.Dims[0];
            var pt = new float[emb.Values.Length];
            for (int i = 0; i < n; i++)
                for (int j = 0; j < dim; j++)
                    pt[j * n + i] = emb.Values[i * dim + j];

            if (mode == QuantizationMode.Fp32)
            {
                root.Initializer.Add(TensorDef.FromFloats("projection_T", [dim, n], pt));
            }
            else
            {
                var (packed, scales) = Quantize4(pt, dim, n);
                root.Initializer.Add(new TensorDef("projection_Q4", [n, (dim + 63) / 64, 32], 2, packed));
                root.Initializer.Add(TensorDef.FromFloats("projection_scales", [n, (dim + 63) / 64], scales));
            }
        }

        root.Input.Add(ValueDef.Tensor("X", 7, -1));
        root.Input.Add(ValueDef.Tensor("eos_id", 7, 1));
        root.Output.Add(ValueDef.Tensor("Y", 7, -1));

        if (shortlist)
        {
            root.Input.Add(ValueDef.Tensor("candidate_ids", 7, -1));
            string selected = b.Node("Gather", [embName, "candidate_ids"], AttrDef.Int("axis", 0));
            var tNode = b.AddNode("Transpose", [selected], "shortlist_projection_T", AttrDef.Ints("perm", 1, 0));
            _ = tNode;
            b.AddNode("Gather", ["decoder_ff_logit_out_b", "candidate_ids"], "shortlist_bias", AttrDef.Int("axis", 1));
        }

        string length = b.Squeeze(b.Op("Shape", "X"), 0);
        string pos = b.Node("Cast", [b.Op("Range", b.Icon([], 0), length, b.Icon([], 1))], AttrDef.Int("to", 1));
        pos = b.Unsqueeze(pos, 1);
        string x = b.Node("Gather", [tiedAll ? embName : "encoder_Wemb", "X"], AttrDef.Int("axis", 0));
        x = b.Position(b.Reshape(x, 1, 1, -1, dim), pos);

        for (int i = 1; i <= encDepth; i++)
        {
            string p = $"encoder_l{i}_self";
            string k = b.Transpose(b.Heads(b.Linear(x, p + "_Wk", p + "_bk")), 0, 1, 3, 2);
            string v = b.Heads(b.Linear(x, p + "_Wv", p + "_bv"));
            x = b.Ffn(b.Attention(x, p, k, v), $"encoder_l{i}_ffn");
        }
        b.AddNode("Identity", [x], "encoder_hidden");

        for (int i = 1; i <= decDepth; i++)
        {
            string p = $"decoder_l{i}_context";
            b.Keys.Add(b.Transpose(b.Heads(b.Linear(x, p + "_Wk", p + "_bk")), 0, 1, 3, 2));
            b.Vals.Add(b.Heads(b.Linear(x, p + "_Wv", p + "_bv")));
        }

        string zero = b.Fc([1, 1, 1, dim], new float[dim]);
        var (hidden, cells) = b.Decode(zero, b.Fc([], 0f), Enumerable.Repeat(zero, decDepth).ToArray());
        string first = b.Project(hidden);
        string eos = b.Squeeze("eos_id", 0);
        string condition = b.Op("Not", b.Op("Equal", first, eos));

        var body = new GraphDef("decode_loop");
        var bb = new Builder(body, root, serial, dim, heads, decDepth, ffnDepth, embName, weights, mode, shortlist);
        bb.Keys.AddRange(b.Keys);
        bb.Vals.AddRange(b.Vals);

        body.Input.Add(ValueDef.Tensor("iteration", 7));
        body.Input.Add(ValueDef.Tensor("condition", 9));
        body.Input.Add(ValueDef.Tensor("previous_token", 7));
        var states = Enumerable.Range(0, decDepth).Select(i => $"cell_{i}").ToArray();
        foreach (string s in states)
            body.Input.Add(ValueDef.Tensor(s, 1, 1, 1, 1, dim));

        string bx = bb.Node("Gather", [embName, bb.Unsqueeze("previous_token", 0)], AttrDef.Int("axis", 0));
        string bPos = bb.Node("Cast", [bb.Op("Add", "iteration", bb.Icon([], 1))], AttrDef.Int("to", 1));
        var (bh, bCells) = bb.Decode(bb.Reshape(bx, 1, 1, 1, dim), bPos, states);
        string token = bb.Project(bh);
        string cond = bb.Op("Not", bb.Op("Equal", token, eos));
        string scan = bb.Op("Identity", token);

        body.Output.Add(ValueDef.Tensor(cond, 9));
        body.Output.Add(ValueDef.Tensor(token, 7));
        foreach (string cs in bCells)
            body.Output.Add(ValueDef.Tensor(cs, 1, 1, 1, 1, dim));
        body.Output.Add(ValueDef.Tensor(scan, 7));

        var loopInputs = new List<string> { b.Op("Mul", length, b.Icon([], 3)), condition, first };
        loopInputs.AddRange(cells);
        var loopOutputs = new List<string> { "last_token" };
        loopOutputs.AddRange(Enumerable.Range(0, decDepth).Select(i => $"last_cell_{i}"));
        loopOutputs.Add("generated_tokens");

        root.Node.Add(new NodeDef("decode_loop", "Loop", loopInputs, loopOutputs, [AttrDef.Graph("body", body)]));
        b.AddNode("Concat", [b.Unsqueeze(first, 0), "generated_tokens"], "Y", AttrDef.Int("axis", 0));

        Prune(root);
        if (mode is QuantizationMode.QAll or QuantizationMode.QDecoder)
            DynamicInt8(root, mode);
        Check(root);

        return SerializeModel(root, hasMicrosoftDomain: mode != QuantizationMode.Fp32 && !shortlist);
    }

    public static (byte[] Packed, float[] Scales) Quantize4(float[] w, int k, int n)
    {
        int blocks = (k + 63) / 64;
        var packed = new byte[n * blocks * 32];
        var scales = new float[n * blocks];
        for (int col = 0; col < n; col++)
        {
            for (int block = 0; block < blocks; block++)
            {
                float lo = 0f, hi = 0f;
                for (int j = 0; j < 64 && block * 64 + j < k; j++)
                {
                    float v = w[(block * 64 + j) * n + col];
                    if (v < lo) lo = v;
                    if (v > hi) hi = v;
                }
                float scale = -(MathF.Abs(hi) > MathF.Abs(lo) ? hi : lo) / 8f;
                scales[col * blocks + block] = scale;
                float inverse = scale == 0f ? 0f : 1f / scale;
                for (int j = 0; j < 64; j++)
                {
                    float v = block * 64 + j < k ? w[(block * 64 + j) * n + col] : 0f;
                    int q = Math.Clamp((int)MathF.Round(v * inverse + 8f, MidpointRounding.AwayFromZero), 0, 15);
                    packed[(col * blocks + block) * 32 + (j >> 1)] |= (byte)(q << ((j & 1) * 4));
                }
            }
        }
        return (packed, scales);
    }

    private static (byte[] Raw, float Scale) QuantizeDynamicInt8(ReadOnlySpan<byte> rawFloatBytes)
    {
        int len = rawFloatBytes.Length / 4;
        float amax = 0f;
        for (int i = 0; i < len; i++)
        {
            float v = MathF.Abs(BinaryPrimitives.ReadSingleLittleEndian(rawFloatBytes.Slice(i * 4, 4)));
            if (v > amax) amax = v;
        }
        float scale = (amax * 2f) / 254f;
        if (scale < MathF.Pow(2f, -126)) scale = 1f;

        var raw = new byte[len];
        for (int i = 0; i < len; i++)
        {
            float v = BinaryPrimitives.ReadSingleLittleEndian(rawFloatBytes.Slice(i * 4, 4));
            int q = Math.Clamp((int)MathF.Round(v / scale, MidpointRounding.ToEven), -128, 127);
            raw[i] = unchecked((byte)(sbyte)q);
        }
        return (raw, scale);
    }

    private static void DynamicInt8(GraphDef root, QuantizationMode mode)
    {
        var initializers = root.Initializer.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var converted = new HashSet<string>(StringComparer.Ordinal);

        void Rewrite(GraphDef g)
        {
            var nodes = new List<NodeDef>(g.Node.Count);
            foreach (var node in g.Node)
            {
                foreach (var a in node.Attribute)
                    if (a.G is not null) Rewrite(a.G);

                string wName = node.Input.Count > 1 ? node.Input[1] : string.Empty;
                if (node.OpType != "MatMul"
                    || !initializers.TryGetValue(wName, out var w)
                    || w.DataType != 1
                    || (mode == QuantizationMode.QDecoder && !wName.StartsWith("decoder_", StringComparison.Ordinal)))
                {
                    nodes.Add(node);
                    continue;
                }

                string qName = wName + "_quantized", sName = wName + "_scale", zName = wName + "_zero_point";
                if (converted.Add(wName))
                {
                    var (q, scale) = QuantizeDynamicInt8(w.RawData!);
                    root.Initializer.Add(new TensorDef(qName, w.Dims, 3, q));
                    root.Initializer.Add(TensorDef.FromFloats(sName, [], [scale]));
                    root.Initializer.Add(new TensorDef(zName, [], 3, [0]));
                }

                string s = node.Name + "_int8";
                void Emit(string op, string[] ins, string[] outs, params AttrDef[] attrs)
                    => nodes.Add(new NodeDef(outs[0] + "_node", op, ins, outs, attrs));

                Emit("DynamicQuantizeLinear", [node.Input[0]], [s + "_a", s + "_s", s + "_z"]);
                Emit("MatMulInteger", [s + "_a", qName, s + "_z", zName], [s + "_acc"]);
                Emit("Cast", [s + "_acc"], [s + "_float"], AttrDef.Int("to", 1));
                Emit("Mul", [s + "_s", sName], [s + "_scale"]);
                Emit("Mul", [s + "_float", s + "_scale"], [.. node.Output]);
            }
            g.Node = nodes;
        }

        Rewrite(root);
        Prune(root);
    }

    private static HashSet<string> Prune(GraphDef g)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in g.Node)
        {
            foreach (string inp in n.Input) used.Add(inp);
            foreach (var a in n.Attribute)
                if (a.G is not null)
                    foreach (string s in Prune(a.G)) used.Add(s);
        }
        g.Initializer.RemoveAll(t => !used.Contains(t.Name));
        return used;
    }

    private static void Check(GraphDef g, HashSet<string>? outer = null)
    {
        var known = outer is not null ? new HashSet<string>(outer, StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in g.Initializer) known.Add(t.Name);
        foreach (var v in g.Input) known.Add(v.Name);

        foreach (var n in g.Node)
        {
            foreach (string s in n.Input)
                if (!string.IsNullOrEmpty(s) && !known.Contains(s))
                    throw new InvalidOperationException($"{n.Name}: missing input {s}");
            foreach (var a in n.Attribute)
                if (a.G is not null) Check(a.G, known);
            foreach (string s in n.Output) known.Add(s);
        }
        foreach (var v in g.Output)
            if (!known.Contains(v.Name))
                throw new InvalidOperationException($"Missing output {v.Name}");
    }

    private static byte[] SerializeModel(GraphDef root, bool hasMicrosoftDomain)
    {
        var w = new ProtobufWriter(1024 * 64);
        w.WriteInt64(1, 10); // ir_version
        w.WriteString(2, "firefoxnmt"); // producer_name
        w.WriteMessage(7, gw => WriteGraph(gw, root)); // graph
        w.WriteMessage(8, ow => { ow.WriteString(1, ""); ow.WriteInt64(2, 11); }); // opset "" = 11
        if (hasMicrosoftDomain)
            w.WriteMessage(8, ow => { ow.WriteString(1, "com.microsoft"); ow.WriteInt64(2, 1); });
        return w.ToArray();
    }

    private static void WriteGraph(ProtobufWriter w, GraphDef g)
    {
        foreach (var n in g.Node) w.WriteMessage(1, nw => WriteNode(nw, n));
        w.WriteString(2, g.Name);
        foreach (var t in g.Initializer) w.WriteMessage(5, tw => WriteTensor(tw, t));
        foreach (var v in g.Input) w.WriteMessage(11, vw => WriteValueInfo(vw, v));
        foreach (var v in g.Output) w.WriteMessage(12, vw => WriteValueInfo(vw, v));
    }

    private static void WriteNode(ProtobufWriter w, NodeDef n)
    {
        foreach (string inp in n.Input) w.WriteString(1, inp);
        foreach (string outp in n.Output) w.WriteString(2, outp);
        w.WriteString(3, n.Name);
        w.WriteString(4, n.OpType);
        foreach (var a in n.Attribute) w.WriteMessage(5, aw => WriteAttr(aw, a));
        if (!string.IsNullOrEmpty(n.Domain)) w.WriteString(7, n.Domain);
    }

    private static void WriteAttr(ProtobufWriter w, AttrDef a)
    {
        w.WriteString(1, a.Name);
        w.WriteInt32(20, a.Type);
        switch (a.Type)
        {
            case 1: w.WriteFloat(2, a.F); break;
            case 2: w.WriteInt64(3, a.I); break;
            case 5: w.WriteMessage(6, gw => WriteGraph(gw, a.G!)); break;
            case 7:
                foreach (long v in a.IntList!) w.WriteInt64(8, v);
                break;
        }
    }

    private static void WriteTensor(ProtobufWriter w, TensorDef t)
    {
        foreach (long d in t.Dims) w.WriteInt64(1, d);
        w.WriteInt32(2, t.DataType);
        if (t.Int64Data is not null)
            w.WritePackedInt64(7, t.Int64Data);
        w.WriteString(8, t.Name);
        if (t.RawData is not null)
            w.WriteBytes(9, t.RawData);
    }

    private static void WriteValueInfo(ProtobufWriter w, ValueDef v)
    {
        w.WriteString(1, v.Name);
        w.WriteMessage(2, tw => tw.WriteMessage(1, ttw =>
        {
            ttw.WriteInt32(1, v.ElemType);
            ttw.WriteMessage(2, sw =>
            {
                for (int i = 0; i < v.Dims.Length; i++)
                {
                    long d = v.Dims[i];
                    sw.WriteMessage(1, dw =>
                    {
                        if (d < 0) dw.WriteString(2, $"{v.Name}_d{i}");
                        else dw.WriteInt64(1, d);
                    });
                }
            });
        }));
    }

    private static int GetInt(Dictionary<string, object?> c, string key) => c.TryGetValue(key, out var v) && v is long l ? (int)l : 0;
    private static bool GetBool(Dictionary<string, object?> c, string key) => c.TryGetValue(key, out var v) && v is true;

    private sealed class SerialCounter { public int N; }

    private sealed class Builder(
        GraphDef g,
        GraphDef root,
        SerialCounter serial,
        int dim,
        int headsCount,
        int depth,
        int ffnDepth,
        string emb,
        Dictionary<string, ModelWeight> weights,
        QuantizationMode mode,
        bool shortlist)
    {
        public List<string> Keys { get; } = [];
        public List<string> Vals { get; } = [];

        public string Name(string s) => $"{s}_{++serial.N}";

        public string Node(string opType, string[] input, params AttrDef[] attrs)
        {
            string name = Name(opType);
            g.Node.Add(new NodeDef(name, opType, input, [name], attrs));
            return name;
        }

        public string AddNode(string opType, string[] input, string outputName, params AttrDef[] attrs)
        {
            string name = Name(opType);
            g.Node.Add(new NodeDef(name, opType, input, [outputName], attrs));
            return outputName;
        }

        public string Op(string op, params string[] input) => Node(op, input);

        public string Icon(int[] dims, params long[] int64Data)
        {
            string name = Name("ints");
            root.Initializer.Add(new TensorDef(name, dims, 7, Int64Data: int64Data));
            return name;
        }

        public string Fc(int[] dims, params float[] v)
        {
            string name = Name("floats");
            root.Initializer.Add(TensorDef.FromFloats(name, dims, v));
            return name;
        }

        public string Reshape(string x, params long[] dims) => Op("Reshape", x, Icon([dims.Length], dims));
        public string Transpose(string x, params long[] perm) => Node("Transpose", [x], AttrDef.Ints("perm", perm));
        public string Unsqueeze(string x, params long[] axes) => Node("Unsqueeze", [x], AttrDef.Ints("axes", axes));
        public string Squeeze(string x, params long[] axes) => Node("Squeeze", [x], AttrDef.Ints("axes", axes));

        public string Linear(string x, string w, string bias = "")
        {
            string y = Op("MatMul", x, w);
            return string.IsNullOrEmpty(bias) ? y : Op("Add", y, bias);
        }

        public string Norm(string x, string p)
        {
            x = Reshape(x, -1, 1, dim);
            x = Node("InstanceNormalization", [x, Fc([1], 1f), Fc([1], 0f)], AttrDef.Float("epsilon", 1e-6f));
            x = Op("Add", Op("Mul", x, p + "_scale"), p + "_bias");
            return Reshape(x, 1, 1, -1, dim);
        }

        public string Heads(string x) => Transpose(Reshape(x, 1, -1, headsCount, dim / headsCount), 0, 2, 1, 3);

        public string Attention(string x, string p, string k, string v)
        {
            string q = Heads(Linear(x, p + "_Wq", p + "_bq"));
            string scores = Op("MatMul", q, k);
            scores = Op("Mul", scores, Fc([1], 1f / MathF.Sqrt(dim / (float)headsCount)));
            scores = Node("Softmax", [scores], AttrDef.Int("axis", 3));
            string y = Reshape(Transpose(Op("MatMul", scores, v), 0, 2, 1, 3), 1, 1, -1, dim);
            y = Linear(y, p + "_Wo", p + "_bo");
            return Norm(Op("Add", y, x), p + "_Wo_ln");
        }

        public string Ffn(string x, string p)
        {
            string y = x;
            for (int i = 1; i <= ffnDepth; i++)
            {
                y = Linear(y, $"{p}_W{i}", $"{p}_b{i}");
                if (i < ffnDepth) y = Op("Relu", y);
            }
            return Norm(Op("Add", y, x), p + "_ffn_ln");
        }

        public string Position(string x, string pos)
        {
            x = Op("Mul", x, Fc([1], MathF.Sqrt(dim)));
            return Op("Add", x, Op("Sin", Op("Add", Op("Mul", pos, "position_frequency"), "position_offset")));
        }

        public (string Hidden, string[] Cells) Decode(string x, string pos, string[] cells)
        {
            x = Position(Reshape(x, 1, 1, -1, dim), pos);
            var outCells = new string[depth];
            for (int i = 1; i <= depth; i++)
            {
                string p = $"decoder_l{i}_rnn";
                string f = Op("Sigmoid", Linear(x, p + "_Wf", p + "_bf"));
                string cell = Op("Add", Op("Mul", f, cells[i - 1]), Op("Mul", Op("Sub", Fc([1], 1f), f), Linear(x, p + "_W")));
                outCells[i - 1] = cell;
                x = Norm(Op("Add", Op("Relu", cell), x), p + "_ffn_ln");
                x = Attention(x, $"decoder_l{i}_context", Keys[i - 1], Vals[i - 1]);
                x = Ffn(x, $"decoder_l{i}_ffn");
            }
            return (x, outCells);
        }

        public string Project(string x)
        {
            x = Reshape(x, 1, dim);
            if (shortlist)
            {
                string logits = Linear(x, "shortlist_projection_T", "shortlist_bias");
                string idx = Squeeze(Node("ArgMax", [logits], AttrDef.Int("axis", 1), AttrDef.Int("keepdims", 0)), 0);
                return Node("Gather", ["candidate_ids", idx], AttrDef.Int("axis", 0));
            }
            if (mode == QuantizationMode.Fp32)
                return Squeeze(Node("ArgMax", [Linear(x, "projection_T", "decoder_ff_logit_out_b")], AttrDef.Int("axis", 1), AttrDef.Int("keepdims", 0)), 0);

            string coarse = Name("MatMulNBits");
            g.Node.Add(new NodeDef(
                coarse, "MatMulNBits", [x, "projection_Q4", "projection_scales"], [coarse],
                [AttrDef.Int("K", dim), AttrDef.Int("N", weights[emb].Dims[0]), AttrDef.Int("bits", 4), AttrDef.Int("block_size", 64), AttrDef.Int("accuracy_level", 4)],
                Domain: "com.microsoft"));
            coarse = Op("Add", coarse, "decoder_ff_logit_out_b");

            string ids = Name("candidate_ids"), scores = Name("candidate_scores");
            g.Node.Add(new NodeDef(Name("TopK"), "TopK", [coarse, Icon([1], 9)], [scores, ids],
                [AttrDef.Int("axis", 1), AttrDef.Int("largest", 1), AttrDef.Int("sorted", 1)]));
            ids = Squeeze(ids, 0);
            string w = Node("Gather", [emb, ids], AttrDef.Int("axis", 0));
            string bias = Node("Gather", ["decoder_ff_logit_out_b", ids], AttrDef.Int("axis", 1));
            string logits2 = Op("Add", Op("MatMul", x, Transpose(w, 1, 0)), bias);
            string j = Squeeze(Node("ArgMax", [logits2], AttrDef.Int("axis", 1), AttrDef.Int("keepdims", 0)), 0);
            return Node("Gather", [ids, j], AttrDef.Int("axis", 0));
        }
    }

    private sealed class GraphDef(string name)
    {
        public string Name { get; } = name;
        public List<NodeDef> Node { get; set; } = [];
        public List<TensorDef> Initializer { get; } = [];
        public List<ValueDef> Input { get; } = [];
        public List<ValueDef> Output { get; } = [];
    }

    private sealed record NodeDef(string Name, string OpType, IReadOnlyList<string> Input, IReadOnlyList<string> Output, IReadOnlyList<AttrDef> Attribute, string? Domain = null);

    private sealed class AttrDef
    {
        public string Name { get; init; } = string.Empty;
        public int Type { get; init; }
        public float F { get; init; }
        public long I { get; init; }
        public long[]? IntList { get; init; }
        public GraphDef? G { get; init; }

        public static AttrDef Float(string name, float f) => new() { Name = name, Type = 1, F = f };
        public static AttrDef Int(string name, long i) => new() { Name = name, Type = 2, I = i };
        public static AttrDef Graph(string name, GraphDef g) => new() { Name = name, Type = 5, G = g };
        public static AttrDef Ints(string name, params long[] ints) => new() { Name = name, Type = 7, IntList = ints };
    }

    private sealed record TensorDef(string Name, int[] Dims, int DataType, byte[]? RawData = null, long[]? Int64Data = null)
    {
        public static TensorDef FromFloats(string name, int[] dims, float[] values)
        {
            var raw = new byte[values.Length * 4];
            for (int i = 0; i < values.Length; i++)
                BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(i * 4, 4), values[i]);
            return new TensorDef(name, dims, 1, RawData: raw);
        }
    }

    private sealed record ValueDef(string Name, int ElemType, long[] Dims)
    {
        public static ValueDef Tensor(string name, int elemType, params long[] dims) => new(name, elemType, dims);
    }
}
