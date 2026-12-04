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
using System.Text;
using FirefoxNmt.Internal;

namespace FirefoxNmt.Converter;

public sealed record ModelWeight(int[] Dims, float[] Values, sbyte[]? Int8 = null, float? Int8Scale = null);

public sealed record ModelRelease(Dictionary<string, ModelWeight> Weights, Dictionary<string, object?> Config);

/// <summary>
/// Pure C# Mozilla/Marian binary release model parser (<c>readRelease</c>).
/// </summary>
public static class ReleaseReader
{
    public static ModelRelease Read(string path) => Read(File.ReadAllBytes(path));

    public static ModelRelease Read(ReadOnlySpan<byte> data)
    {
        int offset = 0;

        static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> src, ref int off, int n)
        {
            if (n < 0 || n > src.Length - off)
                throw new InvalidDataException($"Truncated model at {off}.");
            var slice = src.Slice(off, n);
            off += n;
            return slice;
        }

        static ulong ReadUInt64(ReadOnlySpan<byte> bytes, int off = 0)
            => BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(off, 8));

        var header = Take(data, ref offset, 16);
        ulong version = ReadUInt64(header, 0);
        ulong count64 = ReadUInt64(header, 8);
        if (version != 1 || count64 > (ulong)((data.Length - 16) / 32))
            throw new InvalidDataException("Invalid Marian model header.");

        int count = (int)count64;
        var headers = new TensorHeader[count];
        for (int i = 0; i < count; i++)
        {
            var h = Take(data, ref offset, 32);
            headers[i] = new TensorHeader
            {
                NameLength = checked((int)ReadUInt64(h, 0)),
                Kind = ReadUInt64(h, 8),
                Rank = checked((int)ReadUInt64(h, 16)),
                Size = checked((int)ReadUInt64(h, 24)),
            };
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            var nameBytes = Take(data, ref offset, headers[i].NameLength);
            if (nameBytes.Length < 2 || nameBytes[^1] != 0)
                throw new InvalidDataException("Invalid tensor name.");
            string name = Encoding.UTF8.GetString(nameBytes[..^1]);
            if (!names.Add(name))
                throw new InvalidDataException($"Duplicate tensor name: {name}");
            headers[i].Name = name;
        }

        for (int i = 0; i < count; i++)
        {
            int rank = headers[i].Rank;
            if (rank < 1 || rank > 8)
                throw new InvalidDataException($"Unsupported tensor rank: {rank}");
            var dimBytes = Take(data, ref offset, rank * 4);
            var dims = new int[rank];
            for (int d = 0; d < rank; d++)
            {
                dims[d] = BinaryPrimitives.ReadInt32LittleEndian(dimBytes.Slice(d * 4, 4));
                if (dims[d] <= 0)
                    throw new InvalidDataException("Invalid tensor dimension.");
            }
            headers[i].Dims = dims;
        }

        int alignBytes = checked((int)ReadUInt64(Take(data, ref offset, 8)));
        Take(data, ref offset, alignBytes);

        var weights = new Dictionary<string, ModelWeight>(StringComparer.Ordinal);
        Dictionary<string, object?>? config = null;

        foreach (var h in headers)
        {
            var bytes = Take(data, ref offset, h.Size);
            long nLong = 1;
            foreach (int d in h.Dims) nLong *= d;
            if (nLong > data.Length)
                throw new InvalidDataException($"Oversized tensor: {h.Name}");
            int n = (int)nLong;

            if (h.Name == "special:model.yml" && h.Kind == 0x101)
            {
                if (n > bytes.Length) throw new InvalidDataException("Truncated metadata.");
                string yaml = Encoding.UTF8.GetString(bytes[..n]).TrimEnd('\0');
                config = SimpleYaml.Parse(yaml);
                continue;
            }

            float[] values;
            sbyte[]? int8 = null;
            float? int8Scale = null;

            if (h.Kind == 0x404)
            {
                if (n * 4 > bytes.Length) throw new InvalidDataException("Truncated float tensor.");
                values = new float[n];
                for (int i = 0; i < n; i++)
                    values[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(i * 4, 4));
            }
            else if (h.Kind is 0x4101 or 0x4102)
            {
                int width = h.Kind == 0x4101 ? 1 : 2;
                if (n * width + 4 > bytes.Length) throw new InvalidDataException("Missing quantization multiplier.");
                float multiplier = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(n * width, 4));
                if (!(multiplier > 0f) || !float.IsFinite(multiplier))
                    throw new InvalidDataException("Invalid quantization multiplier.");
                float inverse = 1f / multiplier;
                values = new float[n];

                if (h.Kind == 0x4101)
                {
                    int8Scale = inverse;
                    int8 = new sbyte[n];
                    for (int i = 0; i < n; i++)
                    {
                        sbyte q = unchecked((sbyte)bytes[i]);
                        int8[i] = q;
                        values[i] = q * inverse;
                    }
                    if (!h.Name.Contains("Wemb", StringComparison.Ordinal))
                    {
                        if (h.Dims.Length != 2) throw new InvalidDataException("Non-matrix intgemm tensor.");
                        int rows = h.Dims[0], cols = h.Dims[1];
                        var transposed = new float[n];
                        var transposedInt8 = new sbyte[n];
                        for (int r = 0; r < rows; r++)
                            for (int c = 0; c < cols; c++)
                            {
                                transposed[r * cols + c] = values[c * rows + r];
                                transposedInt8[r * cols + c] = int8[c * rows + r];
                            }
                        values = transposed;
                        int8 = transposedInt8;
                    }
                }
                else
                {
                    for (int i = 0; i < n; i++)
                        values[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(i * 2, 2)) * inverse;
                    if (!h.Name.Contains("Wemb", StringComparison.Ordinal))
                    {
                        if (h.Dims.Length != 2) throw new InvalidDataException("Non-matrix intgemm tensor.");
                        int rows = h.Dims[0], cols = h.Dims[1];
                        var transposed = new float[n];
                        for (int r = 0; r < rows; r++)
                            for (int c = 0; c < cols; c++)
                                transposed[r * cols + c] = values[c * rows + r];
                        values = transposed;
                    }
                }
            }
            else
            {
                throw new NotSupportedException($"Unsupported tensor type: 0x{h.Kind:X}");
            }

            weights[h.Name] = new ModelWeight(h.Dims, values, int8, int8Scale);
        }

        if (config is null || offset != data.Length)
            throw new InvalidDataException("Missing metadata or trailing bytes.");

        ValidateConfig(config);
        return new ModelRelease(weights, config);
    }

    private static void ValidateConfig(Dictionary<string, object?> c)
    {
        static string? Str(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) ? v?.ToString() : null;
        static bool Bool(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) && v is true;
        static int Int(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) && v is long l ? (int)l : 0;

        if ((Str(c, "transformer-postprocess-emb") ?? "d") != "d"
            || Bool(c, "transformer-train-position-embeddings")
            || Bool(c, "transformer-rnn-projection")
            || Bool(c, "transformer-no-projection")
            || Bool(c, "right-left")
            || (c.TryGetValue("transformer-tied-layers", out var tl) && tl is List<object?> list && list.Count > 0))
            throw new NotSupportedException("Unsupported Marian architecture options.");

        if (Str(c, "type") != "transformer"
            || Str(c, "dec-cell") != "ssru"
            || Str(c, "transformer-decoder-autoreg") != "rnn"
            || Str(c, "transformer-ffn-activation") != "relu"
            || !string.IsNullOrEmpty(Str(c, "transformer-preprocess"))
            || Str(c, "transformer-postprocess") != "dan"
            || !string.IsNullOrEmpty(Str(c, "transformer-postprocess-top"))
            || !(Bool(c, "tied-embeddings") || Bool(c, "tied-embeddings-all")))
            throw new NotSupportedException("Unsupported Marian model architecture.");

        int dim = Int(c, "dim-emb");
        int heads = Int(c, "transformer-heads");
        if (dim < 4 || dim % 2 != 0 || heads < 1 || dim % heads != 0
            || Int(c, "enc-depth") < 1 || Int(c, "dec-depth") < 1 || Int(c, "transformer-ffn-depth") < 1)
            throw new InvalidDataException("Invalid Marian model dimensions.");
    }

    private sealed class TensorHeader
    {
        public int NameLength { get; init; }
        public ulong Kind { get; init; }
        public int Rank { get; init; }
        public int Size { get; init; }
        public string Name { get; set; } = string.Empty;
        public int[] Dims { get; set; } = [];
    }
}
