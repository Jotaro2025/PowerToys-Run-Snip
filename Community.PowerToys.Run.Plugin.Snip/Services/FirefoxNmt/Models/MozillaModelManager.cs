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
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using FirefoxNmt.Converter;
using ZstdSharp;

namespace FirefoxNmt.Models;

public sealed record ModelPaths(
    string Directory,
    string OnnxModelPath,
    string SourceVocabPath,
    string TargetVocabPath,
    string? LexPath);

public sealed record InstalledLanguagePack(
    string FromLang,
    string ToLang,
    string DirectoryPath,
    long SizeBytes,
    bool IsOnnxReady);

public sealed class MozillaModelManager : IDisposable
{
    private const string RecordsUrl = "https://firefox.settings.services.mozilla.com/v1/buckets/main-preview/collections/translations-models-v2/records";
    private const string AttachmentsBaseUrl = "https://firefox-settings-attachments.cdn.mozilla.net";

    /// <summary>How long the cached model registry is trusted before a refresh is attempted.</summary>
    internal static readonly TimeSpan RecordsCacheTtl = TimeSpan.FromDays(7);

    /// <summary>Upper bound for the records JSON download (real payload is well under 1 MB).</summary>
    private const long MaxRecordsBytes = 16 * 1024 * 1024;

    /// <summary>
    /// Upper bound for one decompressed model file. Real Bergamot files are
    /// tens of MB; this only stops a corrupt/hostile archive from filling
    /// the disk during decompression.
    /// </summary>
    private const long MaxDecompressedBytes = 512 * 1024 * 1024;

    private readonly string _modelDir;
    private readonly string _configDir;
    private readonly bool _offline;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _pairLocks = new(StringComparer.OrdinalIgnoreCase);
    private List<RecordItem>? _records;
    private DateTime _recordsLoadedUtc = DateTime.MinValue;

    public static string DefaultModelDirectory
    {
        get
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(appData, "firefoxnmt", "models");
        }
    }

    public string ModelDirectory => _modelDir;

    public string ConfigDirectory => _configDir;

    public MozillaModelManager(string? modelDir = null, string? configDir = null, bool offline = false, HttpClient? httpClient = null)
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _modelDir = string.IsNullOrWhiteSpace(modelDir) ? Path.Combine(appData, "firefoxnmt", "models") : modelDir.Trim();
        _configDir = string.IsNullOrWhiteSpace(configDir) ? Path.Combine(appData, "firefoxnmt", "config") : configDir.Trim();
        _offline = offline;
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    }

    public async Task<IReadOnlyList<RecordItem>> GetRecordsAsync(CancellationToken ct = default)
    {
        if (_records is not null && DateTime.UtcNow - _recordsLoadedUtc < RecordsCacheTtl)
            return _records;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_records is not null && DateTime.UtcNow - _recordsLoadedUtc < RecordsCacheTtl)
                return _records;

            Directory.CreateDirectory(_configDir);
            Directory.CreateDirectory(_modelDir);
            string cachePath = Path.Combine(_configDir, "records.json");

            List<RecordItem>? cached = null;
            bool cacheFresh = false;
            if (File.Exists(cachePath))
            {
                try
                {
                    string cachedJson = await File.ReadAllTextAsync(cachePath, ct);
                    if (!string.IsNullOrWhiteSpace(cachedJson))
                    {
                        cached = ParseRecords(cachedJson);
                        cacheFresh = DateTime.UtcNow - File.GetLastWriteTimeUtc(cachePath) < RecordsCacheTtl;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                {
                    // Corrupt cache: fall through to network fetch.
                    cached = null;
                }
            }

            if (cached is not null && (cacheFresh || _offline))
            {
                // Fresh cache for instant startup; in offline mode the cache
                // is used regardless of age (explicit user choice).
                _records = cached;
                _recordsLoadedUtc = DateTime.UtcNow;
                return _records;
            }

            if (!_offline)
            {
                try
                {
                    _records = await FetchAndCacheRecordsAsync(cachePath, ct).ConfigureAwait(false);
                    return _records;
                }
                catch (Exception ex) when (cached is not null
                    && ex is HttpRequestException or IOException or InvalidDataException or JsonException)
                {
                    // Stale cache beats no registry: its hashes still pin the
                    // model files, so downloads remain integrity-checked.
                    _records = cached;
                    _recordsLoadedUtc = DateTime.UtcNow;
                    return _records;
                }
            }

            if (cached is not null)
            {
                _records = cached;
                _recordsLoadedUtc = DateTime.UtcNow;
                return _records;
            }

            throw new InvalidOperationException("Model registry not found locally and offline mode is enabled.");
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<IReadOnlyList<RecordItem>> RefreshRecordsAsync(CancellationToken ct = default)
    {
        if (_offline)
            throw new InvalidOperationException("Cannot refresh model registry while offline mode is enabled.");

        await _initLock.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(_configDir);
            Directory.CreateDirectory(_modelDir);
            string cachePath = Path.Combine(_configDir, "records.json");
            _records = await FetchAndCacheRecordsAsync(cachePath, ct).ConfigureAwait(false);
            return _records;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>Streams the records JSON with a size cap and caches it atomically.</summary>
    private async Task<List<RecordItem>> FetchAndCacheRecordsAsync(string cachePath, CancellationToken ct)
    {
        using var response = await _http.GetAsync(RecordsUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await CopyCappedAsync(input, buffer, MaxRecordsBytes, "model registry", ct).ConfigureAwait(false);
        string json = System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        var records = ParseRecords(json);

        string tmp = cachePath + ".tmp";
        await File.WriteAllTextAsync(tmp, json, ct).ConfigureAwait(false);
        File.Move(tmp, cachePath, overwrite: true);
        _recordsLoadedUtc = DateTime.UtcNow;
        return records;
    }

    public async Task<IReadOnlyList<(string FromLang, string ToLang)>> GetAvailableLanguagePairsAsync(CancellationToken ct = default)
    {
        var records = await GetRecordsAsync(ct).ConfigureAwait(false);
        return records
            .Where(r => !string.IsNullOrWhiteSpace(r.SourceLanguage) && !string.IsNullOrWhiteSpace(r.TargetLanguage))
            .Select(r => (r.SourceLanguage, r.TargetLanguage))
            .Distinct()
            .OrderBy(p => p.SourceLanguage, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.TargetLanguage, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<InstalledLanguagePack> GetInstalledLanguagePacks()
    {
        if (!Directory.Exists(_modelDir))
            return [];

        var list = new List<InstalledLanguagePack>();
        foreach (string dir in Directory.EnumerateDirectories(_modelDir))
        {
            string name = Path.GetFileName(dir);
            int sep = name.IndexOf('_');
            if (sep <= 0 || sep >= name.Length - 1)
                continue;

            string fromLang = name[..sep];
            string toLang = name[(sep + 1)..];
            long size = 0;
            bool hasOnnx = File.Exists(Path.Combine(dir, "model.onnx"));
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    size += new FileInfo(file).Length;
                }
            }
            catch
            {
                // Ignore transient file access errors when enumerating.
            }

            if (size > 0)
                list.Add(new InstalledLanguagePack(fromLang, toLang, dir, size, hasOnnx));
        }

        return list
            .OrderBy(p => p.FromLang, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.ToLang, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool IsLanguagePairInstalled(string fromLang, string toLang)
    {
        string pairDir = Path.Combine(_modelDir, $"{fromLang}_{toLang}");
        return File.Exists(Path.Combine(pairDir, "model.onnx"));
    }

    public bool RemoveLanguagePair(string fromLang, string toLang)
    {
        string pairDir = Path.Combine(_modelDir, $"{fromLang}_{toLang}");
        if (!Directory.Exists(pairDir))
            return false;

        Directory.Delete(pairDir, recursive: true);
        return true;
    }

    public async Task<bool> HasLanguagePairAsync(string fromLang, string toLang, CancellationToken ct = default)
    {
        var records = await GetRecordsAsync(ct);
        return records.Any(r => r.SourceLanguage == fromLang && r.TargetLanguage == toLang);
    }

    public async Task<ModelPaths> EnsureModelAsync(string fromLang, string toLang, CancellationToken ct = default)
    {
        var records = await GetRecordsAsync(ct);
        var pairRecords = records
            .Where(r => r.SourceLanguage == fromLang && r.TargetLanguage == toLang)
            .ToList();

        if (pairRecords.Count == 0)
            throw new NotSupportedException($"Language pair '{fromLang}->{toLang}' is not available in Firefox NMT records.");

        string latestVersion = pairRecords
            .Select(r => r.Version)
            .OrderByDescending(v => Version.TryParse(v, out var parsed) ? parsed : new Version(0, 0), Comparer<Version>.Default)
            .First();

        var active = pairRecords.Where(r => r.Version == latestVersion).ToList();
        string pairKey = $"{fromLang}_{toLang}";
        var pairLock = _pairLocks.GetOrAdd(pairKey, _ => new SemaphoreSlim(1, 1));
        await pairLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string pairDir = Path.Combine(_modelDir, pairKey);
            Directory.CreateDirectory(pairDir);

            string? modelPath = null, srcVocab = null, trgVocab = null, lexPath = null;
            bool rebuildOnnx = false;

            foreach (var item in active)
            {
                // Fail closed on missing integrity metadata: an attachment
                // without hash/size (or a record without the decompressed
                // hash) is never downloaded or trusted.
                if (string.IsNullOrWhiteSpace(item.Attachment.Hash)
                    || item.Attachment.Size <= 0
                    || string.IsNullOrWhiteSpace(item.DecompressedHash))
                {
                    throw new InvalidDataException(
                        $"Model record for {item.FileType} ({fromLang}->{toLang}) is missing hash/size metadata; refusing to use it.");
                }

                string targetName = SanitizeFilename(item.Attachment.Filename.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)
                    ? item.Attachment.Filename[..^4]
                    : item.Attachment.Filename);
                string destPath = Path.Combine(pairDir, targetName);

                // Re-verify files already on disk: a corrupt or tampered
                // model file must not be loaded just because it exists.
                bool usable = File.Exists(destPath)
                    && string.Equals(
                        await HashFileAsync(destPath, ct).ConfigureAwait(false),
                        item.DecompressedHash,
                        StringComparison.OrdinalIgnoreCase);
                if (!usable)
                {
                    if (_offline)
                        throw new FileNotFoundException($"Missing or corrupt model file in offline mode: {destPath}");

                    await DownloadAndInstallAsync(item, destPath, ct).ConfigureAwait(false);
                    if (item.FileType is "model" or "lex")
                        rebuildOnnx = true;
                }

                switch (item.FileType)
                {
                    case "model": modelPath = destPath; break;
                    case "vocab": srcVocab ??= destPath; trgVocab ??= destPath; break;
                    case "srcvocab": srcVocab = destPath; break;
                    case "trgvocab": trgVocab = destPath; break;
                    case "lex": lexPath = destPath; break;
                }
            }

            if (modelPath is null || srcVocab is null || trgVocab is null)
                throw new InvalidDataException($"Incomplete model files for {fromLang}->{toLang}.");

            string onnxPath = Path.Combine(pairDir, "model.onnx");
            if (rebuildOnnx || !File.Exists(onnxPath))
            {
                var release = ReleaseReader.Read(modelPath);
                byte[] onnxBytes = OnnxGraphBuilder.Build(release, QuantizationMode.QAll, shortlist: lexPath is not null);
                string tmpOnnx = onnxPath + ".tmp";
                await File.WriteAllBytesAsync(tmpOnnx, onnxBytes, ct).ConfigureAwait(false);
                File.Move(tmpOnnx, onnxPath, overwrite: true);
            }

            return new ModelPaths(pairDir, onnxPath, srcVocab, trgVocab, lexPath);
        }
        finally
        {
            pairLock.Release();
        }
    }

    /// <summary>
    /// Streams one attachment to disk (never fully into memory), verifying
    /// the compressed size + SHA-256 from the registry <em>before</em>
    /// decompression, then the decompressed SHA-256 before the file is
    /// moved into place. Any mismatch deletes the temporary files and
    /// throws; nothing unverified is installed.
    /// </summary>
    private async Task DownloadAndInstallAsync(RecordItem item, string destPath, CancellationToken ct)
    {
        string url = $"{AttachmentsBaseUrl}/{item.Attachment.Location.TrimStart('/')}";
        string downloadTmp = destPath + ".download.tmp";
        string installTmp = destPath + ".tmp";
        try
        {
            using (var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long declared && declared != item.Attachment.Size)
                    throw new InvalidDataException($"Size mismatch for {item.Attachment.Filename}: registry says {item.Attachment.Size} bytes, server declares {declared}.");

                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(
                    downloadTmp, FileMode.Create, FileAccess.Write, FileShare.None,
                    bufferSize: 81920, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
                var (bytes, hash) = await CopyWithHashAsync(input, output, item.Attachment.Size, item.Attachment.Filename, ct).ConfigureAwait(false);
                if (bytes != item.Attachment.Size
                    || !string.Equals(hash, item.Attachment.Hash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"SHA-256/size mismatch for downloaded {item.Attachment.Filename}; refusing to decompress.");
                }
            }

            string decompressedHash;
            if (item.Attachment.Filename.EndsWith(".zst", StringComparison.OrdinalIgnoreCase))
            {
                await using var compressedInput = File.OpenRead(downloadTmp);
                using var zstd = new DecompressionStream(compressedInput);
                await using var output = new FileStream(
                    installTmp, FileMode.Create, FileAccess.Write, FileShare.None,
                    bufferSize: 81920, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
                (_, decompressedHash) = await CopyWithHashAsync(zstd, output, MaxDecompressedBytes, item.Attachment.Filename, ct).ConfigureAwait(false);
            }
            else
            {
                File.Copy(downloadTmp, installTmp, overwrite: true);
                decompressedHash = await HashFileAsync(installTmp, ct).ConfigureAwait(false);
            }

            if (!string.Equals(decompressedHash, item.DecompressedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Decompressed SHA-256 mismatch for {item.Attachment.Filename}; refusing to install.");

            File.Move(installTmp, destPath, overwrite: true);
        }
        finally
        {
            TryDelete(downloadTmp);
            TryDelete(installTmp);
        }
    }

    /// <summary>Copies at most <paramref name="maxBytes"/> bytes, returning the count and SHA-256 hex.</summary>
    private static async Task<(long Bytes, string Hash)> CopyWithHashAsync(
        Stream input, Stream output, long maxBytes, string displayName, CancellationToken ct)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"Download of {displayName} exceeds the expected size ({maxBytes} bytes); aborting.");

            hasher.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        await output.FlushAsync(ct).ConfigureAwait(false);
        return (total, Convert.ToHexStringLower(hasher.GetHashAndReset()));
    }

    private static async Task CopyCappedAsync(Stream input, Stream output, long maxBytes, string displayName, CancellationToken ct)
        => await CopyWithHashAsync(input, output, maxBytes, displayName, ct).ConfigureAwait(false);

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Temporary file; a later run overwrites or ignores it.
        }
    }

    public void Dispose()
    {
        _initLock.Dispose();
        foreach (var pairLock in _pairLocks.Values)
            pairLock.Dispose();
        _pairLocks.Clear();
        if (_ownsHttp)
            _http.Dispose();
    }

    private static List<RecordItem> ParseRecords(string json)
    {
        var doc = JsonSerializer.Deserialize<RecordsResponse>(json);
        return doc?.Data ?? throw new InvalidDataException("Invalid Firefox records JSON.");
    }

    private static string SanitizeFilename(string name)
    {
        string file = Path.GetFileName(name);
        if (string.IsNullOrWhiteSpace(file) || file != name)
            throw new InvalidDataException($"Unsafe attachment filename: {name}");
        return file;
    }
}

public sealed class RecordsResponse
{
    [JsonPropertyName("data")]
    public List<RecordItem> Data { get; set; } = [];
}

public sealed class RecordItem
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("fileType")] public string FileType { get; set; } = string.Empty;
    [JsonPropertyName("sourceLanguage")] public string SourceLanguage { get; set; } = string.Empty;
    [JsonPropertyName("targetLanguage")] public string TargetLanguage { get; set; } = string.Empty;
    [JsonPropertyName("decompressedHash")] public string? DecompressedHash { get; set; }
    [JsonPropertyName("attachment")] public AttachmentInfo Attachment { get; set; } = new();
}

public sealed class AttachmentInfo
{
    [JsonPropertyName("filename")] public string Filename { get; set; } = string.Empty;
    [JsonPropertyName("location")] public string Location { get; set; } = string.Empty;
    [JsonPropertyName("hash")] public string Hash { get; set; } = string.Empty;
    [JsonPropertyName("size")] public long Size { get; set; }
}
