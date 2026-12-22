// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WeChatOcr;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class WeChatOcrServiceTests
{
    [TestMethod]
    public void BundledOcrComponentIsCopiedNextToPlugin()
    {
        // Local builds / full packages still get wco_data from the WeChatOcr NuGet content.
        // Slim release zips strip it; runtime then uses LocalAppData via OcrAssetsDownloader.
        var dataDirectory = WeChatOcrService.PluginOcrDataDirectory;

        Assert.IsTrue(Directory.Exists(dataDirectory), dataDirectory);
        CollectionAssert.AreEqual(Array.Empty<string>(), WeChatOcrService.FindMissingFiles(dataDirectory).ToArray());
        Assert.IsTrue(WeChatOcrService.IsOcrComponentAvailable());
        Assert.AreEqual(dataDirectory, WeChatOcrService.ResolveOcrDataDirectory());
    }

    [TestMethod]
    public void FindMissingFilesReportsIncompleteComponent()
    {
        var missing = WeChatOcrService.FindMissingFiles(Path.Combine(Path.GetTempPath(), "snip-no-ocr-" + Guid.NewGuid().ToString("N"))).ToList();

        CollectionAssert.Contains(missing, "WeChatOCR.exe");
        CollectionAssert.Contains(missing, "mmmojo_64.dll");
    }

    [TestMethod]
    public void JoinLinesKeepsRecognizedLinesInOrder()
    {
        // ExtractLines drops lines without a usable box (they cannot be overlay-rendered),
        // so give each entry valid Left/Top/Right/Bottom.
        var result = new WeChatOcrResult
        {
            OcrResult = new OcrResult
            {
                SingleResult = new List<SingleResult>
                {
                    new SingleResult { SingleStrUtf8 = "第一行", Left = 4, Top = 6, Right = 40, Bottom = 20 },
                    new SingleResult { SingleStrUtf8 = string.Empty, Left = 4, Top = 26, Right = 40, Bottom = 40 },
                    new SingleResult { SingleStrUtf8 = "second line", Left = 4, Top = 46, Right = 60, Bottom = 60 },
                },
            },
        };

        Assert.AreEqual("第一行" + Environment.NewLine + "second line", WeChatOcrService.JoinLines(result));
    }

    [TestMethod]
    public void JoinLinesReturnsEmptyWithoutText()
    {
        Assert.AreEqual(string.Empty, WeChatOcrService.JoinLines(null));
        Assert.AreEqual(string.Empty, WeChatOcrService.JoinLines(new WeChatOcrResult()));
    }

    [TestMethod]
    public void ExtractLinesKeepsBoxesAndReadingOrder()
    {
        var result = new WeChatOcrResult
        {
            OcrResult = new OcrResult
            {
                SingleResult = new List<SingleResult>
                {
                    new SingleResult { SingleStrUtf8 = "bottom", Left = 10, Top = 80, Right = 50, Bottom = 100, SingleRate = 0.9f },
                    new SingleResult { SingleStrUtf8 = "top", Left = 5, Top = 10, Right = 40, Bottom = 30, SingleRate = 0.95f },
                    new SingleResult { SingleStrUtf8 = string.Empty, Left = 0, Top = 0, Right = 1, Bottom = 1 },
                },
            },
        };

        var lines = WeChatOcrService.ExtractLines(result);
        Assert.HasCount(2, lines);
        Assert.AreEqual("top", lines[0].Text);
        Assert.AreEqual("bottom", lines[1].Text);
        Assert.AreEqual(5, lines[0].Box.X, 0.01);
        Assert.AreEqual(20, lines[0].Box.Height, 0.01);
    }

    [TestMethod]
    public void IsExpectedPublisherMatchesTencentSubjectOnly()
    {
        Assert.IsTrue(WeChatOcrService.IsExpectedPublisher(
            "CN=Tencent Technology (Shenzhen) Company Limited, O=Tencent Technology (Shenzhen) Company Limited, C=CN",
            WeChatOcrService.ExpectedPublisher));
        Assert.IsFalse(WeChatOcrService.IsExpectedPublisher(
            "CN=Microsoft Corporation, O=Microsoft Corporation, C=US",
            WeChatOcrService.ExpectedPublisher));
        Assert.IsFalse(WeChatOcrService.IsExpectedPublisher(null, WeChatOcrService.ExpectedPublisher));
        Assert.IsFalse(WeChatOcrService.IsExpectedPublisher(string.Empty, WeChatOcrService.ExpectedPublisher));
    }

    [TestMethod]
    public void VerifyAuthenticodePublisherRejectsUnsignedAndMissingFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "snip-verify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string unsigned = Path.Combine(dir, "WeChatOCR.exe");
            File.WriteAllBytes(unsigned, [0x4D, 0x5A, 1, 2, 3]);
            Assert.IsFalse(
                WeChatOcrService.VerifyAuthenticodePublisher(unsigned, WeChatOcrService.ExpectedPublisher, out string error),
                "unsigned binary must be refused");
            Assert.IsFalse(string.IsNullOrEmpty(error));

            Assert.IsFalse(
                WeChatOcrService.VerifyAuthenticodePublisher(
                    Path.Combine(dir, "missing.exe"), WeChatOcrService.ExpectedPublisher, out _),
                "missing binary must be refused");

            Assert.IsFalse(
                WeChatOcrService.VerifyOcrBinaries(dir, out _),
                "component with unsigned exe must be refused as a whole");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void VerifyAuthenticodePublisherAcceptsSignedSystemBinaryForItsPublisher()
    {
        // Exercises the real WinVerifyTrust path. Some system binaries are
        // catalog-signed only (no embedded signature), so try a few known
        // Microsoft-signed candidates and use the first that verifies.
        string systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string[] candidates =
        {
            Path.Combine(systemDir, "kernel32.dll"),
            Path.Combine(systemDir, "notepad.exe"),
            Path.Combine(windowsDir, "explorer.exe"),
        };

        string verified = null;
        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate)
                && WeChatOcrService.VerifyAuthenticodePublisher(candidate, "Microsoft", out _))
            {
                verified = candidate;
                break;
            }
        }

        if (verified == null)
        {
            Assert.Inconclusive("No embedded-signed Microsoft system binary found to verify against.");
        }

        Assert.IsFalse(
            WeChatOcrService.VerifyAuthenticodePublisher(verified, WeChatOcrService.ExpectedPublisher, out _),
            "foreign-signed binary must be refused");
    }
}
