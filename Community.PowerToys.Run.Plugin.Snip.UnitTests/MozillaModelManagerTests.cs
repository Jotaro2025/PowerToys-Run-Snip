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

        // Model file already installed and valid; onnx prebuilt (with its
        // integrity sidecar, as a post-upgrade install would have) so the
        // test never runs the graph builder. Only the vocab needs
        // downloading.
        File.WriteAllBytes(Path.Combine(pairDir, "model.en.zhhans.bin"), ModelBytes);
        SeedOnnx(pairDir, [1, 2, 3]);
    }

    private static void SeedOnnx(string pairDir, byte[] onnxBytes)
    {
        File.WriteAllBytes(Path.Combine(pairDir, "model.onnx"), onnxBytes);
        string metadata = JsonSerializer.Serialize(new
        {
            // Current versions, not literals: a converter bump must not
            // silently turn every seeded install "stale" and send these
            // tests down the graph-builder path on fake weights.
            FormatVersion = OnnxMetadata.CurrentFormatVersion,
            ConverterVersion = OnnxMetadata.CurrentConverterVersion,
            Sha256 = Sha256Hex(onnxBytes),
            Size = onnxBytes.Length,
            ModelSourceHash = Sha256Hex(ModelBytes),
            LexSourceHash = (string)null,
        });
        File.WriteAllText(Path.Combine(pairDir, "model.onnx.metadata.json"), metadata);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            if (_root != null && Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leftover GUID temp tree: transient AV/indexer locks on
            // the runner must not fail a test that already passed.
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

        private int _recordsRequests;
        private int _attachmentRequests;

        public int RecordsRequests => Volatile.Read(ref _recordsRequests);

        public int AttachmentRequests => Volatile.Read(ref _attachmentRequests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri.ToString();
            if (url.Contains("/records", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _recordsRequests);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_recordsJson, Encoding.UTF8, "application/json"),
                };
            }

            Interlocked.Increment(ref _attachmentRequests);
            // Widen the race window so concurrent Ensures really overlap.
            await Task.Delay(50, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_vocabCompressed),
            };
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
    public async Task EnsureModel_TamperedOnnxIsDeletedAndReconversionAttempted()
    {
        byte[] vocabCompressed = ZstdHelper.Compress(VocabBytes);
        var handler = new FakeHandler(BuildRecordsJson(vocabCompressed), vocabCompressed);
        using var manager = CreateManager(handler);
        await manager.EnsureModelAsync("en", "zh-Hans");

        // Same size, different bytes: only the recorded SHA-256 catches it.
        string pairDir = Path.Combine(_modelDir, "en_zh-Hans");
        File.WriteAllBytes(Path.Combine(pairDir, "model.onnx"), [9, 9, 9]);

        // Re-conversion from the (fake) source fails, which proves the
        // tampered file was not silently used; it must also be gone, so
        // nothing downstream can load it.
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => manager.EnsureModelAsync("en", "zh-Hans"));
        Assert.IsFalse(File.Exists(Path.Combine(pairDir, "model.onnx")));
        Assert.IsFalse(File.Exists(Path.Combine(pairDir, "model.onnx.metadata.json")));
    }

    [TestMethod]
    public async Task EnsureModel_LegacyOnnxWithoutMetadataIsNotTrusted()
    {
        byte[] vocabCompressed = ZstdHelper.Compress(VocabBytes);
        string pairDir = Path.Combine(_modelDir, "en_zh-Hans");
        File.Delete(Path.Combine(pairDir, "model.onnx.metadata.json"));

        var handler = new FakeHandler(BuildRecordsJson(vocabCompressed), vocabCompressed);
        using var manager = CreateManager(handler);

        // No recorded hash (pre-upgrade install): re-convert from the
        // verified sources instead of blessing the file as-is. The fake
        // source cannot convert, so this surfaces as an error and the
        // unrecorded file is removed.
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => manager.EnsureModelAsync("en", "zh-Hans"));
        Assert.IsFalse(File.Exists(Path.Combine(pairDir, "model.onnx")));
    }

    [TestMethod]
    public async Task EnsureModel_ConcurrentManagersDownloadOnlyOnce()
    {
        byte[] vocabCompressed = ZstdHelper.Compress(VocabBytes);
        var handler = new FakeHandler(BuildRecordsJson(vocabCompressed), vocabCompressed);
        using var first = CreateManager(handler);
        using var second = CreateManager(handler);

        // Two manager instances (as the settings window and the translator
        // create) ensuring the same pair at once must serialize on the
        // path lock: one downloads, the other re-verifies and reuses.
        var results = await Task.WhenAll(
            Task.Run(() => first.EnsureModelAsync("en", "zh-Hans")),
            Task.Run(() => second.EnsureModelAsync("en", "zh-Hans")));

        Assert.AreEqual(1, handler.AttachmentRequests);
        CollectionAssert.AreEqual(VocabBytes, File.ReadAllBytes(results[0].SourceVocabPath));
        Assert.AreEqual(results[0].OnnxModelPath, results[1].OnnxModelPath);
    }

    [TestMethod]
    public void EvaluateOnnxIntegrity_DecidesByRecordedHashSizeAndSources()
    {
        byte[] onnx = [1, 2, 3];
        var metadata = new OnnxMetadata
        {
            FormatVersion = OnnxMetadata.CurrentFormatVersion,
            ConverterVersion = OnnxMetadata.CurrentConverterVersion,
            Sha256 = Sha256Hex(onnx),
            Size = onnx.Length,
            ModelSourceHash = Sha256Hex(ModelBytes),
            LexSourceHash = null,
        };
        string modelHash = Sha256Hex(ModelBytes);

        Assert.AreEqual(
            OnnxIntegrityDecision.UseExisting,
            MozillaModelManager.EvaluateOnnxIntegrity(true, metadata, 3, Sha256Hex(onnx), modelHash, null));
        Assert.AreEqual(
            OnnxIntegrityDecision.Missing,
            MozillaModelManager.EvaluateOnnxIntegrity(false, metadata, 0, null, modelHash, null));
        Assert.AreEqual(
            OnnxIntegrityDecision.Unrecorded,
            MozillaModelManager.EvaluateOnnxIntegrity(true, null, 3, Sha256Hex(onnx), modelHash, null),
            "legacy install without a record must re-convert, not TOFU");
        Assert.AreEqual(
            OnnxIntegrityDecision.Mismatch,
            MozillaModelManager.EvaluateOnnxIntegrity(true, metadata, 3, Sha256Hex([9, 9, 9]), modelHash, null),
            "same-size tampering is caught by the hash");
        Assert.AreEqual(
            OnnxIntegrityDecision.Mismatch,
            MozillaModelManager.EvaluateOnnxIntegrity(true, metadata, 4, null, modelHash, null),
            "size mismatch is rejected without hashing");
        Assert.AreEqual(
            OnnxIntegrityDecision.SourceChanged,
            MozillaModelManager.EvaluateOnnxIntegrity(true, metadata, 3, Sha256Hex(onnx), Sha256Hex(VocabBytes), null),
            "converted from superseded sources must re-convert");
        Assert.AreEqual(
            OnnxIntegrityDecision.SourceChanged,
            MozillaModelManager.EvaluateOnnxIntegrity(true, metadata, 3, Sha256Hex(onnx), modelHash, Sha256Hex(VocabBytes)),
            "a lex file appearing/disappearing changes the conversion");
    }

    [TestMethod]
    public void OnnxMetadata_RoundTripsAndCorruptSidecarParsesAsNull()
    {
        var metadata = new OnnxMetadata
        {
            FormatVersion = 1,
            ConverterVersion = 1,
            Sha256 = Sha256Hex([1, 2, 3]),
            Size = 3,
            ModelSourceHash = Sha256Hex(ModelBytes),
            LexSourceHash = null,
        };

        var parsed = MozillaModelManager.TryParseOnnxMetadata(
            MozillaModelManager.SerializeOnnxMetadata(metadata));
        Assert.IsNotNull(parsed);
        Assert.AreEqual(metadata.Sha256, parsed.Sha256);
        Assert.AreEqual(metadata.Size, parsed.Size);
        Assert.AreEqual(metadata.ModelSourceHash, parsed.ModelSourceHash);
        Assert.IsNull(parsed.LexSourceHash);

        Assert.IsNull(MozillaModelManager.TryParseOnnxMetadata("{not json"));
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
