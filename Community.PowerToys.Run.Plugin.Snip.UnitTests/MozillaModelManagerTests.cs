// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using FirefoxNmt.Internal;
using FirefoxNmt.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class MozillaModelManagerTests
{
    private static readonly byte[] ModelBytes = Encoding.UTF8.GetBytes("fake-model-weights");
    private static readonly byte[] VocabBytes = Encoding.UTF8.GetBytes("fake-vocab-content");

    private string _root;
    private string _modelDir;
    private string _configDir;

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "snip-mmm-" + Guid.NewGuid().ToString("N"));
        _modelDir = Path.Combine(_root, "models");
        _configDir = Path.Combine(_root, "config");
        string pairDir = Path.Combine(_modelDir, "en_zh-Hans");
        Directory.CreateDirectory(pairDir);

        // Model file already installed and valid; onnx prebuilt so the test
        // never runs the graph builder. Only the vocab needs downloading.
        File.WriteAllBytes(Path.Combine(pairDir, "model.en.zhhans.bin"), ModelBytes);
        File.WriteAllBytes(Path.Combine(pairDir, "model.onnx"), [1, 2, 3]);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly string _recordsJson;
        private readonly byte[] _vocabCompressed;

        public FakeHandler(string recordsJson, byte[] vocabCompressed)
        {
            _recordsJson = recordsJson;
            _vocabCompressed = vocabCompressed;
        }

        public int RecordsRequests { get; private set; }

        public int AttachmentRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri.ToString();
            if (url.Contains("/records", StringComparison.Ordinal))
            {
                RecordsRequests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_recordsJson, Encoding.UTF8, "application/json"),
                });
            }

            AttachmentRequests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_vocabCompressed),
            });
        }
    }

    private static string Sha256Hex(byte[] bytes)
        => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private string BuildRecordsJson(byte[] vocabCompressed, string vocabHashOverride = null, string vocabDecompressedHashOverride = null)
    {
        byte[] modelCompressed = ZstdHelper.Compress(ModelBytes);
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
                    decompressedHash = Sha256Hex(ModelBytes),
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
                    decompressedHash = vocabDecompressedHashOverride ?? Sha256Hex(VocabBytes),
                    attachment = new
                    {
                        filename = "vocab.en.zhhans.spm.zst",
                        location = "attachments/vocab.en.zhhans.spm.zst",
                        hash = vocabHashOverride ?? Sha256Hex(vocabCompressed),
                        size = vocabCompressed.Length,
                    },
                },
            },
        };
        return JsonSerializer.Serialize(records);
    }

    private MozillaModelManager CreateManager(FakeHandler handler, bool offline = false)
        => new MozillaModelManager(_modelDir, _configDir, offline, new HttpClient(handler));

    [TestMethod]
    public async Task EnsureModel_DownloadsStreamsAndVerifiesAttachment()
    {
        byte[] vocabCompressed = ZstdHelper.Compress(VocabBytes);
        var handler = new FakeHandler(BuildRecordsJson(vocabCompressed), vocabCompressed);
        using var manager = CreateManager(handler);

        var paths = await manager.EnsureModelAsync("en", "zh-Hans");

        CollectionAssert.AreEqual(VocabBytes, File.ReadAllBytes(paths.SourceVocabPath));
        Assert.AreEqual(1, handler.AttachmentRequests);
        Assert.IsEmpty(Directory.GetFiles(Path.GetDirectoryName(paths.SourceVocabPath), "*.tmp"));
    }

    [TestMethod]
    public async Task EnsureModel_CompressedHashMismatchIsRejectedBeforeInstall()
    {
        byte[] vocabCompressed = ZstdHelper.Compress(VocabBytes);
        var handler = new FakeHandler(
            BuildRecordsJson(vocabCompressed, vocabHashOverride: Sha256Hex(Encoding.UTF8.GetBytes("other"))),
            vocabCompressed);
        using var manager = CreateManager(handler);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => manager.EnsureModelAsync("en", "zh-Hans"));
        Assert.IsFalse(File.Exists(Path.Combine(_modelDir, "en_zh-Hans", "vocab.en.zhhans.spm")));
    }

    [TestMethod]
    public async Task EnsureModel_MissingHashMetadataIsRejectedWithoutDownload()
    {
        byte[] vocabCompressed = ZstdHelper.Compress(VocabBytes);
        var handler = new FakeHandler(
            BuildRecordsJson(vocabCompressed, vocabHashOverride: string.Empty),
            vocabCompressed);
        using var manager = CreateManager(handler);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => manager.EnsureModelAsync("en", "zh-Hans"));
        Assert.AreEqual(0, handler.AttachmentRequests, "no download may start without integrity metadata");
    }

    [TestMethod]
    public async Task EnsureModel_CorruptExistingFileIsReverifiedAndRedownloaded()
    {
        byte[] vocabCompressed = ZstdHelper.Compress(VocabBytes);
        string vocabPath = Path.Combine(_modelDir, "en_zh-Hans", "vocab.en.zhhans.spm");
        File.WriteAllBytes(vocabPath, Encoding.UTF8.GetBytes("tampered"));

        var handler = new FakeHandler(BuildRecordsJson(vocabCompressed), vocabCompressed);
        using var manager = CreateManager(handler);
        var paths = await manager.EnsureModelAsync("en", "zh-Hans");

        CollectionAssert.AreEqual(VocabBytes, File.ReadAllBytes(paths.SourceVocabPath));
        Assert.AreEqual(1, handler.AttachmentRequests, "corrupt on-disk file must be re-downloaded, not trusted");
    }

    [TestMethod]
    public async Task EnsureModel_CorruptExistingFileInOfflineModeThrows()
    {
        byte[] vocabCompressed = ZstdHelper.Compress(VocabBytes);

        // Populate the records cache online first.
        var onlineHandler = new FakeHandler(BuildRecordsJson(vocabCompressed), vocabCompressed);
        using (var online = CreateManager(onlineHandler))
        {
            await online.EnsureModelAsync("en", "zh-Hans");
        }

        File.WriteAllBytes(
            Path.Combine(_modelDir, "en_zh-Hans", "vocab.en.zhhans.spm"),
            Encoding.UTF8.GetBytes("tampered"));

        var offlineHandler = new FakeHandler(BuildRecordsJson(vocabCompressed), vocabCompressed);
        using var offline = CreateManager(offlineHandler, offline: true);
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => offline.EnsureModelAsync("en", "zh-Hans"));
    }

    [TestMethod]
    public async Task RecordsCache_ExpiredCacheIsRefreshedFreshCacheIsNot()
    {
        byte[] vocabCompressed = ZstdHelper.Compress(VocabBytes);
        Directory.CreateDirectory(_configDir);
        string cachePath = Path.Combine(_configDir, "records.json");
        File.WriteAllText(cachePath, BuildRecordsJson(vocabCompressed));
        File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow.AddDays(-8));

        var handler = new FakeHandler(BuildRecordsJson(vocabCompressed), vocabCompressed);
        using (var manager = CreateManager(handler))
        {
            await manager.GetRecordsAsync();
        }

        Assert.AreEqual(1, handler.RecordsRequests, "stale records cache must be refreshed when online");

        using (var manager = CreateManager(handler))
        {
            await manager.GetRecordsAsync();
        }

        Assert.AreEqual(1, handler.RecordsRequests, "fresh records cache must be reused");
    }
}
