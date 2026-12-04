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
using System.Globalization;
using System.Text;
using FirefoxNmt.Internal;

namespace FirefoxNmt.Core;

/// <summary>
/// Pure C# SentencePiece Unigram tokenizer (replaces Microsoft.ML.Tokenizers / sentencepiece-js).
/// </summary>
public sealed class SentencePieceTokenizer
{
    private const char MetaSpace = '\u2581';

    private readonly string[] _pieces;
    private readonly float[] _scores;
    private readonly int[] _types;
    private readonly Dictionary<string, int> _vocab;
    private readonly Dictionary<byte, int> _byteTokens;
    private readonly int _maxPieceLength;
    private readonly bool _addDummyPrefix;

    public int VocabSize => _pieces.Length;
    public int UnkId { get; }
    public int BosId { get; }
    public int EosId { get; }
    public IReadOnlyList<int> ByteIds { get; }

    private SentencePieceTokenizer(
        string[] pieces,
        float[] scores,
        int[] types,
        int unkId,
        int bosId,
        int eosId,
        bool addDummyPrefix)
    {
        _pieces = pieces;
        _scores = scores;
        _types = types;
        UnkId = unkId;
        BosId = bosId;
        EosId = eosId;
        _addDummyPrefix = addDummyPrefix;

        _vocab = new Dictionary<string, int>(pieces.Length, StringComparer.Ordinal);
        _byteTokens = new Dictionary<byte, int>(256);
        var byteIds = new List<int>();
        int maxLen = 1;

        for (int i = 0; i < pieces.Length; i++)
        {
            string p = pieces[i];
            int t = types[i];
            if (t == 1) // NORMAL
            {
                _vocab.TryAdd(p, i);
                if (p.Length > maxLen) maxLen = p.Length;
            }
            else if (t == 6) // BYTE
            {
                byteIds.Add(i);
                if (p.Length == 6 && p.StartsWith("<0x", StringComparison.Ordinal) && p.EndsWith('>') &&
                    byte.TryParse(p.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                {
                    _byteTokens.TryAdd(b, i);
                }
            }
        }

        _maxPieceLength = maxLen;
        ByteIds = byteIds;
    }

    public static SentencePieceTokenizer Load(string path)
        => Load(File.ReadAllBytes(path));

    public static SentencePieceTokenizer Load(ReadOnlySpan<byte> modelBytes)
    {
        var pieces = new List<string>();
        var scores = new List<float>();
        var types = new List<int>();
        int unkId = 0, bosId = 1, eosId = 2;
        bool addDummyPrefix = true;

        var reader = new ProtobufReader(modelBytes);
        while (!reader.IsEnd)
        {
            uint tag = reader.ReadTag();
            int field = (int)(tag >> 3);
            int wire = (int)(tag & 7);

            if (field == 1 && wire == ProtobufWriter.WireLengthDelimited) // pieces
            {
                var pReader = new ProtobufReader(reader.ReadBytes());
                string piece = string.Empty;
                float score = 0f;
                int type = 1;

                while (!pReader.IsEnd)
                {
                    uint pTag = pReader.ReadTag();
                    int pField = (int)(pTag >> 3);
                    int pWire = (int)(pTag & 7);
                    switch (pField)
                    {
                        case 1: piece = pReader.ReadString(); break;
                        case 2: score = pReader.ReadFloat(); break;
                        case 3: type = pReader.ReadInt32(); break;
                        default: pReader.Skip(pWire); break;
                    }
                }

                pieces.Add(piece);
                scores.Add(score);
                types.Add(type);
            }
            else if (field == 2 && wire == ProtobufWriter.WireLengthDelimited) // trainer_spec
            {
                var tReader = new ProtobufReader(reader.ReadBytes());
                while (!tReader.IsEnd)
                {
                    uint tTag = tReader.ReadTag();
                    int tField = (int)(tTag >> 3);
                    int tWire = (int)(tTag & 7);
                    switch (tField)
                    {
                        case 40: unkId = tReader.ReadInt32(); break;
                        case 41: bosId = tReader.ReadInt32(); break;
                        case 42: eosId = tReader.ReadInt32(); break;
                        default: tReader.Skip(tWire); break;
                    }
                }
            }
            else if (field == 3 && wire == ProtobufWriter.WireLengthDelimited) // normalizer_spec
            {
                var nReader = new ProtobufReader(reader.ReadBytes());
                while (!nReader.IsEnd)
                {
                    uint nTag = nReader.ReadTag();
                    int nField = (int)(nTag >> 3);
                    int nWire = (int)(nTag & 7);
                    if (nField == 3 && nWire == ProtobufWriter.WireVarint) // add_dummy_prefix
                        addDummyPrefix = nReader.ReadVarint() != 0;
                    else
                        nReader.Skip(nWire);
                }
            }
            else
            {
                reader.Skip(wire);
            }
        }

        if (pieces.Count == 0)
            throw new InvalidDataException("Invalid SentencePiece model: empty vocabulary.");
        if (eosId < 0 || eosId >= pieces.Count || eosId == 1)
            throw new InvalidDataException($"Invalid SentencePiece EOS token id: {eosId}.");

        return new SentencePieceTokenizer(
            [.. pieces], [.. scores], [.. types],
            unkId, bosId, eosId, addDummyPrefix);
    }

    public int[] Encode(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        string normalized = text.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(normalized.Length + 1);
        if (_addDummyPrefix && !normalized.StartsWith(' '))
            sb.Append(MetaSpace);

        foreach (char c in normalized)
            sb.Append(c == ' ' ? MetaSpace : c);

        string s = sb.ToString();
        int n = s.Length;
        var bestScore = new float[n + 1];
        var bestLen = new int[n + 1];
        var bestId = new int[n + 1];

        Array.Fill(bestScore, float.NegativeInfinity);
        bestScore[0] = 0f;

        const float unkPenalty = -10.0f;

        for (int i = 0; i < n; i++)
        {
            if (float.IsNegativeInfinity(bestScore[i]))
                continue;

            int maxEnd = Math.Min(n, i + _maxPieceLength);
            bool matchedAny = false;

            for (int end = i + 1; end <= maxEnd; end++)
            {
                if (_vocab.TryGetValue(s[i..end], out int id))
                {
                    matchedAny = true;
                    float candidate = bestScore[i] + _scores[id];
                    if (candidate > bestScore[end])
                    {
                        bestScore[end] = candidate;
                        bestLen[end] = end - i;
                        bestId[end] = id;
                    }
                }
            }

            if (!matchedAny)
            {
                int charLen = char.IsHighSurrogate(s[i]) && i + 1 < n && char.IsLowSurrogate(s[i + 1]) ? 2 : 1;
                int end = i + charLen;
                float candidate = bestScore[i] + unkPenalty;
                if (candidate > bestScore[end])
                {
                    bestScore[end] = candidate;
                    bestLen[end] = charLen;
                    bestId[end] = -1; // fallback to byte tokens or unk
                }
            }
        }

        var tokens = new List<int>();
        int pos = n;
        var reversed = new List<(int start, int len, int id)>();
        while (pos > 0)
        {
            int len = bestLen[pos];
            if (len <= 0) len = 1;
            reversed.Add((pos - len, len, bestId[pos]));
            pos -= len;
        }

        Span<byte> utf8 = stackalloc byte[8];
        for (int k = reversed.Count - 1; k >= 0; k--)
        {
            var (start, len, id) = reversed[k];
            if (id >= 0)
            {
                tokens.Add(id);
            }
            else if (_byteTokens.Count > 0)
            {
                int written = Encoding.UTF8.GetBytes(s.AsSpan(start, len), utf8);
                for (int b = 0; b < written; b++)
                    tokens.Add(_byteTokens.TryGetValue(utf8[b], out int bid) ? bid : UnkId);
            }
            else
            {
                tokens.Add(UnkId);
            }
        }

        return [.. tokens];
    }

    public string Decode(ReadOnlySpan<int> ids)
    {
        var sb = new StringBuilder();
        var byteBuffer = new List<byte>();

        void FlushBytes()
        {
            if (byteBuffer.Count > 0)
            {
                sb.Append(Encoding.UTF8.GetString(byteBuffer.ToArray()));
                byteBuffer.Clear();
            }
        }

        foreach (int id in ids)
        {
            if (id < 0 || id >= _pieces.Length)
                continue;
            if (id == BosId || id == EosId)
                continue;

            int type = _types[id];
            if (type == 3) // CONTROL
                continue;

            string piece = _pieces[id];
            if (type == 6 && piece.Length == 6 && piece.StartsWith("<0x", StringComparison.Ordinal) &&
                byte.TryParse(piece.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
            {
                byteBuffer.Add(b);
                continue;
            }

            FlushBytes();
            sb.Append(piece.Replace(MetaSpace, ' '));
        }

        FlushBytes();

        string result = sb.ToString();
        if (_addDummyPrefix && result.StartsWith(' '))
            result = result[1..];
        return result;
    }
}
