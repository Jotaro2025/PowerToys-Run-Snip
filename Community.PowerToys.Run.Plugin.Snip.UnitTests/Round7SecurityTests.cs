// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Community.PowerToys.Run.Plugin.Snip.Services;
using FirefoxNmt;
using FirefoxNmt.Internal;
using FirefoxNmt.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Round-7 security residuals: junction-safe recursive delete, clipboard
/// exclusion fail-closed gate, DPAPI-failure token preservation,
/// unauthenticated local-API rate limit, model-registry field validation,
/// model-download cancellation, and translation-memory cross-process
/// merge (clear elsewhere must not be resurrected).
/// </summary>
[TestClass]
public class Round7SecurityTests
{
    private string _root;

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "snip-r7-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        // Confine the clear to this test's temp cache: most tests here
        // never set a test path, and Clear() with no override deletes
        // the real %LocalAppData% translation cache (and salt) of
        // whoever runs the suite, besides coupling this class to any
        // path another class left behind.
        try
        {
            if (_root != null)
            {
                TranslationMemory.SetPathForTests(TranslationMemoryPath);
                TranslationMemory.Clear();
            }
        }
        finally
        {
            TranslationMemory.SetPathForTests(null);
        }

        try
        {
            if (_root != null && Directory.Exists(_root))
            {
                SafeDirectoryDelete.DeleteRecursive(_root);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover GUID temp tree must not fail a passed test
            // (transient AV/indexer locks on the runner).
        }
    }

    [TestMethod]
    public void SafeDelete_RemovesNestedTreeAndReadOnlyFiles()
    {
        string nested = Path.Combine(_root, "a", "b");
        Directory.CreateDirectory(nested);
        string file = Path.Combine(nested, "f.txt");
        File.WriteAllText(file, "x");
        File.SetAttributes(file, FileAttributes.ReadOnly);

        SafeDirectoryDelete.DeleteRecursive(Path.Combine(_root, "a"));

        Assert.IsFalse(Directory.Exists(Path.Combine(_root, "a")));
    }

    [TestMethod]
    public void SafeDelete_DoesNotFollowDirectoryLinkInsideTree()
    {
        string outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        string tree = Path.Combine(_root, "tree");
        Directory.CreateDirectory(tree);
        File.WriteAllText(Path.Combine(tree, "own.txt"), "own");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(tree, "link"), outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("cannot create directory link here: " + ex.Message);
        }

        SafeDirectoryDelete.DeleteRecursive(tree);

        Assert.IsFalse(Directory.Exists(tree));
        Assert.AreEqual("keep", File.ReadAllText(Path.Combine(outside, "keep.txt")));
    }

    [TestMethod]
    public void SafeDelete_RootLinkDeletesLinkOnly()
    {
        string outside = Path.Combine(_root, "target");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        string link = Path.Combine(_root, "rootlink");
        try
        {
            Directory.CreateSymbolicLink(link, outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("cannot create directory link here: " + ex.Message);
        }

        SafeDirectoryDelete.DeleteRecursive(link);

        Assert.IsFalse(Directory.Exists(link));
        Assert.AreEqual("keep", File.ReadAllText(Path.Combine(outside, "keep.txt")));
    }

    [TestMethod]
    public void ClipboardExclusionGate_FailsClosedWhenAnyFormatRefused()
    {
        var attempted = new List<string>();
        bool allPlaced = ClipboardService.TryPutExclusionFormats(name =>
        {
            attempted.Add(name);
            return name != "CanUploadToCloudClipboard";
        });

        Assert.IsFalse(allPlaced, "a refused exclusion format must block the payload");
        CollectionAssert.AreEqual(ClipboardService.ExclusionFormatNames, attempted);

        Assert.IsTrue(ClipboardService.TryPutExclusionFormats(_ => true));
    }

    [TestMethod]
    public void SecretProtector_TryUnprotectDistinguishesFailureFromEmpty()
    {
        Assert.IsFalse(SecretProtector.TryUnprotect(
            SecretProtector.Prefix + Convert.ToBase64String(new byte[64]), out string plain));
        Assert.AreEqual(string.Empty, plain);

        Assert.IsTrue(SecretProtector.TryUnprotect(string.Empty, out plain));
        Assert.AreEqual(string.Empty, plain);

        Assert.IsTrue(SecretProtector.TryUnprotect("legacy-plain", out plain));
        Assert.AreEqual("legacy-plain", plain);
    }

    [TestMethod]
    public void BuildPatches_OmitsTokenWhenStoredCiphertextUndecryptable()
    {
        var settings = new SnipSettings
        {
            LocalApiToken = string.Empty,
            LocalApiTokenUndecryptable = true,
        };

        var patches = SnipSettingsPersister.BuildPatchesFromSettings(settings);

        Assert.IsFalse(
            patches.Any(p => p.Key == "LocalApiToken"),
            "empty in-memory token must not overwrite the stored ciphertext");

        // An explicit replacement token is persisted again.
        settings.LocalApiToken = "explicit-new-token";
        patches = SnipSettingsPersister.BuildPatchesFromSettings(settings);
        var tokenPatch = patches.Single(p => p.Key == "LocalApiToken");
        Assert.AreEqual("explicit-new-token", SecretProtector.Unprotect(tokenPatch.TextValue));
    }

    [TestMethod]
    public async Task LocalApi_UnauthenticatedSurfaceIsRateLimitedSeparately()
    {
        using var server = new LocalTranslationApiServer(
            0,
            "test-token",
            [],
            (texts, _, _) => Task.FromResult<IReadOnlyList<string>>(texts.Select(t => "T:" + t).ToArray()),
            maxRequestsPerMinute: 2);
        server.Start();
        Assert.IsTrue(server.IsRunning, server.LastError);

        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{server.Port}"),
            Timeout = TimeSpan.FromSeconds(15),
        };
        using (var first = await http.GetAsync("/health"))
        {
            Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        }

        using (var second = await http.GetAsync("/health"))
        {
            Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        }

        using var limited = await http.GetAsync("/health");
        Assert.AreEqual(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.IsTrue(limited.Headers.Contains("Retry-After"));

        // The authorized translation bucket is untouched by the flood.
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/translate")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { texts = new[] { "hi" }, target = "English" }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "test-token");
        using var reply = await http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, reply.StatusCode);
    }

    [TestMethod]
    public void ModelRegistry_FieldValidationRejectsTraversal()
    {
        Assert.IsTrue(MozillaModelManager.IsValidLanguageCode("en"));
        Assert.IsTrue(MozillaModelManager.IsValidLanguageCode("zh-Hans"));
        Assert.IsTrue(MozillaModelManager.IsValidLanguageCode("pt-BR"));
        Assert.IsFalse(MozillaModelManager.IsValidLanguageCode(".."));
        Assert.IsFalse(MozillaModelManager.IsValidLanguageCode("../../evil"));
        Assert.IsFalse(MozillaModelManager.IsValidLanguageCode("en/zh"));
        Assert.IsFalse(MozillaModelManager.IsValidLanguageCode("en_zh"));
        Assert.IsFalse(MozillaModelManager.IsValidLanguageCode(string.Empty));
        Assert.IsFalse(MozillaModelManager.IsValidLanguageCode(null));

        Assert.IsTrue(MozillaModelManager.IsValidAttachmentLocation("attachments/model.en.zhhans.bin.zst"));
        Assert.IsFalse(MozillaModelManager.IsValidAttachmentLocation("../secret"));
        Assert.IsFalse(MozillaModelManager.IsValidAttachmentLocation("/absolute/path"));
        Assert.IsFalse(MozillaModelManager.IsValidAttachmentLocation("//evil.example/x"));
        Assert.IsFalse(MozillaModelManager.IsValidAttachmentLocation("https://evil.example/x"));
        Assert.IsFalse(MozillaModelManager.IsValidAttachmentLocation("attachments/x?token=1"));
        Assert.IsFalse(MozillaModelManager.IsValidAttachmentLocation("attachments\\x"));
        Assert.IsFalse(MozillaModelManager.IsValidAttachmentLocation(null));
    }

    [TestMethod]
    public void RemoveLanguagePair_RefusesTraversalCodes()
    {
        string modelDir = Path.Combine(_root, "models");
        string outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(modelDir);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        using var manager = new MozillaModelManager(modelDir, Path.Combine(_root, "config"), offline: true);

        Assert.IsFalse(manager.RemoveLanguagePair("..", "outside"));
        Assert.IsFalse(manager.RemoveLanguagePair("en", "../../outside"));
        Assert.AreEqual("keep", File.ReadAllText(Path.Combine(outside, "keep.txt")));
    }

    private sealed class HangingAttachmentHandler : HttpMessageHandler
    {
        private readonly string _recordsJson;
        private int _attachmentRequests;
        private int _attachmentCancelled;

        public HangingAttachmentHandler(string recordsJson) => _recordsJson = recordsJson;

        public int AttachmentRequests => Volatile.Read(ref _attachmentRequests);

        public int AttachmentCancelled => Volatile.Read(ref _attachmentCancelled);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri.ToString().Contains("/records", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_recordsJson, Encoding.UTF8, "application/json"),
                };
            }

            Interlocked.Increment(ref _attachmentRequests);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _attachmentCancelled);
                throw;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([]),
            };
        }
    }

    private static string Sha256Hex(byte[] bytes)
        => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string BuildHangingRecordsJson()
    {
        byte[] model = Encoding.UTF8.GetBytes("fake-model");
        byte[] vocab = Encoding.UTF8.GetBytes("fake-vocab");
        byte[] modelCompressed = ZstdHelper.Compress(model);
        byte[] vocabCompressed = ZstdHelper.Compress(vocab);
        var records = new
        {
            data = new object[]
            {
                new
                {
                    name = "model",
                    version = "1.0",
                    fileType = "model",
                    sourceLanguage = "en",
                    targetLanguage = "zh-Hans",
                    decompressedHash = Sha256Hex(model),
                    attachment = new
                    {
                        filename = "model.en.zhhans.bin.zst",
                        location = "attachments/model.en.zhhans.bin.zst",
                        hash = Sha256Hex(modelCompressed),
                        size = modelCompressed.Length,
                    },
                },
                new
                {
                    name = "vocab",
                    version = "1.0",
                    fileType = "vocab",
                    sourceLanguage = "en",
                    targetLanguage = "zh-Hans",
                    decompressedHash = Sha256Hex(vocab),
                    attachment = new
                    {
                        filename = "vocab.en.zhhans.spm.zst",
                        location = "attachments/vocab.en.zhhans.spm.zst",
                        hash = Sha256Hex(vocabCompressed),
                        size = vocabCompressed.Length,
                    },
                },
            },
        };
        return JsonSerializer.Serialize(records);
    }

    [TestMethod]
    public async Task EnsureModel_CancellationStopsDownload()
    {
        var handler = new HangingAttachmentHandler(BuildHangingRecordsJson());
        using var manager = new MozillaModelManager(
            Path.Combine(_root, "models"),
            Path.Combine(_root, "config"),
            offline: false,
            new HttpClient(handler));
        using var cts = new CancellationTokenSource();

        Task ensure = manager.EnsureModelAsync("en", "zh-Hans", cts.Token);
        await WaitForAsync(() => handler.AttachmentRequests > 0);
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => ensure);
        Assert.IsTrue(handler.AttachmentCancelled > 0, "download must observe cancellation");
        Assert.IsFalse(File.Exists(Path.Combine(_root, "models", "en_zh-Hans", "model.en.zhhans.bin")));
    }

    [TestMethod]
    public async Task TranslatorService_LastWaiterCancelStopsDownloadAndDisposeCompletes()
    {
        var handler = new HangingAttachmentHandler(BuildHangingRecordsJson());
        var service = new TranslatorService(
            Path.Combine(_root, "models"),
            Path.Combine(_root, "config"),
            offline: false,
            new HttpClient(handler));
        using var cts = new CancellationTokenSource();

        Task<string> translate = service.TranslateAsync("hello", "en", "zh-Hans", ct: cts.Token);
        await WaitForAsync(() => handler.AttachmentRequests > 0);
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => translate);

        // Dispose must not wait for the abandoned download to finish.
        Task dispose = service.DisposeAsync().AsTask();
        Task completed = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.AreSame(dispose, completed, "dispose hung behind a cancelled model download");
        await dispose;
        Assert.IsTrue(handler.AttachmentCancelled > 0);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int i = 0; i < 600 && !condition(); i++)
        {
            await Task.Delay(25);
        }

        Assert.IsTrue(condition(), "condition not reached in time");
    }

    private string TranslationMemoryPath => Path.Combine(_root, "translation-memory.json");

    private const string ProviderKey = "v2:firefoxnmt:auto";

    [TestMethod]
    public void TranslationMemory_ClearElsewhereIsNotResurrected()
    {
        TranslationMemory.SetPathForTests(TranslationMemoryPath);
        TranslationMemory.Store(["hello"], ["你好"], ProviderKey, "zh");
        TranslationMemory.Flush();
        Assert.IsTrue(File.Exists(TranslationMemoryPath));

        // Another process clears: cache + salt files disappear.
        File.Delete(TranslationMemoryPath);
        File.Delete(TranslationMemoryPath + ".salt");

        Assert.IsNull(TranslationMemory.Lookup(["hello"], ProviderKey, "zh")[0]);
        TranslationMemory.Flush();
        Assert.IsFalse(File.Exists(TranslationMemoryPath), "cleared cache must not be rewritten from stale memory");
    }

    [TestMethod]
    public void TranslationMemory_EntriesStoredElsewhereAppearAndDirtyOverlays()
    {
        TranslationMemory.SetPathForTests(TranslationMemoryPath);
        TranslationMemory.Store(["a"], ["甲"], ProviderKey, "zh");
        TranslationMemory.Flush();
        byte[] onlyA = File.ReadAllBytes(TranslationMemoryPath);

        // "Other process" phase: reload, add C, flush, keep its file.
        TranslationMemory.SetPathForTests(TranslationMemoryPath);
        TranslationMemory.Store(["c"], ["丙"], ProviderKey, "zh");
        TranslationMemory.Flush();
        byte[] aAndC = File.ReadAllBytes(TranslationMemoryPath);

        // Back to the stale process (knows only A), with an unflushed B.
        File.WriteAllBytes(TranslationMemoryPath, onlyA);
        File.SetLastWriteTimeUtc(TranslationMemoryPath, DateTime.UtcNow.AddSeconds(2));
        TranslationMemory.SetPathForTests(TranslationMemoryPath);
        Assert.AreEqual("甲", TranslationMemory.Lookup(["a"], ProviderKey, "zh")[0]);
        TranslationMemory.Store(["b"], ["乙"], ProviderKey, "zh");

        // Other process's file (A+C) lands; merge must surface C and keep
        // this process's dirty B through the next flush.
        File.WriteAllBytes(TranslationMemoryPath, aAndC);
        File.SetLastWriteTimeUtc(TranslationMemoryPath, DateTime.UtcNow.AddSeconds(4));
        Assert.AreEqual("丙", TranslationMemory.Lookup(["c"], ProviderKey, "zh")[0]);
        TranslationMemory.Flush();

        TranslationMemory.SetPathForTests(TranslationMemoryPath);
        var found = TranslationMemory.Lookup(["a", "b", "c"], ProviderKey, "zh");
        CollectionAssert.AreEqual(new[] { "甲", "乙", "丙" }, found);
    }

    [TestMethod]
    public void TranslationMemory_SaltRotationElsewhereDropsLocalEntries()
    {
        TranslationMemory.SetPathForTests(TranslationMemoryPath);
        TranslationMemory.Store(["hello"], ["你好"], ProviderKey, "zh");
        TranslationMemory.Flush();

        // Another process cleared and generated a fresh salt.
        byte[] entropy = Encoding.UTF8.GetBytes("Community.PowerToys.Run.Plugin.Snip/TranslationMemory/salt/v1");
        byte[] cipher = ProtectedData.Protect(
            RandomNumberGenerator.GetBytes(32), entropy, DataProtectionScope.CurrentUser);
        File.WriteAllText(TranslationMemoryPath + ".salt", "dpapi:tm-salt:v1:" + Convert.ToBase64String(cipher));
        File.SetLastWriteTimeUtc(TranslationMemoryPath + ".salt", DateTime.UtcNow.AddSeconds(2));
        File.Delete(TranslationMemoryPath);

        Assert.IsNull(TranslationMemory.Lookup(["hello"], ProviderKey, "zh")[0]);
        Assert.AreEqual(0, TranslationMemory.Count);
    }
}
