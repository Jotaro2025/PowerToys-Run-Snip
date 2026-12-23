// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;

using FirefoxNmt.Converter;
using FirefoxNmt.Core;
using FirefoxNmt.Internal;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Pure-logic coverage for the in-process Firefox NMT core (SentencePiece
/// tokenizer, lexical shortlist, text processing, ONNX graph builder) with
/// synthetic in-memory fixtures — no downloaded model required.
/// </summary>
[TestClass]
public sealed class FirefoxNmtCoreTests
{
    private const string MetaSpace = "\u2581";

    // ------------------------------------------------------------------
    // SentencePiece tokenizer
    // ------------------------------------------------------------------

    private static SentencePieceTokenizer BuildTokenizer(
        (string Piece, float Score, int Type)[] pieces,
        int unkId = 0,
        int bosId = 1,
        int eosId = 2,
        bool addDummyPrefix = true)
    {
        var writer = new ProtobufWriter();
        foreach (var (piece, score, type) in pieces)
        {
            writer.WriteMessage(1, w =>
            {
                w.WriteString(1, piece);
                w.WriteFloat(2, score);
                w.WriteInt32(3, type);
            });
        }

        writer.WriteMessage(2, w =>
        {
            w.WriteInt32(40, unkId);
            w.WriteInt32(41, bosId);
            w.WriteInt32(42, eosId);
        });
        writer.WriteMessage(3, w => w.WriteInt32(3, addDummyPrefix ? 1 : 0));
        return SentencePieceTokenizer.Load(writer.ToArray());
    }

    private static SentencePieceTokenizer HelloTokenizer() => BuildTokenizer(
    [
        ("<unk>", 0f, 2),
        ("<s>", 0f, 3),
        ("</s>", 0f, 3),
        (MetaSpace + "hello", -0.5f, 1),
        (MetaSpace + "world", -0.6f, 1),
        (MetaSpace, -2f, 1),
        ("hello", -3f, 1),
        ("!", -1f, 1),
        ("<0xC3>", 0f, 6),
        ("<0xA9>", 0f, 6),
    ]);

    [TestMethod]
    public void TokenizerEncodesAndDecodesRoundTrip()
    {
        var tokenizer = HelloTokenizer();

        Assert.AreEqual(10, tokenizer.VocabSize);
        Assert.AreEqual(0, tokenizer.UnkId);
        Assert.AreEqual(1, tokenizer.BosId);
        Assert.AreEqual(2, tokenizer.EosId);
        Assert.HasCount(2, tokenizer.ByteIds);
        Assert.AreEqual(8, tokenizer.ByteIds[0]);
        Assert.AreEqual(9, tokenizer.ByteIds[1]);

        int[] ids = tokenizer.Encode("hello world!");
        CollectionAssert.AreEqual(new[] { 3, 4, 7 }, ids);
        Assert.AreEqual("hello world!", tokenizer.Decode(ids));
        Assert.IsEmpty(tokenizer.Encode(string.Empty));
    }

    [TestMethod]
    public void TokenizerFallsBackToByteTokensForUnknownChars()
    {
        var tokenizer = HelloTokenizer();

        // 'é' (U+00E9) is not a piece: its UTF-8 bytes C3 A9 are emitted.
        int[] ids = tokenizer.Encode("hello é");
        CollectionAssert.AreEqual(new[] { 3, 5, 8, 9 }, ids);
        Assert.AreEqual("hello é", tokenizer.Decode(ids));
    }

    [TestMethod]
    public void TokenizerFallsBackToUnkWithoutByteTokens()
    {
        var tokenizer = BuildTokenizer(
        [
            ("<unk>", 0f, 2),
            ("<s>", 0f, 3),
            ("</s>", 0f, 3),
            (MetaSpace + "a", -0.5f, 1),
        ]);

        CollectionAssert.AreEqual(new[] { 3, 0 }, tokenizer.Encode("a€"));
    }

    [TestMethod]
    public void TokenizerPicksHighestScoringSegmentation()
    {
        var tokenizer = BuildTokenizer(
        [
            ("<unk>", 0f, 2),
            ("<s>", 0f, 3),
            ("</s>", 0f, 3),
            (MetaSpace + "ab", -0.1f, 1),
            (MetaSpace + "a", -5f, 1),
            ("b", -5f, 1),
        ]);

        CollectionAssert.AreEqual(new[] { 3 }, tokenizer.Encode("ab"));
    }

    [TestMethod]
    public void TokenizerDecodeSkipsSpecialAndOutOfRangeIds()
    {
        var tokenizer = HelloTokenizer();

        Assert.AreEqual("hello", tokenizer.Decode(new[] { 1, 3, 2, 999, -1 }));
    }

    [TestMethod]
    public void TokenizerRejectsEmptyVocabAndBadEos()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => SentencePieceTokenizer.Load(ReadOnlySpan<byte>.Empty));
        Assert.ThrowsExactly<InvalidDataException>(() => BuildTokenizer(
            [("<unk>", 0f, 2), ("<s>", 0f, 3), ("</s>", 0f, 3)], eosId: 1));
    }

    // ------------------------------------------------------------------
    // Lexical shortlist
    // ------------------------------------------------------------------

    private static byte[] BuildShortlist(
        int first,
        int sourceSize,
        long[] offsets,
        uint[] targets)
    {
        int count = sourceSize + 1;
        var bytes = new byte[48 + (count * 8) + (targets.Length * 4)];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0, 8), 0xF11A48D5013417F5UL);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16, 8), (ulong)first);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32, 8), (ulong)count);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(40, 8), (ulong)targets.Length);
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(48 + (i * 8), 8), (ulong)offsets[i]);
        }

        for (int i = 0; i < targets.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(48 + (count * 8) + (i * 4), 4), targets[i]);
        }

        ulong checksum = LexicalShortlist.ComputeChecksum(bytes.AsSpan(16));
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8, 8), checksum);
        return bytes;
    }

    private static LexicalShortlist HelloShortlist(bool shared = false) => LexicalShortlist.Parse(
        BuildShortlist(first: 4, sourceSize: 4, offsets: [0, 2, 4, 4, 5], targets: [10, 11, 11, 12, 15]),
        sourceSize: 4,
        targetSize: 16,
        sharedVocab: shared,
        eos: 2,
        byteIds: [8, 9]);

    [TestMethod]
    public void ShortlistCandidatesMergeBaseAndLexicalTargets()
    {
        var shortlist = HelloShortlist();

        // Base = frequent prefix 0..3 + eos 2 + byte ids 8,9; source 0 adds
        // 10,11. Total is already a multiple of 8, so no padding.
        CollectionAssert.AreEqual(
            new long[] { 0, 1, 2, 3, 8, 9, 10, 11 },
            shortlist.Candidates(new long[] { 0 }));

        // Duplicate lexical targets across sources collapse; 10 candidates
        // pad up to the next multiple of 8, which here fills the whole vocab.
        CollectionAssert.AreEqual(
            new long[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 },
            shortlist.Candidates(new long[] { 0, 1, 3 }));
    }

    [TestMethod]
    public void ShortlistPadsCandidatesToMultipleOfEight()
    {
        var shortlist = HelloShortlist();

        // Source 2 has no lexical targets: base (6) is padded from the
        // frequent-prefix boundary (4, 5) up to 8 candidates.
        CollectionAssert.AreEqual(
            new long[] { 0, 1, 2, 3, 4, 5, 8, 9 },
            shortlist.Candidates(new long[] { 2 }));
    }

    [TestMethod]
    public void ShortlistRejectsCorruptFilesAndBadSourceIds()
    {
        byte[] good = BuildShortlist(first: 4, sourceSize: 4, offsets: [0, 2, 4, 4, 5], targets: [10, 11, 11, 12, 15]);

        byte[] badMagic = (byte[])good.Clone();
        badMagic[0] ^= 0xFF;
        Assert.ThrowsExactly<InvalidDataException>(() =>
            LexicalShortlist.Parse(badMagic, 4, 16, false, 2, [8, 9]));

        byte[] badChecksum = (byte[])good.Clone();
        badChecksum[^1] ^= 0xFF;
        Assert.ThrowsExactly<InvalidDataException>(() =>
            LexicalShortlist.Parse(badChecksum, 4, 16, false, 2, [8, 9]));

        Assert.ThrowsExactly<InvalidDataException>(() =>
            LexicalShortlist.Parse(good, sourceSize: 5, targetSize: 16, false, 2, [8, 9]));

        var shortlist = HelloShortlist();
        Assert.ThrowsExactly<ArgumentException>(() => shortlist.Candidates(ReadOnlySpan<long>.Empty));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => shortlist.Candidates(new long[] { 4 }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => shortlist.Candidates(new long[] { -1 }));
    }

    // ------------------------------------------------------------------
    // Text processing
    // ------------------------------------------------------------------

    [TestMethod]
    public void TextProcessingClassifiesAndSplits()
    {
        Assert.IsTrue(TextProcessing.IsTranslatable("hello"));
        Assert.IsFalse(TextProcessing.IsTranslatable("123 !?"));
        Assert.IsFalse(TextProcessing.IsTranslatable(string.Empty));

        var split = TextProcessing.SplitOuterWhitespace("  hello world \n");
        Assert.IsNotNull(split);
        Assert.AreEqual("  ", split.Value.Before);
        Assert.AreEqual("hello world", split.Value.Content);
        Assert.AreEqual(" \n", split.Value.After);
        Assert.IsNull(TextProcessing.SplitOuterWhitespace("   "));

        CollectionAssert.AreEqual(
            new[] { "Hi ", "{0}", " bye" },
            TextProcessing.SplitProtected("Hi {0} bye"));
        Assert.IsTrue(TextProcessing.HasProtectedTokens("Hi {0}"));
        Assert.IsFalse(TextProcessing.HasProtectedTokens("Hi there"));

        CollectionAssert.AreEqual(
            new[] { "Hello world.", "Next one!" },
            TextProcessing.SplitSentences("Hello world. Next one!"));
    }

    [TestMethod]
    public void TextProcessingSpacingAndRecoverySplit()
    {
        Assert.IsTrue(TextProcessing.IsCjkLanguage("zh-Hans"));
        Assert.IsTrue(TextProcessing.IsCjkLanguage("ja"));
        Assert.IsFalse(TextProcessing.IsCjkLanguage("en"));
        Assert.IsFalse(TextProcessing.IsCjkLanguage(null));

        Assert.IsTrue(TextProcessing.NeedsSpaceBetween("Hello.", "World", "en"));
        Assert.IsFalse(TextProcessing.NeedsSpaceBetween("Hello", "世界", "zh-Hans"));
        Assert.IsFalse(TextProcessing.NeedsSpaceBetween(string.Empty, "World", "en"));

        var recovery = TextProcessing.SplitForRecovery("first line\nsecond line here");
        Assert.IsNotNull(recovery);
        Assert.AreEqual("first line\nsecond line here", recovery.Value.Left + recovery.Value.Right);
        Assert.IsNull(TextProcessing.SplitForRecovery("x"));
    }

    [TestMethod]
    public async Task TextProcessingTranslatesHtmlButNotBlockedTags()
    {
        string html = await TextProcessing.TranslateHtmlAsync(
            "<p>Hello</p><script>var x = 1;</script>",
            text => Task.FromResult(text.ToUpperInvariant()));
        Assert.AreEqual("<p>HELLO</p><script>var x = 1;</script>", html);

        string escaped = await TextProcessing.TranslateHtmlAsync(
            "plain",
            _ => Task.FromResult("a<b & c>d"));
        Assert.AreEqual("a&lt;b &amp; c&gt;d", escaped);
    }

    // ------------------------------------------------------------------
    // ONNX graph builder
    // ------------------------------------------------------------------

    [TestMethod]
    public void Quantize4PacksNibblesWithPerColumnScale()
    {
        // k=64 (one block), n=2 columns, row-major w[row * n + col].
        var w = new float[64 * 2];
        w[0] = 8f; // col 0, row 0
        w[2] = -8f; // col 0, row 1
        var (packed, scales) = OnnxGraphBuilder.Quantize4(w, k: 64, n: 2);

        Assert.HasCount(2 * 32, packed);
        Assert.HasCount(2, scales);
        Assert.AreEqual(1f, scales[0], 0.0001f);
        Assert.AreEqual(0f, scales[1], 0.0001f);

        // Col 0: q(8)=15 clamped, q(-8)=0, q(0)=8 for the remaining rows.
        Assert.AreEqual(15, packed[0] & 0xF);
        Assert.AreEqual(0, packed[0] >> 4);
        Assert.AreEqual(0x88, packed[1]);

        // Col 1 is all zero: scale 0, every nibble is the zero point 8.
        Assert.AreEqual(0x88, packed[32]);
    }

    private static ModelRelease SyntheticRelease()
    {
        const int dim = 8;
        var weights = new Dictionary<string, ModelWeight>(StringComparer.Ordinal);

        void Matrix(string name) => weights[name] = new ModelWeight([dim, dim], new float[dim * dim]);
        void Vector(string name) => weights[name] = new ModelWeight([dim], new float[dim]);
        void Attention(string prefix)
        {
            Matrix(prefix + "_Wk");
            Matrix(prefix + "_Wv");
            Matrix(prefix + "_Wq");
            Matrix(prefix + "_Wo");
            Vector(prefix + "_bk");
            Vector(prefix + "_bv");
            Vector(prefix + "_bq");
            Vector(prefix + "_bo");
            Vector(prefix + "_Wo_ln_scale");
            Vector(prefix + "_Wo_ln_bias");
        }

        void Ffn(string prefix)
        {
            Matrix(prefix + "_W1");
            Matrix(prefix + "_W2");
            Vector(prefix + "_b1");
            Vector(prefix + "_b2");
            Vector(prefix + "_ffn_ln_scale");
            Vector(prefix + "_ffn_ln_bias");
        }

        weights["Wemb"] = new ModelWeight([16, dim], new float[16 * dim]);
        weights["decoder_ff_logit_out_b"] = new ModelWeight([1, 16], new float[16]);
        Attention("encoder_l1_self");
        Ffn("encoder_l1_ffn");
        Attention("decoder_l1_context");
        Matrix("decoder_l1_rnn_Wf");
        Matrix("decoder_l1_rnn_W");
        Vector("decoder_l1_rnn_bf");
        Vector("decoder_l1_rnn_ffn_ln_scale");
        Vector("decoder_l1_rnn_ffn_ln_bias");
        Ffn("decoder_l1_ffn");

        var config = new Dictionary<string, object?>
        {
            ["dim-emb"] = 8L,
            ["transformer-heads"] = 2L,
            ["enc-depth"] = 1L,
            ["dec-depth"] = 1L,
            ["transformer-ffn-depth"] = 2L,
            ["tied-embeddings-all"] = true,
        };
        return new ModelRelease(weights, config);
    }

    [TestMethod]
    public void GraphBuilderBuildsShortlistFp32Graph()
    {
        byte[] model = OnnxGraphBuilder.Build(SyntheticRelease(), QuantizationMode.Fp32, shortlist: true);
        string text = Encoding.ASCII.GetString(model);

        StringAssert.Contains(text, "mozilla_release_greedy");
        StringAssert.Contains(text, "decode_loop");
        StringAssert.Contains(text, "candidate_ids");
        StringAssert.Contains(text, "encoder_hidden");
        Assert.IsFalse(text.Contains("MatMulNBits", StringComparison.Ordinal));
    }

    [TestMethod]
    public void GraphBuilderBuildsQuantizedNoShortlistGraph()
    {
        byte[] model = OnnxGraphBuilder.Build(SyntheticRelease(), QuantizationMode.QAll, shortlist: false);
        string text = Encoding.ASCII.GetString(model);

        StringAssert.Contains(text, "MatMulNBits");
        StringAssert.Contains(text, "com.microsoft");
        StringAssert.Contains(text, "DynamicQuantizeLinear");
        StringAssert.Contains(text, "projection_Q4");
    }

    [TestMethod]
    public void GraphBuilderRejectsInvalidEmbedding()
    {
        var release = SyntheticRelease();
        release.Weights.Remove("Wemb");
        Assert.ThrowsExactly<InvalidDataException>(() =>
            OnnxGraphBuilder.Build(release, QuantizationMode.Fp32, shortlist: true));
    }

    // ------------------------------------------------------------------
    // Output token extraction
    // ------------------------------------------------------------------

    [TestMethod]
    public void ExtractOutputTokensTruncatesAtEos()
    {
        var raw = new DenseTensor<long>(new long[] { 5, 6, 2, 7 }, [4]);
        CollectionAssert.AreEqual(
            new[] { 5, 6 },
            TranslationEngine.ExtractOutputTokens(raw, inputLength: 3, dstVocabSize: 16, eosId: 2, requireEos: true));
    }

    [TestMethod]
    public void ExtractOutputTokensEnforcesLimits()
    {
        var noEos = new DenseTensor<long>(new long[] { 5, 6 }, [2]);
        Assert.ThrowsExactly<GenerationLimitException>(() =>
            TranslationEngine.ExtractOutputTokens(noEos, inputLength: 3, dstVocabSize: 16, eosId: 2, requireEos: true));
        CollectionAssert.AreEqual(
            new[] { 5, 6 },
            TranslationEngine.ExtractOutputTokens(noEos, inputLength: 3, dstVocabSize: 16, eosId: 2, requireEos: false));

        var outOfRange = new DenseTensor<long>(new long[] { 5, 99 }, [2]);
        Assert.ThrowsExactly<InvalidDataException>(() =>
            TranslationEngine.ExtractOutputTokens(outOfRange, inputLength: 3, dstVocabSize: 16, eosId: 2, requireEos: false));

        var tooLong = new DenseTensor<long>(new long[8], [8]);
        Assert.ThrowsExactly<InvalidDataException>(() =>
            TranslationEngine.ExtractOutputTokens(tooLong, inputLength: 2, dstVocabSize: 16, eosId: 2, requireEos: false));
    }
}
