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
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;

namespace FirefoxNmt.Core;

/// <summary>
/// Pure C# Mozilla/Marian lexical shortlist parser and candidate ID generator.
/// </summary>
public sealed class LexicalShortlist
{
    private const ulong Magic = 0xF11A48D5013417F5UL;

    private readonly int _first;
    private readonly long[] _offsets;
    private readonly uint[] _targets;
    private readonly int _targetSize;
    private readonly bool _shared;
    private readonly int _wordCount;
    private readonly uint[] _baseWords;
    private readonly int[] _baseIds;
    private readonly int _basePrefixLen;
    private readonly int _baseCount;

    private LexicalShortlist(
        int first,
        long[] offsets,
        uint[] targets,
        int targetSize,
        bool shared,
        int eos,
        IReadOnlyList<int> byteIds)
    {
        if (targetSize <= 1) throw new ArgumentOutOfRangeException(nameof(targetSize));
        if (eos < 0 || eos >= targetSize || eos == 1) throw new ArgumentOutOfRangeException(nameof(eos));

        _first = first;
        _offsets = offsets;
        _targets = targets;
        _targetSize = targetSize;
        _shared = shared;
        _wordCount = (targetSize + 31) >>> 5;
        _baseWords = new uint[_wordCount];

        int count = 0;
        void AddBase(int id)
        {
            int idx = id >>> 5;
            uint bit = 1u << (id & 31);
            if ((_baseWords[idx] & bit) == 0)
            {
                _baseWords[idx] |= bit;
                count++;
            }
        }

        int firstLimit = Math.Min(first, targetSize);
        for (int id = 0; id < firstLimit; id++) AddBase(id);
        AddBase(eos);
        foreach (int id in byteIds)
        {
            if (id < 0 || id >= targetSize)
                throw new InvalidDataException($"Invalid byte token ID: {id}");
            AddBase(id);
        }

        _baseCount = count;
        _baseIds = new int[count];
        int bi = 0;
        for (int i = 0; i < _baseWords.Length; i++)
        {
            uint w = _baseWords[i];
            if (w != 0) bi = ExtractWordBits(w, i, _baseIds, bi);
        }

        int prefix = 0;
        while (prefix < _baseIds.Length && _baseIds[prefix] == prefix) prefix++;
        _basePrefixLen = prefix;
    }

    public static LexicalShortlist Load(
        string lexPath,
        SentencePieceTokenizer sourceVocab,
        SentencePieceTokenizer targetVocab,
        bool sharedVocab)
    {
        byte[] bytes = File.ReadAllBytes(lexPath);
        return Parse(bytes, sourceVocab.VocabSize, targetVocab.VocabSize, sharedVocab, targetVocab.EosId, targetVocab.ByteIds);
    }

    public static LexicalShortlist Parse(
        ReadOnlySpan<byte> bytes,
        int sourceSize,
        int targetSize,
        bool sharedVocab,
        int eos,
        IReadOnlyList<int> byteIds)
    {
        if (bytes.Length < 48)
            throw new InvalidDataException("Shortlist file header too short.");

        ulong magic = BinaryPrimitives.ReadUInt64LittleEndian(bytes[..8]);
        if (magic != Magic)
            throw new InvalidDataException($"Bad shortlist magic: 0x{magic:X}");

        ulong expectedChecksum = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(8, 8));
        ulong actualChecksum = ComputeChecksum(bytes[16..]);
        if (actualChecksum != expectedChecksum)
            throw new InvalidDataException("Shortlist checksum mismatch.");

        int first = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(16, 8)));
        int count = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(32, 8)));
        int targetCount = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(40, 8)));

        if (first > targetSize)
            throw new InvalidDataException("Invalid frequent prefix in shortlist.");
        if (count != sourceSize + 1)
            throw new InvalidDataException("Source lexicon/vocabulary size mismatch.");

        long expectedLen = 48L + count * 8L + targetCount * 4L;
        if (bytes.Length != expectedLen)
            throw new InvalidDataException("Invalid shortlist byte length.");

        var offsets = new long[count];
        for (int i = 0; i < count; i++)
        {
            offsets[i] = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(48 + i * 8, 8)));
            if (offsets[i] > targetCount || (i > 0 && offsets[i] < offsets[i - 1]))
                throw new InvalidDataException("Invalid shortlist offset order.");
        }
        if (count < 2 || offsets[0] != 0 || offsets[^1] != targetCount)
            throw new InvalidDataException("Invalid shortlist offset endpoints.");

        int targetsOffset = 48 + count * 8;
        var targets = new uint[targetCount];
        for (int i = 0; i < targetCount; i++)
        {
            uint tid = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(targetsOffset + i * 4, 4));
            if (tid >= (uint)targetSize)
                throw new InvalidDataException($"Invalid shortlist target ID: {tid}");
            targets[i] = tid;
        }

        return new LexicalShortlist(first, offsets, targets, targetSize, sharedVocab, eos, byteIds);
    }

    public static ulong ComputeChecksum(ReadOnlySpan<byte> bytes)
    {
        ulong seed = 0;
        for (int i = 0; i + 8 <= bytes.Length; i += 8)
        {
            ulong val = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(i, 8));
            seed ^= val + 0x9e3779b9UL + (seed << 6) + (seed >> 2);
        }
        return seed;
    }

    public long[] Candidates(ReadOnlySpan<long> sourceIds)
    {
        uint[] extraWords = ArrayPool<uint>.Shared.Rent(_wordCount);
        int[] dirtyWords = ArrayPool<int>.Shared.Rent(_wordCount);
        int[] extraIds = ArrayPool<int>.Shared.Rent(_targetSize - _baseCount);
        Array.Clear(extraWords, 0, _wordCount);

        try
        {
            int extraCount = FillExtra(sourceIds, extraWords, dirtyWords, extraIds);
            var outArr = new long[_baseCount + extraCount];
            int pos = 0;
            for (; pos < _basePrefixLen; pos++) outArr[pos] = pos;

            int bi = _basePrefixLen, ei = 0;
            while (bi < _baseCount && ei < extraCount)
            {
                int b = _baseIds[bi], e = extraIds[ei];
                if (b < e) { outArr[pos++] = b; bi++; }
                else { outArr[pos++] = e; ei++; }
            }
            while (bi < _baseCount) outArr[pos++] = _baseIds[bi++];
            while (ei < extraCount) outArr[pos++] = extraIds[ei++];
            return outArr;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(extraWords);
            ArrayPool<int>.Shared.Return(dirtyWords);
            ArrayPool<int>.Shared.Return(extraIds);
        }
    }

    private int FillExtra(ReadOnlySpan<long> sourceIds, uint[] extraWords, int[] dirtyWords, int[] extraIds)
    {
        if (sourceIds.IsEmpty)
            throw new ArgumentException("Source IDs cannot be empty.", nameof(sourceIds));

        int extraCount = 0, dirtyCount = 0;
        int minWord = _wordCount, maxWord = -1;
        int maxSource = _offsets.Length - 1;

        foreach (long raw in sourceIds)
        {
            if (raw < 0 || raw >= maxSource)
                throw new ArgumentOutOfRangeException(nameof(sourceIds), $"Invalid source ID: {raw}");
            int id = (int)raw;

            if (_shared && id < _targetSize)
                TryAddExtra(id, extraWords, dirtyWords, ref extraCount, ref dirtyCount, ref minWord, ref maxWord);

            long start = _offsets[id], end = _offsets[id + 1];
            for (long j = start; j < end; j++)
                TryAddExtra((int)_targets[j], extraWords, dirtyWords, ref extraCount, ref dirtyCount, ref minWord, ref maxWord);
        }

        int totalCount = _baseCount + extraCount;
        for (int id = _first; id < _targetSize && (totalCount & 7) != 0; id++)
        {
            if (TryAddExtra(id, extraWords, dirtyWords, ref extraCount, ref dirtyCount, ref minWord, ref maxWord))
                totalCount++;
        }

        if (dirtyCount == 0) return 0;

        int e = 0;
        if (dirtyCount * 6 <= maxWord - minWord + 1)
        {
            Array.Sort(dirtyWords, 0, dirtyCount);
            for (int k = 0; k < dirtyCount; k++)
            {
                int idx = dirtyWords[k];
                uint w = extraWords[idx];
                e = ExtractWordBits(w, idx, extraIds, e);
            }
        }
        else
        {
            for (int i = minWord; i <= maxWord; i++)
            {
                uint w = extraWords[i];
                if (w == 0) continue;
                e = ExtractWordBits(w, i, extraIds, e);
            }
        }

        return extraCount;
    }

    private bool TryAddExtra(int id, uint[] extraWords, int[] dirtyWords, ref int extraCount, ref int dirtyCount, ref int minWord, ref int maxWord)
    {
        int idx = id >>> 5;
        uint bit = 1u << (id & 31);
        uint cur = extraWords[idx];
        if (((_baseWords[idx] | cur) & bit) != 0) return false;

        if (cur == 0)
        {
            dirtyWords[dirtyCount++] = idx;
            if (idx < minWord) minWord = idx;
            if (idx > maxWord) maxWord = idx;
        }
        extraWords[idx] = cur | bit;
        extraCount++;
        return true;
    }

    private static int ExtractWordBits(uint w, int wordIdx, int[] output, int pos)
    {
        int baseIdx = wordIdx << 5;
        while (w != 0)
        {
            int tz = BitOperations.TrailingZeroCount(w);
            output[pos++] = baseIdx + tz;
            w &= w - 1;
        }
        return pos;
    }
}
