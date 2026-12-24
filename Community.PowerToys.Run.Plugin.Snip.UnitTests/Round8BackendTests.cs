// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using FirefoxNmt;
using FirefoxNmt.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Round-8 backend audit regressions: history recovery generation, safe
/// delete, local-API framing/auth edges, model-registry validation,
/// translation-memory key isolation, and small pure-logic boundaries.
/// </summary>
[TestClass]
public class Round8BackendTests
{
    [TestMethod]
    public void HistoryRecoveryDiscardsRecordingsQueuedBeforeCorruption()
    {
        string directory = Path.Combine(
            Path.GetTempPath(), "SnipHistoryRound8_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ScreenshotHistoryStore(directory);
            var entry = store.Add(
                new byte[64], [1, 2, 3], 100, 80, ImageEditOrigin.Capture);
            Assert.IsNotNull(entry);
            long queuedGeneration = store.SnapshotGeneration();

            // Index lost/corrupted after the recording queued (e.g. a
            // clear bumped the generation, then the index was damaged):
            // recovery must not rebuild with a generation the queued
            // recording can still match.
            File.WriteAllText(Path.Combine(directory, "index.json"), "{ not json");
            Assert.HasCount(0, store.List());

            var discarded = store.Add(
                new byte[32], [1], 10, 10, ImageEditOrigin.Capture,
                expectedGeneration: queuedGeneration);
            Assert.IsNull(discarded, "queued recording must not resurrect after recovery");

            var fresh = store.Add(
                new byte[32], [1], 10, 10, ImageEditOrigin.Capture,
                expectedGeneration: store.SnapshotGeneration());
            Assert.IsNotNull(fresh, "fresh recordings after recovery still work");
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [TestMethod]
    public void SafeDirectoryDeleteRemovesReadOnlyTree()
    {
        string root = Path.Combine(
            Path.GetTempPath(), "SnipSafeDelete_" + Guid.NewGuid().ToString("N"));
        string sub = Path.Combine(root, "sub");
        Directory.CreateDirectory(sub);
        string file = Path.Combine(sub, "model.bin");
        File.WriteAllText(file, "x");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        File.SetAttributes(sub, FileAttributes.Directory | FileAttributes.ReadOnly);
        try
        {
            SafeDirectoryDelete.DeleteRecursive(root);
            Assert.IsFalse(Directory.Exists(root));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                File.SetAttributes(sub, FileAttributes.Directory);
                File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    public void PinPixelBudgetSaturatesInsteadOfWrapping()
    {
        var budget = new PinPixelBudget(maxTotalPixels: 100);
        budget.Register(1, 50);
        var evicted = budget.Register(2, long.MaxValue);
        CollectionAssert.AreEqual(new long[] { 1 }, evicted.ToArray());
        Assert.AreEqual(long.MaxValue, budget.TotalPixels);
        Assert.AreEqual(1, budget.Count);
    }

    [TestMethod]
    public void FileNameTemplatePrefixesConsoleDeviceNames()
    {
        Assert.AreEqual("_CONIN$", FileNameTemplate.SanitizeBaseName("CONIN$"));
        Assert.AreEqual("_conout$", FileNameTemplate.SanitizeBaseName("conout$"));
    }

    [TestMethod]
    public void ExportOperationGuardCannotBeginAfterDispose()
    {
        var guard = new ExportOperationGuard();
        Assert.IsTrue(guard.TryBegin(out int generation));
        guard.End(generation);
        guard.Dispose();
        Assert.IsFalse(guard.TryBegin(out _));
    }

    [TestMethod]
    public void GifEncoderRejectsShortFrameBeforeWriting()
    {
        byte[] good = new byte[4 * 4 * 4];
        byte[] shortFrame = new byte[8];
        using var output = new MemoryStream();
        Assert.ThrowsExactly<ArgumentException>(() =>
            GifEncoder.Encode([good, shortFrame], [80, 80], 4, 4, 16));
    }

    [TestMethod]
    public void UpdateCheckerNormalizesMissingVersionComponents()
    {
        Assert.IsFalse(UpdateChecker.IsNewer("v1.8", "1.8.0"));
        Assert.IsTrue(UpdateChecker.IsNewer("v1.8.1", "1.8.0"));
        Assert.IsTrue(UpdateChecker.IsNewer("v1.9", "1.8.0"));
        Assert.IsFalse(UpdateChecker.IsNewer("v1.8.0-beta", "1.8.0"));
    }

    [TestMethod]
    public void ParseOriginsTrimsTrailingSlashAndDedupes()
    {
        var origins = LocalTranslationApi.ParseOrigins(
            "chrome-extension://abc/, https://example.com/;chrome-extension://abc");
        CollectionAssert.AreEqual(
            new[] { "chrome-extension://abc", "https://example.com" },
            origins.ToArray());
    }

    [TestMethod]
    public void NormalizeLangCanonicalizesCaseAndWhitespace()
    {
        Assert.AreEqual("en", TranslatorService.NormalizeLang(" EN "));
        Assert.AreEqual("pt-BR", TranslatorService.NormalizeLang("pt-br"));
        Assert.AreEqual("zh-Hans", TranslatorService.NormalizeLang("zh-hans"));
        Assert.AreEqual("zh-Hant", TranslatorService.NormalizeLang("ZH-TW"));
        Assert.AreEqual(string.Empty, TranslatorService.NormalizeLang(null));
        Assert.AreEqual(string.Empty, TranslatorService.NormalizeLang("  "));
    }

    [TestMethod]
    public void ModelFilenameValidationRejectsCollisionsAndTraversal()
    {
        Assert.AreEqual(
            "vocab.en.zhhans.spm",
            MozillaModelManager.SanitizeFilename("vocab.en.zhhans.spm"));
        foreach (string bad in new[]
        {
            "..", ".", "model.onnx", "MODEL.ONNX", "model.onnx.metadata.json",
            "CON", "vocab.", "vocab ", "a/b.bin", "a\\b.bin",
        })
        {
            Assert.ThrowsExactly<InvalidDataException>(
                () => MozillaModelManager.SanitizeFilename(bad), bad);
        }
    }

    [TestMethod]
    public void ParseRecordsRejectsNullAttachment()
    {
        const string json = """
            {"data":[{"name":"m","version":"1.0","fileType":"model",
            "sourceLanguage":"en","targetLanguage":"zh-Hans",
            "decompressedHash":"abc","attachment":null}]}
            """;
        Assert.ThrowsExactly<InvalidDataException>(
            () => MozillaModelManager.ParseRecords(json));
    }

    [TestMethod]
    public void RedirectValidationPinsRegistryToMozillaHttps()
    {
        Assert.IsTrue(MozillaModelManager.IsAllowedRedirectTarget(
            "https://firefox.settings.services.mozilla.com/v1/records",
            requireMozillaHost: true));
        Assert.IsFalse(MozillaModelManager.IsAllowedRedirectTarget(
            "https://evil.example.com/records", requireMozillaHost: true));
        Assert.IsFalse(MozillaModelManager.IsAllowedRedirectTarget(
            "http://firefox.settings.services.mozilla.com/records",
            requireMozillaHost: true));
        Assert.IsFalse(MozillaModelManager.IsAllowedRedirectTarget(
            "https://127.0.0.1/admin", requireMozillaHost: false));
        Assert.IsFalse(MozillaModelManager.IsAllowedRedirectTarget(
            "https://192.168.1.1/admin", requireMozillaHost: false));
        Assert.IsTrue(MozillaModelManager.IsAllowedRedirectTarget(
            "https://cdn.example.com/model.zst?sig=1", requireMozillaHost: false));
    }

    [TestMethod]
    public void TranslationMemoryKeysDoNotCollideAcrossTargetBoundary()
    {
        string path = Path.Combine(
            Path.GetTempPath(), "snip-tm-round8-" + Guid.NewGuid().ToString("N") + ".json");
        TranslationMemory.SetPathForTests(path);
        try
        {
            TranslationMemory.Clear();
            TranslationMemory.Store(["c"], ["译文"], "provider", "a|b");

            // Same composite under a bare '|' separator; must miss.
            var found = TranslationMemory.Lookup(["b|c"], "provider", "a");
            Assert.IsNull(found[0]);
            Assert.AreEqual(
                "译文",
                TranslationMemory.Lookup(["c"], "provider", "a|b")[0]);
        }
        finally
        {
            TranslationMemory.Clear();
            TranslationMemory.SetPathForTests(null);
            try
            {
                File.Delete(path);
                File.Delete(path + ".salt");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static LocalTranslationApiServer StartServer()
    {
        var server = new LocalTranslationApiServer(
            0,
            "test-token",
            [],
            (texts, target, _) =>
                Task.FromResult<IReadOnlyList<string>>(
                    texts.Select(t => "T:" + t).ToArray()));
        server.Start();
        Assert.IsTrue(server.IsRunning, server.LastError);
        return server;
    }

    private static async Task<string> SendRawAndReadToEndAsync(
        LocalTranslationApiServer server, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port)
            .WaitAsync(TimeSpan.FromSeconds(15));
        using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request))
            .AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(timeout.Token);
    }

    [TestMethod]
    public async Task LocalApiAcceptsLowercaseBearerScheme()
    {
        using var server = StartServer();
        string raw = await SendRawAndReadToEndAsync(
            server,
            $"GET /v1/health HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n"
            + "Authorization: bearer test-token\r\nConnection: close\r\n\r\n");
        StringAssert.Contains(raw, "200 OK");
    }

    [TestMethod]
    public async Task LocalApiRejectsDuplicateAuthorizationHeader()
    {
        using var server = StartServer();
        string raw = await SendRawAndReadToEndAsync(
            server,
            $"GET /v1/health HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n"
            + "Authorization: Bearer test-token\r\n"
            + "Authorization: Bearer test-token\r\nConnection: close\r\n\r\n");
        StringAssert.Contains(raw, "400 Bad Request");
    }

    [TestMethod]
    public async Task LocalApiClosesConnectionWhenGetDeclaresBody()
    {
        using var server = StartServer();

        // Body bytes + a pipelined request must not be parsed as the
        // next request on a kept-alive connection.
        string raw = await SendRawAndReadToEndAsync(
            server,
            $"GET /health HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n"
            + "Content-Length: 4\r\n\r\njunk"
            + $"GET /health HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n\r\n");
        StringAssert.Contains(raw, "200 OK");
        StringAssert.Contains(raw, "Connection: close");
        Assert.AreEqual(
            1,
            raw.Split("HTTP/1.1").Length - 1,
            "exactly one response; the pipelined request is not served");
    }

    [TestMethod]
    public async Task LocalApiAnswersExpect100Continue()
    {
        using var server = StartServer();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port)
            .WaitAsync(TimeSpan.FromSeconds(15));
        using var stream = client.GetStream();
        const string body = "{\"texts\":[\"hello\"],\"target\":\"zh-Hans\"}";
        string head =
            $"POST /v1/translate HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n"
            + "Authorization: Bearer test-token\r\n"
            + "Content-Type: application/json\r\n"
            + $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n"
            + "Expect: 100-continue\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head))
            .AsTask().WaitAsync(TimeSpan.FromSeconds(15));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var buffer = new byte[4096];
        var received = new StringBuilder();
        while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            int read = await stream.ReadAsync(buffer, timeout.Token);
            Assert.IsTrue(read > 0, "server closed before 100 Continue");
            received.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        StringAssert.Contains(received.ToString(), "100 Continue");

        await stream.WriteAsync(Encoding.UTF8.GetBytes(body))
            .AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string rest = await reader.ReadToEndAsync(timeout.Token);
        StringAssert.Contains(rest, "200 OK");
        StringAssert.Contains(rest, "T:hello");
    }
}
