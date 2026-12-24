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
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using FirefoxNmt.Converter;
using ZstdSharp;
using DownloadPathLock = Community.PowerToys.Run.Plugin.Snip.Services.DownloadPathLock;
using SafeDirectoryDelete = Community.PowerToys.Run.Plugin.Snip.Services.SafeDirectoryDelete;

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

/// <summary>
/// Downloads and verifies Firefox Translations (Bergamot) model files.
/// </summary>
/// <remarks>
/// Trust root, stated plainly: the model registry is Mozilla's Remote
/// Settings collection fetched over HTTPS from a fixed Mozilla host, and
/// every attachment is pinned by the SHA-256/size in that registry
/// (compressed and decompressed), with the converted model.onnx bound to
/// those hashes by its sidecar. The registry response itself is NOT
/// signature-verified here (Remote Settings x5u chain verification is not
/// implemented), and the cached <c>records.json</c> in the user profile is
/// plain JSON: an attacker who can rewrite it — or MITM Mozilla's TLS —
/// can pin hashes of their choosing. That is the same trust Firefox
/// places in the endpoint minus its signature check; a built-in pinned
/// hash manifest was rejected because Mozilla publishes new model
/// versions independently of plugin releases, so pinning would break
/// model updates (and new language pairs) until a plugin update. The
/// mitigations in place: fixed HTTPS hosts, strict validation of every
/// registry field that reaches a path/URL (language codes, file types,
/// attachment location/filename, hash format, size bounds), and
/// fail-closed hash verification before anything is installed or loaded.
/// </remarks>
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

    /// <summary>
    /// Process-wide client for model downloads. Managers are created and
    /// disposed per translator instance, so a per-manager HttpClient would
    /// churn sockets (TIME_WAIT) and lose connection reuse across the
    /// records fetch and the attachment downloads. The pooled handler
    /// recycles connections periodically so DNS changes are still picked
    /// up. Never disposed; injected clients (tests) stay caller-owned.
    /// </summary>
    private static readonly HttpClient SharedHttp = new(
        new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),

            // Redirects are followed manually (GetWithRedirectValidationAsync)
            // so a response cannot bounce the registry fetch — the trust
            // root that pins every model hash — to an arbitrary host.
            AllowAutoRedirect = false,
        })
    {
        Timeout = TimeSpan.FromMinutes(5),
    };

    private readonly string _modelDir;
    private readonly string _configDir;
    private readonly bool _offline;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _initLock = new(1, 1);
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

    public MozillaModelManager(string? modelDir = null, string? configDir = null, bool offline = false, HttpClient? httpClient = null)
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _modelDir = string.IsNullOrWhiteSpace(modelDir) ? Path.Combine(appData, "firefoxnmt", "models") : modelDir.Trim();
        _configDir = string.IsNullOrWhiteSpace(configDir) ? Path.Combine(appData, "firefoxnmt", "config") : configDir.Trim();
        _offline = offline;
        _http = httpClient ?? SharedHttp;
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
                    // Same cap as the download: a tampered/foreign cache
                    // file must not be loaded whole into memory.
                    if (new FileInfo(cachePath).Length > MaxRecordsBytes)
                        throw new InvalidDataException("Cached model registry exceeds the size cap.");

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
        using var response = await GetWithRedirectValidationAsync(
            RecordsUrl, requireMozillaHost: true, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await CopyCappedAsync(input, buffer, MaxRecordsBytes, "model registry", ct).ConfigureAwait(false);
        string json = System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        var records = ParseRecords(json);

        // Unique temp name: registry fetches are not serialized across
        // processes (or across language pairs), so a fixed ".tmp" name
        // would let two fetchers overwrite each other's cache write.
        string tmp = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, json, ct).ConfigureAwait(false);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tmp, cachePath, overwrite: true);
                    break;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 8)
                {
                    // Another fetcher is replacing the cache right now;
                    // on Windows overwrite-move can surface as UnauthorizedAccessException.
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            TryDelete(tmp);
        }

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
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(_modelDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        foreach (string dir in directories)
        {
            // A junction/symlink in the model dir is not a language pack;
            // enumerating through it would count (and a later remove
            // could be aimed at) files outside the model directory.
            try
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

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
                foreach (string file in Directory.EnumerateFiles(
                    dir,
                    "*",
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                        IgnoreInaccessible = true,
                    }))
                {
                    long length = new FileInfo(file).Length;
                    size = length > long.MaxValue - size ? long.MaxValue : size + length;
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
        if (!IsValidLanguageCode(fromLang) || !IsValidLanguageCode(toLang))
            return false;

        string pairDir = Path.Combine(_modelDir, $"{fromLang}_{toLang}");
        return File.Exists(Path.Combine(pairDir, "model.onnx"));
    }

    public bool RemoveLanguagePair(string fromLang, string toLang)
    {
        // Language codes reach a recursive delete: anything that is not a
        // plain BCP-47-ish code (path separators, "..", rooted paths from
        // a tampered registry or settings value) is refused outright.
        if (!IsValidLanguageCode(fromLang) || !IsValidLanguageCode(toLang))
            return false;

        string pairDir = Path.Combine(_modelDir, $"{fromLang}_{toLang}");
        if (!Directory.Exists(pairDir))
            return false;

        // Never delete under an in-flight Ensure (this or another process):
        // report "not removed" instead of corrupting a download/conversion.
        if (!DownloadPathLock.TryAcquire(pairDir, out IDisposable? lease))
            return false;

        using (lease)
        {
            if (!Directory.Exists(pairDir))
                return false;

            SafeDirectoryDelete.DeleteRecursive(pairDir);
            return true;
        }
    }

    public async Task<bool> HasLanguagePairAsync(string fromLang, string toLang, CancellationToken ct = default)
    {
        var records = await GetRecordsAsync(ct);
        return records.Any(r => r.SourceLanguage == fromLang && r.TargetLanguage == toLang);
    }

    public async Task<ModelPaths> EnsureModelAsync(string fromLang, string toLang, CancellationToken ct = default)
    {
        if (!IsValidLanguageCode(fromLang) || !IsValidLanguageCode(toLang))
            throw new ArgumentException($"Invalid language code: '{fromLang}' -> '{toLang}'.");

        ct.ThrowIfCancellationRequested();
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
        string pairDir = Path.Combine(_modelDir, pairKey);

        // Serialize the whole verify/download/convert transaction for this
        // pair across manager instances and processes. Without this, two
        // concurrent Ensures share the same ".tmp" names and can move a
        // half-written file over a good one. Callers that wait here then
        // re-verify on disk and normally find everything already installed.
        using IDisposable pairLease = await DownloadPathLock.AcquireAsync(pairDir, ct).ConfigureAwait(false);
        {
            Directory.CreateDirectory(pairDir);

            var destHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? modelPath = null, srcVocab = null, trgVocab = null, lexPath = null;
            string? modelSourceHash = null, lexSourceHash = null;
            bool rebuildOnnx = false;

            foreach (var item in active)
            {
                // Fail closed on missing integrity metadata: an attachment
                // without hash/size (or a record without the decompressed
                // hash) is never downloaded or trusted.
                if (!IsKnownFileType(item.FileType)
                    || !IsSha256Hex(item.Attachment.Hash)
                    || !IsSha256Hex(item.DecompressedHash)
                    || item.Attachment.Size <= 0
                    || item.Attachment.Size > MaxDecompressedBytes
                    || !IsValidAttachmentLocation(item.Attachment.Location))
                {
                    throw new InvalidDataException(
                        $"Model record for {item.FileType} ({fromLang}->{toLang}) has missing or invalid hash/size/location metadata; refusing to use it.");
                }

                string targetName = SanitizeFilename(item.Attachment.Filename.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)
                    ? item.Attachment.Filename[..^4]
                    : item.Attachment.Filename);
                string destPath = Path.Combine(pairDir, targetName);

                // Two records landing on the same file with different
                // content would overwrite each other and leave one path
                // pointing at the other's bytes (e.g. modelPath holding
                // the vocab). Same file + same hash is a shared vocab.
                if (destHashes.TryGetValue(destPath, out string? seenHash)
                    && !string.Equals(seenHash, item.DecompressedHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Model records for {fromLang}->{toLang} collide on file '{targetName}' with different hashes; refusing to use them.");
                }

                destHashes[destPath] = item.DecompressedHash!;

                // Re-verify files already on disk: a corrupt or tampered
                // model file must not be loaded just because it exists.
                bool usable = File.Exists(destPath)
                    && new FileInfo(destPath).Length <= MaxDecompressedBytes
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
                    case "model": modelPath = destPath; modelSourceHash = item.DecompressedHash; break;
                    case "vocab": srcVocab ??= destPath; trgVocab ??= destPath; break;
                    case "srcvocab": srcVocab = destPath; break;
                    case "trgvocab": trgVocab = destPath; break;
                    case "lex": lexPath = destPath; lexSourceHash = item.DecompressedHash; break;
                }
            }

            if (modelPath is null || srcVocab is null || trgVocab is null)
                throw new InvalidDataException($"Incomplete model files for {fromLang}->{toLang}.");

            string onnxPath = Path.Combine(pairDir, "model.onnx");
            string metadataPath = onnxPath + OnnxMetadataSuffix;

            // The converted model is re-verified like every downloaded
            // file, not trusted for merely existing: its SHA-256/size and
            // the registry hashes of the sources it was converted from are
            // recorded at conversion time (see OnnxMetadata) and checked
            // here, under the pair lock, before the path is handed to the
            // ONNX runtime. Anything else — tampered, truncated, converted
            // from superseded sources, or a legacy install with no recorded
            // hash — is deleted and re-converted from the sources verified
            // above. Re-conversion is local (no download, works offline),
            // so legacy installs pay one conversion instead of having
            // their existing file blessed sight-unseen (TOFU), which would
            // permanently enshrine a pre-existing corruption/tampering.
            var decision = rebuildOnnx
                ? OnnxIntegrityDecision.SourceChanged
                : await EvaluateOnnxAsync(onnxPath, metadataPath, modelSourceHash, lexSourceHash, ct)
                    .ConfigureAwait(false);
            if (decision != OnnxIntegrityDecision.UseExisting)
            {
                ct.ThrowIfCancellationRequested();
                TryDelete(onnxPath);
                TryDelete(metadataPath);

                var release = ReleaseReader.Read(modelPath);
                byte[] onnxBytes = OnnxGraphBuilder.Build(release, QuantizationMode.QAll, shortlist: lexPath is not null);
                var metadata = new OnnxMetadata
                {
                    FormatVersion = OnnxMetadata.CurrentFormatVersion,
                    ConverterVersion = OnnxMetadata.CurrentConverterVersion,
                    Sha256 = Convert.ToHexStringLower(SHA256.HashData(onnxBytes)),
                    Size = onnxBytes.LongLength,
                    ModelSourceHash = modelSourceHash,
                    LexSourceHash = lexSourceHash,
                };

                ct.ThrowIfCancellationRequested();
                string tmpOnnx = onnxPath + ".tmp";
                await File.WriteAllBytesAsync(tmpOnnx, onnxBytes, ct).ConfigureAwait(false);
                File.Move(tmpOnnx, onnxPath, overwrite: true);

                // Metadata last: a crash between the two moves leaves an
                // unrecorded model.onnx, which the next Ensure re-converts
                // rather than trusts.
                string tmpMetadata = metadataPath + ".tmp";
                await File.WriteAllTextAsync(tmpMetadata, SerializeOnnxMetadata(metadata), ct).ConfigureAwait(false);
                File.Move(tmpMetadata, metadataPath, overwrite: true);
            }

            return new ModelPaths(pairDir, onnxPath, srcVocab, trgVocab, lexPath);
        }
    }

    /// <summary>Suffix of the sidecar recording model.onnx integrity metadata.</summary>
    internal const string OnnxMetadataSuffix = ".metadata.json";

    /// <summary>
    /// Reads the recorded metadata (if any) and hashes the existing
    /// model.onnx when its size matches, then decides whether it may be
    /// used. Size is checked first so a truncated/replaced file is
    /// rejected without hashing it.
    /// </summary>
    private static async Task<OnnxIntegrityDecision> EvaluateOnnxAsync(
        string onnxPath, string metadataPath, string? modelSourceHash, string? lexSourceHash, CancellationToken ct)
    {
        if (!File.Exists(onnxPath))
            return OnnxIntegrityDecision.Missing;

        OnnxMetadata? metadata = null;
        if (File.Exists(metadataPath) && new FileInfo(metadataPath).Length <= 64 * 1024)
        {
            try
            {
                metadata = TryParseOnnxMetadata(await File.ReadAllTextAsync(metadataPath, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                metadata = null;
            }
        }

        long actualSize = new FileInfo(onnxPath).Length;
        string? actualHash = metadata is not null && metadata.Size == actualSize
            ? await HashFileAsync(onnxPath, ct).ConfigureAwait(false)
            : null;
        return EvaluateOnnxIntegrity(
            onnxExists: true, metadata, actualSize, actualHash, modelSourceHash, lexSourceHash);
    }

    /// <summary>Pure integrity decision for an existing model.onnx; see <see cref="OnnxMetadata"/>.</summary>
    internal static OnnxIntegrityDecision EvaluateOnnxIntegrity(
        bool onnxExists,
        OnnxMetadata? metadata,
        long actualSize,
        string? actualHash,
        string? modelSourceHash,
        string? lexSourceHash)
    {
        if (!onnxExists)
            return OnnxIntegrityDecision.Missing;

        // No (readable, current-format) record: legacy install or a crash
        // mid-conversion. Never bless the file as-is; re-convert.
        if (metadata is null
            || metadata.FormatVersion != OnnxMetadata.CurrentFormatVersion
            || metadata.ConverterVersion != OnnxMetadata.CurrentConverterVersion
            || !IsSha256Hex(metadata.Sha256)
            || metadata.Size <= 0
            || metadata.Size > MaxDecompressedBytes)
        {
            return OnnxIntegrityDecision.Unrecorded;
        }

        if (!string.Equals(metadata.ModelSourceHash, modelSourceHash, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(metadata.LexSourceHash, lexSourceHash, StringComparison.OrdinalIgnoreCase))
        {
            return OnnxIntegrityDecision.SourceChanged;
        }

        if (metadata.Size != actualSize
            || actualHash is null
            || !string.Equals(metadata.Sha256, actualHash, StringComparison.OrdinalIgnoreCase))
        {
            return OnnxIntegrityDecision.Mismatch;
        }

        return OnnxIntegrityDecision.UseExisting;
    }

    private static bool IsSha256Hex(string? value)
        => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    internal static string SerializeOnnxMetadata(OnnxMetadata metadata)
        => JsonSerializer.Serialize(metadata);

    internal static OnnxMetadata? TryParseOnnxMetadata(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<OnnxMetadata>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// GET that follows at most 5 redirects manually, validating each hop:
    /// HTTPS only, and for the registry (<paramref name="requireMozillaHost"/>)
    /// a Mozilla host — the registry pins every attachment hash, so letting
    /// it redirect elsewhere would hand the trust root to that host.
    /// Attachment bytes are hash-verified regardless, so their redirects
    /// only need to stay on HTTPS (a CDN may legitimately bounce to a
    /// signed URL), never downgrade to HTTP or a loopback/private target.
    /// Injected clients that already followed redirects simply return the
    /// final response here.
    /// </summary>
    private async Task<HttpResponseMessage> GetWithRedirectValidationAsync(
        string url, bool requireMozillaHost, CancellationToken ct)
    {
        string current = url;
        for (int hop = 0; ; hop++)
        {
            var response = await _http.GetAsync(
                current, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is not (301 or 302 or 303 or 307 or 308)
                || response.Headers.Location is not { } location)
            {
                return response;
            }

            string next = location.IsAbsoluteUri
                ? location.AbsoluteUri
                : new Uri(new Uri(current), location).AbsoluteUri;
            response.Dispose();
            if (hop >= 5 || !IsAllowedRedirectTarget(next, requireMozillaHost))
            {
                throw new InvalidDataException(
                    $"Refusing model download redirect to '{next}'.");
            }

            current = next;
        }
    }

    internal static bool IsAllowedRedirectTarget(string url, bool requireMozillaHost)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        if (requireMozillaHost)
        {
            return uri.Host.Equals("mozilla.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".mozilla.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("mozilla.net", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".mozilla.net", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("mozilla.org", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".mozilla.org", StringComparison.OrdinalIgnoreCase);
        }

        // Attachments: any public HTTPS host (hash-pinned), but never a
        // loopback / private / link-local literal (SSRF-shaped bounce).
        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (System.Net.IPAddress.TryParse(uri.Host, out var ip))
        {
            byte[] bytes = ip.GetAddressBytes();
            bool privateOrLocal = ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal
                || System.Net.IPAddress.IsLoopback(ip)
                || (bytes.Length == 4
                    && (bytes[0] == 10
                        || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                        || (bytes[0] == 192 && bytes[1] == 168)
                        || (bytes[0] == 169 && bytes[1] == 254)
                        || bytes[0] == 0));
            return !privateOrLocal;
        }

        return true;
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
            using (var response = await GetWithRedirectValidationAsync(
                url, requireMozillaHost: false, ct).ConfigureAwait(false))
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

        // _http is either the process-wide SharedHttp or a caller-injected
        // client; neither is owned by this manager, so neither is disposed.
    }

    internal static List<RecordItem> ParseRecords(string json)
    {
        var doc = JsonSerializer.Deserialize<RecordsResponse>(json);
        var data = doc?.Data ?? throw new InvalidDataException("Invalid Firefox records JSON.");
        if (data.Count > 10000
            || data.Any(r => r is null
                || r.Attachment?.Filename is null || r.Attachment.Location is null
                || r.Attachment.Hash is null
                || r.SourceLanguage is null || r.TargetLanguage is null
                || r.FileType is null || r.Version is null))
        {
            throw new InvalidDataException("Invalid Firefox records JSON.");
        }

        return data;
    }

    /// <summary>
    /// BCP-47-ish language code (e.g. <c>en</c>, <c>zh-Hans</c>,
    /// <c>pt-BR</c>). Language codes become directory names, so anything
    /// with separators, dots or other punctuation is rejected before it
    /// can reach a path — in particular the recursive delete in
    /// <see cref="RemoveLanguagePair"/>.
    /// </summary>
    internal static bool IsValidLanguageCode(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 16)
            return false;

        string[] parts = code.Split('-');
        if (parts[0].Length is < 2 or > 3 || !parts[0].All(char.IsAsciiLetter))
            return false;

        return parts.Skip(1).All(part =>
            part.Length is >= 2 and <= 8 && part.All(char.IsAsciiLetterOrDigit));
    }

    private static bool IsKnownFileType(string? fileType)
        => fileType is "model" or "vocab" or "srcvocab" or "trgvocab" or "lex";

    /// <summary>
    /// Registry attachment locations are relative CDN paths. Reject
    /// anything that could escape the fixed attachments host or path:
    /// schemes, rooted/protocol-relative paths, query/fragment, backslash
    /// and <c>..</c> segments.
    /// </summary>
    internal static bool IsValidAttachmentLocation(string? location)
    {
        if (string.IsNullOrWhiteSpace(location) || location.Length > 512)
            return false;

        if (location.StartsWith('/') || location.Contains('\\')
            || location.Contains(':') || location.Contains('?') || location.Contains('#'))
        {
            return false;
        }

        return location.Split('/').All(segment =>
            segment.Length > 0
            && segment != ".."
            && segment != "."
            && segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '~'));
    }

    internal static string SanitizeFilename(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException("Unsafe attachment filename: (empty)");

        string file = Path.GetFileName(name);
        string head = file.Split('.')[0];
        bool reserved = head.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || head.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || head.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || head.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || head.Equals("CONIN$", StringComparison.OrdinalIgnoreCase)
            || head.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase)
            || (head.Length == 4
                && (head.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                    || head.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
                && head[3] is >= '1' and <= '9');

        // "." / ".." pass GetFileName unchanged and would resolve to the
        // pair directory / its parent; trailing dots/spaces are stripped
        // by Windows into a different name than the one validated; and
        // the converted model + its sidecar are our own files — a record
        // landing on either would be deleted/replaced by the integrity
        // check that runs after installation.
        if (string.IsNullOrWhiteSpace(file) || file != name
            || file is "." or ".."
            || file.Length > 255
            || file.EndsWith('.') || file.EndsWith(' ')
            || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || reserved
            || file.Equals("model.onnx", StringComparison.OrdinalIgnoreCase)
            || file.Equals("model.onnx" + OnnxMetadataSuffix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Unsafe attachment filename: {name}");
        }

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

/// <summary>Whether an existing model.onnx may be used, and if not, why.</summary>
internal enum OnnxIntegrityDecision
{
    /// <summary>Recorded hash/size and source hashes all match.</summary>
    UseExisting,

    /// <summary>No model.onnx on disk.</summary>
    Missing,

    /// <summary>
    /// No usable integrity record (legacy install, corrupt sidecar, or a
    /// crash mid-conversion). The file is re-converted, never trusted
    /// as-is.
    /// </summary>
    Unrecorded,

    /// <summary>Converted from different source files than the registry now pins.</summary>
    SourceChanged,

    /// <summary>Size or SHA-256 differs from the recorded conversion output.</summary>
    Mismatch,
}

/// <summary>
/// Integrity record for the locally converted model.onnx, stored in the
/// <c>model.onnx.metadata.json</c> sidecar next to it. The downloaded
/// sources are pinned by Mozilla's registry hashes; this record extends
/// that chain to the conversion product by binding its SHA-256/size to
/// the registry hashes of the exact sources it was converted from, so a
/// tampered, truncated, or stale model.onnx is detected on the next
/// Ensure and re-converted from verified sources. (It is an integrity
/// check, not a signature: someone who can rewrite both files in the
/// user's profile can rewrite the record too.)
/// </summary>
internal sealed class OnnxMetadata
{
    internal const int CurrentFormatVersion = 1;

    /// <summary>Bump when the converter output changes incompatibly, to force one re-conversion.</summary>
    internal const int CurrentConverterVersion = 1;

    public int FormatVersion { get; set; }
    public int ConverterVersion { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public long Size { get; set; }

    /// <summary>Registry decompressedHash of the model source file used.</summary>
    public string? ModelSourceHash { get; set; }

    /// <summary>Registry decompressedHash of the lex/shortlist source, if any.</summary>
    public string? LexSourceHash { get; set; }
}

public sealed class AttachmentInfo
{
    [JsonPropertyName("filename")] public string Filename { get; set; } = string.Empty;
    [JsonPropertyName("location")] public string Location { get; set; } = string.Empty;
    [JsonPropertyName("hash")] public string Hash { get; set; } = string.Empty;
    [JsonPropertyName("size")] public long Size { get; set; }
}
