// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class TranslatorBatchTests
{
    [TestMethod]
    public void BuildNumberedPromptIncludesAllLines()
    {
        var prompt = TranslatorBatch.BuildNumberedPrompt("English", new[] { "你好", "世界" });
        StringAssert.Contains(prompt, "English");
        StringAssert.Contains(prompt, "1. 你好");
        StringAssert.Contains(prompt, "2. 世界");
    }

    [TestMethod]
    public void TryParseNumberedReplyAlignsByIndex()
    {
        const string reply = """
            1. Hello
            2. World
            """;
        Assert.IsTrue(TranslatorBatch.TryParseNumberedReply(reply, 2, out var parsed));
        CollectionAssert.AreEqual(new[] { "Hello", "World" }, parsed);
    }

    [TestMethod]
    public void TryParseNumberedReplyAcceptsAlternateSeparators()
    {
        const string reply = """
            1) Alpha
            2、Beta
            3: Gamma
            """;
        Assert.IsTrue(TranslatorBatch.TryParseNumberedReply(reply, 3, out var parsed));
        CollectionAssert.AreEqual(new[] { "Alpha", "Beta", "Gamma" }, parsed);
    }

    [TestMethod]
    public void TryParseNumberedReplyFailsWhenMissingLine()
    {
        Assert.IsFalse(TranslatorBatch.TryParseNumberedReply("1. Only one", 2, out _));
    }

    [TestMethod]
    public void TryParseNumberedReplyFailsOnEmpty()
    {
        Assert.IsFalse(TranslatorBatch.TryParseNumberedReply("   ", 1, out _));
        Assert.IsFalse(TranslatorBatch.TryParseNumberedReply(null, 1, out _));
    }

    [TestMethod]
    public void ChunkRespectsMaxLinesAndChars()
    {
        var items = Enumerable.Range(0, 5).Select(i => (i, Text: new string('a', 10))).ToList();
        var byLines = TranslatorBatch.Chunk(items, maxLines: 2, maxChars: 10_000);
        Assert.AreEqual(3, byLines.Count);
        Assert.AreEqual(2, byLines[0].Count);
        Assert.AreEqual(2, byLines[1].Count);
        Assert.AreEqual(1, byLines[2].Count);

        var byChars = TranslatorBatch.Chunk(items, maxLines: 100, maxChars: 25);
        Assert.IsTrue(byChars.Count >= 2);
        Assert.IsTrue(byChars.All(c => c.Sum(x => x.Text.Length) <= 25 || c.Count == 1));
    }

    [TestMethod]
    public void CollectNonEmptySkipsBlanks()
    {
        var work = TranslatorBatch.CollectNonEmpty(new[] { "a", " ", null, "b" });
        Assert.AreEqual(2, work.Count);
        Assert.AreEqual(0, work[0].Index);
        Assert.AreEqual(3, work[1].Index);
    }
}
