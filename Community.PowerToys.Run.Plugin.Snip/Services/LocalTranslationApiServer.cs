// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Minimal loopback HTTP/1.1 server for the local translation engine. Binds
/// 127.0.0.1 only, requires a bearer token, validates Host (DNS rebinding),
/// enforces an origin allowlist, request size limits and rate limits, and closes
/// the connection after one request.
/// </summary>
internal sealed class LocalTranslationApiServer : IDisposable, IAsyncDisposable
{
    internal const int MaxHeaderBytes = 16 * 1024;
    internal const int MaxBodyBytes = 1024 * 1024;
    internal const int MaxTexts = 200;
    internal const int MaxTextChars = 4000;
    internal const int MaxTotalChars = 20000;
    internal const int DefaultMaxRequestsPerMinute = 120;

    private static readonly string[] SupportedLanguages =
    [
        "en", "zh-Hans", "zh-Hant", "ja", "ko", "fr", "de", "es", "ru",
        "pt", "it", "nl", "pl", "vi", "ar", "tr", "id", "uk", "cs",
        "sv", "da", "fi", "nb", "el", "he", "hu", "ro", "bg", "th", "hi",
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _startLock = new();
    private readonly object _rateLock = new();
    private readonly Queue<long> _requestTimes = new();
    private readonly string _token;
    private readonly string[] _allowedOrigins;
    private readonly Func<IReadOnlyList<string>, string, CancellationToken, Task<IReadOnlyList<string>>> _translate;
    private readonly Func<IReadOnlyList<string>, string?, string, bool, CancellationToken, Task<IReadOnlyList<string>>>? _translateWithOptions;
    private readonly int _maxRequestsPerMinute;
    private readonly SemaphoreSlim _concurrency;
    private readonly SemaphoreSlim _connections;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeSpan _translationTimeout;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task _acceptTask = Task.CompletedTask;
    private Task _shutdownTask = Task.CompletedTask;
    private volatile bool _running;
    private long _totalRequests;
    private long _translatedSegments;
    private DateTime? _startedAtUtc;

    internal LocalTranslationApiServer(
        int port,
        string token,
        IReadOnlyList<string> allowedOrigins,
        Func<IReadOnlyList<string>, string, CancellationToken, Task<IReadOnlyList<string>>> translate,
        int maxRequestsPerMinute = DefaultMaxRequestsPerMinute,
        TimeSpan? requestTimeout = null,
        TimeSpan? translationTimeout = null)
        : this(
            port,
            token,
            allowedOrigins,
            translate,
            translateWithOptions: null,
            maxRequestsPerMinute,
            requestTimeout,
            translationTimeout)
    {
    }

    internal LocalTranslationApiServer(
        int port,
        string token,
        IReadOnlyList<string> allowedOrigins,
        Func<IReadOnlyList<string>, string, CancellationToken, Task<IReadOnlyList<string>>> translate,
        Func<IReadOnlyList<string>, string?, string, bool, CancellationToken, Task<IReadOnlyList<string>>>? translateWithOptions,
        int maxRequestsPerMinute = DefaultMaxRequestsPerMinute,
        TimeSpan? requestTimeout = null,
        TimeSpan? translationTimeout = null,
        int maxConcurrentRequests = 4,
        int maxConnections = 16)
    {
        RequestedPort = port;
        _token = token ?? string.Empty;
        _allowedOrigins = allowedOrigins?.Where(o => !string.IsNullOrWhiteSpace(o)).ToArray() ?? [];
        _translate = translate ?? throw new ArgumentNullException(nameof(translate));
        _translateWithOptions = translateWithOptions;
        _maxRequestsPerMinute = Math.Max(1, maxRequestsPerMinute);
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(30);
        _translationTimeout = translationTimeout ?? TimeSpan.FromMinutes(5);
        int conc = Math.Max(1, maxConcurrentRequests);
        int conn = Math.Max(conc, maxConnections);
        _concurrency = new SemaphoreSlim(conc, conc);
        _connections = new SemaphoreSlim(conn, conn);
    }

    /// <summary>Port requested at construction (0 lets the OS choose for tests).</summary>
    internal int RequestedPort { get; }

    /// <summary>Actual bound port, or 0 before start / after failure.</summary>
    public int Port { get; private set; }

    /// <summary>True while the accept loop is running.</summary>
    public bool IsRunning => _running;

    /// <summary>Last start failure message (null when healthy).</summary>
    public string? LastError { get; private set; }

    /// <summary>Total HTTP requests handled since the server started.</summary>
    public long TotalRequests => Interlocked.Read(ref _totalRequests);

    /// <summary>Total translated text segments served since the server started.</summary>
    public long TranslatedSegments => Interlocked.Read(ref _translatedSegments);

    /// <summary>UTC timestamp when the server started listening.</summary>
    public DateTime? StartedAtUtc => _startedAtUtc;

    /// <summary>Starts listening; failure is reported through <see cref="LastError"/>.</summary>
    public void Start()
    {
        lock (_startLock)
        {
            if (_running)
            {
                return;
            }

            try
            {
                var listener = new TcpListener(IPAddress.Loopback, RequestedPort);
                listener.Start();
                _listener = listener;
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                _cts = new CancellationTokenSource();
                var serverCts = _cts;
                _running = true;
                _startedAtUtc = DateTime.UtcNow;
                Interlocked.Exchange(ref _totalRequests, 0);
                Interlocked.Exchange(ref _translatedSegments, 0);
                LastError = null;

                _acceptTask = Task.Run(async () =>
                {
                    using (serverCts)
                    {
                        await AcceptLoopAsync(listener, serverCts.Token).ConfigureAwait(false);
                    }
                });
                Log.Info($"Snip local translate API listening on 127.0.0.1:{Port}", typeof(LocalTranslationApiServer));
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _running = false;
                Port = 0;
                Log.Warn($"Snip local translate API failed to start: {ex.Message}", typeof(LocalTranslationApiServer));
            }
        }
    }

    /// <summary>Stops accepting connections and closes the listener.</summary>
    public void Stop()
    {
        lock (_startLock)
        {
            if (!_running && _listener == null)
            {
                return;
            }

            _running = false;
            try
            {
                _cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                _listener?.Stop();
            }
            catch (SocketException)
            {
            }

            _listener = null;
            _cts = null;
            _shutdownTask = Task.WhenAll(_shutdownTask, _acceptTask);
        }
    }

    public void Dispose() => Stop();

    /// <summary>Cancels the server and waits for all accepted clients to finish cleanup.</summary>
    public Task StopAsync()
    {
        lock (_startLock)
        {
            Stop();
            return _shutdownTask;
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        var clients = new HashSet<Task>();
        try
        {
            await AcceptClientsAsync(listener, clients, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await Task.WhenAll(clients).ConfigureAwait(false);
        }
    }

    private async Task AcceptClientsAsync(TcpListener listener, HashSet<Task> clients, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                continue;
            }

            if (!_connections.Wait(0, CancellationToken.None))
            {
                client.Dispose();
                continue;
            }

            clients.RemoveWhere(static task => task.IsCompleted);
            clients.Add(HandleClientSafeAsync(client, cancellationToken));
        }
    }

    private async Task HandleClientSafeAsync(TcpClient client, CancellationToken cancellationToken)
    {
        bool acquired = false;
        try
        {
            client.NoDelay = true;
            acquired = await _concurrency.WaitAsync(0, cancellationToken).ConfigureAwait(false);
            if (!acquired)
            {
                // Parse and consume the bounded request body before rejecting it,
                // otherwise closing the Windows socket can discard the response.
                using var rejectionTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                rejectionTimeout.CancelAfter(_requestTimeout);
                await HandleClientAsync(client, rejectionTimeout.Token, rejectConcurrent: true).ConfigureAwait(false);
                return;
            }

            await HandleClientAsync(client, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Server stopping / client gone.
        }
        catch (Exception ex)
        {
            Log.Warn($"Snip local translate API request failed: {ex.Message}", typeof(LocalTranslationApiServer));
        }
        finally
        {
            _connections.Release();
            if (acquired)
            {
                _concurrency.Release();
            }

            try
            {
                client.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverToken, bool rejectConcurrent = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        timeout.CancelAfter(_requestTimeout);
        var cancellationToken = timeout.Token;

        var stream = client.GetStream();
        var (method, target, headers, bodyPrefix) = await ReadRequestAsync(stream, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _totalRequests);
        if (method == null || target == null || headers == null)
        {
            await WriteJsonAsync(stream, 400, "Bad Request", "{\"error\":\"malformed request\"}", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        string? origin = headers.TryGetValue("origin", out var originValue) ? originValue.Trim() : null;
        string? allowOrigin = ResolveAllowOrigin(origin);
        if (origin != null && _allowedOrigins.Length > 0 && allowOrigin == null)
        {
            await WriteJsonAsync(stream, 403, "Forbidden", "{\"error\":\"origin not allowed\"}", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!IsAllowedHost(headers))
        {
            await WriteJsonAsync(stream, 400, "Bad Request", "{\"error\":\"invalid host\"}", allowOrigin, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.Equals(method, "OPTIONS", StringComparison.Ordinal))
        {
            await WritePreflightAsync(stream, allowOrigin, cancellationToken).ConfigureAwait(false);
            return;
        }

        var (path, queryToken) = SplitPathAndQueryToken(target);

        if (string.Equals(method, "GET", StringComparison.Ordinal))
        {
            if (path.Equals("/health", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/__heartbeat__", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/__lbheartbeat__", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(
                    new { status = "ok", engine = "firefoxnmt", port = Port },
                    JsonOptions);
                await WriteJsonAsync(stream, 200, "OK", json, allowOrigin, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (path.Equals("/version", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(
                    new { version = "1.7.0", engine = "firefoxnmt" },
                    JsonOptions);
                await WriteJsonAsync(stream, 200, "OK", json, allowOrigin, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        string? deeplxPathToken = ExtractDeeplxPathToken(path);
        if (!IsAuthorized(headers, queryToken, deeplxPathToken))
        {
            await WriteJsonAsync(stream, 401, "Unauthorized", "{\"error\":\"missing or invalid bearer token\"}", allowOrigin, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.Equals(method, "GET", StringComparison.Ordinal))
        {
            if (path.Equals("/v1/health", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(
                    new { status = "ok", engine = "firefoxnmt", port = Port },
                    JsonOptions);
                await WriteJsonAsync(stream, 200, "OK", json, allowOrigin, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (path.Equals("/languages", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(
                    new { languages = SupportedLanguages },
                    JsonOptions);
                await WriteJsonAsync(stream, 200, "OK", json, allowOrigin, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        if (!string.Equals(method, "POST", StringComparison.Ordinal) || !IsSupportedPostPath(path, deeplxPathToken))
        {
            await WriteJsonAsync(stream, 404, "Not Found", "{\"error\":\"not found\"}", allowOrigin, cancellationToken).ConfigureAwait(false);
            return;
        }

        // The rate-limit response must not be written before the request body is
        // consumed: closing a socket with unread request bytes makes Windows send
        // RST, which can discard the 429 and surface as a network error. Checked
        // after the body is read for that reason.
        var bodyReader = new RequestBodyReader(bodyPrefix, stream);
        byte[]? body;
        bool chunked = headers.TryGetValue("transfer-encoding", out var transferEncoding)
            && transferEncoding.Contains("chunked", StringComparison.OrdinalIgnoreCase);
        if (chunked)
        {
            var (chunkedBody, chunkedError) = await ReadChunkedBodyAsync(bodyReader, cancellationToken).ConfigureAwait(false);
            if (chunkedError != 0 || chunkedBody == null)
            {
                string reason = chunkedError == 413 ? "Payload Too Large" : "Bad Request";
                string errorJson = chunkedError == 413
                    ? "{\"error\":\"request body too large\"}"
                    : "{\"error\":\"invalid chunked body\"}";
                await WriteJsonAsync(
                    stream,
                    chunkedError,
                    reason,
                    errorJson,
                    allowOrigin,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            body = chunkedBody;
        }
        else
        {
            if (!headers.TryGetValue("content-length", out var contentLengthText)
                || !int.TryParse(contentLengthText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int contentLength)
                || contentLength < 0)
            {
                await WriteJsonAsync(stream, 411, "Length Required", "{\"error\":\"content-length required\"}", allowOrigin, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (contentLength > MaxBodyBytes)
            {
                await WriteJsonAsync(stream, 413, "Payload Too Large", "{\"error\":\"request body too large\"}", allowOrigin, cancellationToken).ConfigureAwait(false);
                return;
            }

            body = await bodyReader.ReadExactAsync(contentLength, cancellationToken).ConfigureAwait(false);
            if (body == null)
            {
                return;
            }
        }

        if (rejectConcurrent || !TryAcquireRateLimit())
        {
            string error = rejectConcurrent ? "too many concurrent requests" : "rate limit exceeded";
            await WriteJsonAsync(stream, 429, "Too Many Requests", ErrorJson(error), allowOrigin, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (path.Equals("/detect", StringComparison.OrdinalIgnoreCase))
        {
            DetectRequest? detectReq;
            try
            {
                detectReq = JsonSerializer.Deserialize<DetectRequest>(body, JsonOptions);
            }
            catch (JsonException)
            {
                await WriteJsonAsync(stream, 400, "Bad Request", "{\"error\":\"invalid json\"}", allowOrigin, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (detectReq == null || string.IsNullOrWhiteSpace(detectReq.Text))
            {
                await WriteJsonAsync(stream, 400, "Bad Request", "{\"error\":\"text is required\"}", allowOrigin, cancellationToken).ConfigureAwait(false);
                return;
            }

            string detected = FirefoxNmtTranslator.DetectSourceLanguage(detectReq.Text, "en");
            string detectJson = JsonSerializer.Serialize(new { language = detected }, JsonOptions);
            await WriteJsonAsync(stream, 200, "OK", detectJson, allowOrigin, cancellationToken).ConfigureAwait(false);
            return;
        }

        var (parseError, normalizedCall) = ParseRouteTranslateCall(path, deeplxPathToken, body);
        if (parseError != null || normalizedCall == null)
        {
            int status = parseError == "too many texts" || parseError == "text too long" || parseError == "texts too large" ? 413 : 400;
            string reason = status == 400 ? "Bad Request" : "Payload Too Large";
            await WriteJsonAsync(stream, status, reason, ErrorJson(parseError ?? "invalid request"), allowOrigin, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Parsing and inference have independent budgets. Cold model loading and
        // queued batches must not inherit the request-body deadline.
        timeout.CancelAfter(Timeout.InfiniteTimeSpan);
        using var inferenceTimeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        inferenceTimeout.CancelAfter(_translationTimeout);
        Task<IReadOnlyList<string>>? translationTask = null;
        try
        {
            translationTask = Task.Run(
                () => _translateWithOptions != null
                    ? _translateWithOptions(normalizedCall.Texts, normalizedCall.FromLang, normalizedCall.TargetLang, normalizedCall.IsHtml, inferenceTimeout.Token)
                    : _translate(normalizedCall.Texts, normalizedCall.TargetLang, inferenceTimeout.Token),
                inferenceTimeout.Token);
            var translations = await translationTask.WaitAsync(inferenceTimeout.Token).ConfigureAwait(false);
            inferenceTimeout.Token.ThrowIfCancellationRequested();
            timeout.CancelAfter(_requestTimeout);

            if (translations == null || translations.Count != normalizedCall.Texts.Count)
            {
                await WriteJsonAsync(stream, 502, "Bad Gateway", "{\"error\":\"translator returned an unexpected result\"}", allowOrigin, cancellationToken).ConfigureAwait(false);
                return;
            }

            Interlocked.Add(ref _translatedSegments, translations.Count);
            string json = normalizedCall.FormatResponse(translations);
            await WriteJsonAsync(stream, 200, "OK", json, allowOrigin, cancellationToken).ConfigureAwait(false);
        }
        catch (LocalApiUnavailableException ex)
        {
            timeout.CancelAfter(_requestTimeout);
            await WriteJsonAsync(stream, 503, "Service Unavailable", ErrorJson(ex.Message), allowOrigin, cancellationToken).ConfigureAwait(false);
        }
        catch (TranslatorException ex)
        {
            timeout.CancelAfter(_requestTimeout);
            await WriteJsonAsync(stream, 503, "Service Unavailable", ErrorJson(ex.Message), allowOrigin, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!serverToken.IsCancellationRequested && inferenceTimeout.IsCancellationRequested)
        {
            timeout.CancelAfter(_requestTimeout);
            await WriteJsonAsync(stream, 504, "Gateway Timeout", "{\"error\":\"translation timed out\"}", allowOrigin, cancellationToken).ConfigureAwait(false);
            client.Client.Shutdown(SocketShutdown.Send);
        }
        catch (OperationCanceledException)
        {
            // Client disconnected or server stopping; no response needed.
        }
        catch (Exception ex)
        {
            timeout.CancelAfter(_requestTimeout);
            Log.Warn($"Snip local translate API translation failed: {ex.Message}", typeof(LocalTranslationApiServer));
            await WriteJsonAsync(stream, 500, "Internal Server Error", "{\"error\":\"translation failed\"}", allowOrigin, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // A native model call may only observe cancellation after its current
            // forward pass. Keep its slot and track it until cleanup really ends.
            if (translationTask != null)
            {
                try
                {
                    await translationTask.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The response above already reports the failure or timeout.
                }
            }
        }
    }

    private static (int Status, string? Error) ValidateTranslateRequest(TranslateRequest? request)
    {
        if (request?.Texts == null || request.Texts.Count == 0)
        {
            return (400, "texts is required");
        }

        if (request.Texts.Count > MaxTexts)
        {
            return (413, "too many texts");
        }

        long total = 0;
        foreach (string text in request.Texts)
        {
            if (text == null)
            {
                return (400, "texts must not contain null");
            }

            if (text.Length > MaxTextChars)
            {
                return (413, "text too long");
            }

            total += text.Length;
            if (total > MaxTotalChars)
            {
                return (413, "texts too large");
            }
        }

        return (0, null);
    }

    private static string ErrorJson(string? message)
        => JsonSerializer.Serialize(new { error = message ?? "unavailable" }, JsonOptions);

    private bool TryAcquireRateLimit()
    {
        long now = Environment.TickCount64;
        lock (_rateLock)
        {
            while (_requestTimes.Count > 0 && now - _requestTimes.Peek() > 60_000)
            {
                _requestTimes.Dequeue();
            }

            if (_requestTimes.Count >= _maxRequestsPerMinute)
            {
                return false;
            }

            _requestTimes.Enqueue(now);
            return true;
        }
    }

    private bool IsAuthorized(IReadOnlyDictionary<string, string> headers, string? queryToken, string? pathToken)
    {
        if (_token.Length == 0)
        {
            return false;
        }

        if (headers.TryGetValue("authorization", out var value) && FixedTimeTokenEquals("Bearer " + _token, value.Trim()))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(queryToken) && FixedTimeTokenEquals(_token, queryToken.Trim()))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(pathToken) && FixedTimeTokenEquals(_token, pathToken.Trim()))
        {
            return true;
        }

        return false;
    }

    private static bool FixedTimeTokenEquals(string expectedValue, string actualValue)
    {
        byte[] expected = Encoding.UTF8.GetBytes(expectedValue);
        byte[] actual = Encoding.UTF8.GetBytes(actualValue);
        return actual.Length == expected.Length && CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static (string Path, string? QueryToken) SplitPathAndQueryToken(string target)
    {
        int q = target.IndexOf('?', StringComparison.Ordinal);
        if (q < 0)
        {
            return (target, null);
        }

        string path = target[..q];
        string query = target[(q + 1)..];
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0 && part[..eq].Equals("token", StringComparison.OrdinalIgnoreCase))
            {
                return (path, Uri.UnescapeDataString(part[(eq + 1)..]));
            }
        }

        return (path, null);
    }

    private static string? ExtractDeeplxPathToken(string path)
    {
        // Matches /deeplx/{token}/translate
        const string prefix = "/deeplx/";
        const string suffix = "/translate";
        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            && path.Length > prefix.Length + suffix.Length)
        {
            return path[prefix.Length..^suffix.Length];
        }

        return null;
    }

    private static bool IsSupportedPostPath(string path, string? deeplxPathToken)
        => path.Equals("/v1/translate", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/translate", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/translate/batch", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/detect", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/imme", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/kiss", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/deeplx", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/deeplx/translate", StringComparison.OrdinalIgnoreCase)
            || deeplxPathToken != null
            || path.Equals("/hcfy", StringComparison.OrdinalIgnoreCase);

    private static (string? Error, RouteTranslateCall? Call) ParseRouteTranslateCall(string path, string? deeplxPathToken, byte[] body)
    {
        try
        {
            if (path.Equals("/v1/translate", StringComparison.OrdinalIgnoreCase))
            {
                var req = JsonSerializer.Deserialize<TranslateRequest>(body, JsonOptions);
                var (_, err) = ValidateTranslateRequest(req);
                if (err != null)
                {
                    return (err, null);
                }

                return (null, new RouteTranslateCall(
                    req!.Texts!,
                    null,
                    req.Target ?? string.Empty,
                    false,
                    res => JsonSerializer.Serialize(new { translations = res, count = res.Count }, JsonOptions)));
            }

            if (path.Equals("/translate", StringComparison.OrdinalIgnoreCase))
            {
                var req = JsonSerializer.Deserialize<MTranSingleRequest>(body, JsonOptions);
                if (req == null || req.Text == null || string.IsNullOrWhiteSpace(req.To))
                {
                    return ("text and to are required", null);
                }

                var list = new List<string> { req.Text };
                var (_, err) = ValidateTextsList(list);
                if (err != null)
                {
                    return (err, null);
                }

                return (null, new RouteTranslateCall(
                    list,
                    req.From,
                    req.To,
                    req.Html,
                    res => JsonSerializer.Serialize(new { result = res[0] }, JsonOptions)));
            }

            if (path.Equals("/translate/batch", StringComparison.OrdinalIgnoreCase))
            {
                var req = JsonSerializer.Deserialize<MTranBatchRequest>(body, JsonOptions);
                if (req == null || req.Texts == null || req.Texts.Count == 0 || string.IsNullOrWhiteSpace(req.To))
                {
                    return ("texts and to are required", null);
                }

                var (_, err) = ValidateTextsList(req.Texts);
                if (err != null)
                {
                    return (err, null);
                }

                return (null, new RouteTranslateCall(
                    req.Texts,
                    req.From,
                    req.To,
                    req.Html,
                    res => JsonSerializer.Serialize(new { results = res }, JsonOptions)));
            }

            if (path.Equals("/imme", StringComparison.OrdinalIgnoreCase))
            {
                var req = JsonSerializer.Deserialize<ImmeRequest>(body, JsonOptions);
                if (req == null || req.TextList == null || req.TextList.Count == 0 || string.IsNullOrWhiteSpace(req.TargetLang))
                {
                    return ("text_list and target_lang are required", null);
                }

                var (_, err) = ValidateTextsList(req.TextList);
                if (err != null)
                {
                    return (err, null);
                }

                string detectedLang = req.SourceLang ?? "auto";
                return (null, new RouteTranslateCall(
                    req.TextList,
                    req.SourceLang,
                    req.TargetLang,
                    false,
                    res => JsonSerializer.Serialize(
                        new
                        {
                            translations = res.Select(t => new { detected_source_lang = detectedLang, text = t }).ToArray(),
                        },
                        JsonOptions)));
            }

            if (path.Equals("/kiss", StringComparison.OrdinalIgnoreCase))
            {
                var req = JsonSerializer.Deserialize<KissRequest>(body, JsonOptions);
                if (req == null || string.IsNullOrWhiteSpace(req.To))
                {
                    return ("to is required", null);
                }

                string srcLang = req.From ?? "auto";
                if (req.Texts != null && req.Texts.Count > 0)
                {
                    var (_, err) = ValidateTextsList(req.Texts);
                    if (err != null)
                    {
                        return (err, null);
                    }

                    return (null, new RouteTranslateCall(
                        req.Texts,
                        req.From,
                        req.To,
                        false,
                        res => JsonSerializer.Serialize(
                            new { translations = res.Select(t => new { text = t, src = srcLang }).ToArray() },
                            JsonOptions)));
                }

                if (req.Text != null)
                {
                    var list = new List<string> { req.Text };
                    var (_, err) = ValidateTextsList(list);
                    if (err != null)
                    {
                        return (err, null);
                    }

                    return (null, new RouteTranslateCall(
                        list,
                        req.From,
                        req.To,
                        false,
                        res => JsonSerializer.Serialize(new { text = res[0], src = srcLang }, JsonOptions)));
                }

                return ("text or texts is required", null);
            }

            if (path.Equals("/deeplx", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/deeplx/translate", StringComparison.OrdinalIgnoreCase)
                || deeplxPathToken != null)
            {
                var req = JsonSerializer.Deserialize<DeeplxRequest>(body, JsonOptions);
                if (req == null || req.Text == null || string.IsNullOrWhiteSpace(req.TargetLang))
                {
                    return ("text and target_lang are required", null);
                }

                var list = new List<string> { req.Text };
                var (_, err) = ValidateTextsList(list);
                if (err != null)
                {
                    return (err, null);
                }

                string srcOut = (string.IsNullOrWhiteSpace(req.SourceLang) ? "AUTO" : req.SourceLang).ToUpperInvariant();
                string dstOut = req.TargetLang.ToUpperInvariant();
                return (null, new RouteTranslateCall(
                    list,
                    req.SourceLang,
                    req.TargetLang,
                    false,
                    res => JsonSerializer.Serialize(
                        new
                        {
                            alternatives = Array.Empty<string>(),
                            code = 200,
                            data = res[0],
                            id = RandomNumberGenerator.GetInt32(100000, int.MaxValue),
                            method = "Free",
                            source_lang = srcOut,
                            target_lang = dstOut,
                        },
                        JsonOptions)));
            }

            if (path.Equals("/hcfy", StringComparison.OrdinalIgnoreCase))
            {
                var req = JsonSerializer.Deserialize<HcfyRequest>(body, JsonOptions);
                if (req == null || req.Text == null || req.Destination == null || req.Destination.Count == 0)
                {
                    return ("text and destination are required", null);
                }

                string target = req.Destination[0];
                string[] paragraphs = req.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
                var list = new List<string>(paragraphs);
                var (_, err) = ValidateTextsList(list);
                if (err != null)
                {
                    return (err, null);
                }

                return (null, new RouteTranslateCall(
                    list,
                    req.Source,
                    target,
                    false,
                    res => JsonSerializer.Serialize(
                        new
                        {
                            text = req.Text,
                            from = req.Source ?? "auto",
                            to = target,
                            result = res,
                        },
                        JsonOptions)));
            }

            return ("not found", null);
        }
        catch (JsonException)
        {
            return ("invalid json", null);
        }
    }

    private static (int Status, string? Error) ValidateTextsList(IReadOnlyList<string> texts)
    {
        if (texts.Count > MaxTexts)
        {
            return (413, "too many texts");
        }

        long total = 0;
        foreach (string text in texts)
        {
            if (text == null)
            {
                return (400, "texts must not contain null");
            }

            if (text.Length > MaxTextChars)
            {
                return (413, "text too long");
            }

            total += text.Length;
            if (total > MaxTotalChars)
            {
                return (413, "texts too large");
            }
        }

        return (0, null);
    }

    private bool IsAllowedHost(IReadOnlyDictionary<string, string> headers)
    {
        if (!headers.TryGetValue("host", out var host) || string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        string value = host.Trim();
        int colon = value.LastIndexOf(':');
        string name = colon > 0 ? value[..colon] : value;
        if (colon > 0
            && (!int.TryParse(value[(colon + 1)..], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int port)
                || port != Port))
        {
            return false;
        }

        return name.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || name.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    private string? ResolveAllowOrigin(string? origin)
    {
        if (_allowedOrigins.Length == 0)
        {
            return "*";
        }

        if (string.IsNullOrEmpty(origin))
        {
            return null;
        }

        foreach (string allowed in _allowedOrigins)
        {
            if (string.Equals(allowed, origin, StringComparison.OrdinalIgnoreCase))
            {
                return origin;
            }
        }

        return null;
    }

    private async Task WritePreflightAsync(NetworkStream stream, string? allowOrigin, CancellationToken cancellationToken)
    {
        if (allowOrigin == null)
        {
            await WriteJsonAsync(stream, 403, "Forbidden", "{\"error\":\"origin not allowed\"}", null, cancellationToken).ConfigureAwait(false);
            return;
        }

        var head = new StringBuilder()
            .Append("HTTP/1.1 204 No Content\r\n")
            .Append("Access-Control-Allow-Origin: ").Append(allowOrigin).Append("\r\n")
            .Append("Access-Control-Allow-Methods: POST, GET, OPTIONS\r\n")
            .Append("Access-Control-Allow-Headers: authorization, content-type\r\n")
            .Append("Access-Control-Max-Age: 600\r\n")
            .Append("Vary: Origin\r\n")
            .Append("Content-Length: 0\r\n")
            .Append("Connection: close\r\n\r\n")
            .ToString();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(
        NetworkStream stream,
        int status,
        string reason,
        string json,
        string? allowOrigin,
        CancellationToken cancellationToken)
    {
        byte[] body = Encoding.UTF8.GetBytes(json);
        var head = new StringBuilder()
            .Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n")
            .Append("Content-Type: application/json; charset=utf-8\r\n")
            .Append("Content-Length: ").Append(body.Length).Append("\r\n")
            .Append("Cache-Control: no-store\r\n")
            .Append("Connection: close\r\n");

        if (allowOrigin != null)
        {
            head.Append("Access-Control-Allow-Origin: ").Append(allowOrigin).Append("\r\n");
            head.Append("Vary: Origin\r\n");
        }

        head.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), cancellationToken).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<(byte[]? Body, int ErrorStatus)> ReadChunkedBodyAsync(
        RequestBodyReader reader,
        CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        while (true)
        {
            string? line = await reader.ReadLineAsync(8192, cancellationToken).ConfigureAwait(false);
            if (line == null)
            {
                return (null, 400);
            }

            int semicolon = line.IndexOf(';');
            string hex = semicolon >= 0 ? line[..semicolon] : line;
            if (!int.TryParse(hex.Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int size)
                || size < 0)
            {
                return (null, 400);
            }

            if (size == 0)
            {
                // Consume optional trailers up to the terminating empty line.
                while (true)
                {
                    string? trailer = await reader.ReadLineAsync(8192, cancellationToken).ConfigureAwait(false);
                    if (trailer == null)
                    {
                        return (null, 400);
                    }

                    if (trailer.Length == 0)
                    {
                        break;
                    }
                }

                break;
            }

            if (output.Length + size > MaxBodyBytes)
            {
                return (null, 413);
            }

            byte[]? chunk = await reader.ReadExactAsync(size, cancellationToken).ConfigureAwait(false);
            byte[]? crlf = await reader.ReadExactAsync(2, cancellationToken).ConfigureAwait(false);
            if (chunk == null || crlf == null || crlf[0] != '\r' || crlf[1] != '\n')
            {
                return (null, 400);
            }

            output.Write(chunk);
        }

        return (output.ToArray(), 0);
    }

    private static async Task<(string? Method, string? Target, Dictionary<string, string>? Headers, byte[] BodyPrefix)> ReadRequestAsync(
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaxHeaderBytes);
        try
        {
            int used = 0;
            int headerEnd = -1;
            while (used < MaxHeaderBytes)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(used, MaxHeaderBytes - used), cancellationToken).ConfigureAwait(false);
                if (n <= 0)
                {
                    return (null, null, null, []);
                }

                used += n;
                headerEnd = FindHeaderEnd(buffer, used);
                if (headerEnd >= 0)
                {
                    break;
                }
            }

            if (headerEnd < 0)
            {
                return (null, null, null, []);
            }

            string text = Encoding.Latin1.GetString(buffer, 0, headerEnd);
            string[] lines = text.Split("\r\n", StringSplitOptions.None);
            if (lines.Length == 0)
            {
                return (null, null, null, []);
            }

            string[] requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (requestLine.Length < 2)
            {
                return (null, null, null, []);
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0)
                {
                    break;
                }

                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    return (null, null, null, []);
                }

                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }

            int prefixLength = Math.Max(0, used - (headerEnd + 4));
            byte[] bodyPrefix = prefixLength > 0
                ? buffer.AsSpan(headerEnd + 4, prefixLength).ToArray()
                : [];
            return (requestLine[0], requestLine[1], headers, bodyPrefix);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> buffer, int used)
    {
        for (int i = 0; i <= used - 4; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private sealed class RequestBodyReader
    {
        private const int ReadBufferSize = 4096;
        private readonly byte[] _prefix;
        private readonly NetworkStream _stream;
        private int _position;
        private byte[]? _readBuffer;
        private int _readOffset;
        private int _readCount;

        public RequestBodyReader(byte[] prefix, NetworkStream stream)
        {
            _prefix = prefix ?? [];
            _stream = stream;
        }

        public async Task<byte[]?> ReadExactAsync(int count, CancellationToken cancellationToken)
        {
            if (count == 0)
            {
                return [];
            }

            var buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
                int n = await ReadAsync(buffer.AsMemory(read, count - read), cancellationToken).ConfigureAwait(false);
                if (n <= 0)
                {
                    return null;
                }

                read += n;
            }

            return buffer;
        }

        public async Task<string?> ReadLineAsync(int maxLength, CancellationToken cancellationToken)
        {
            var builder = new StringBuilder();
            while (true)
            {
                int value = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
                if (value < 0)
                {
                    return null;
                }

                if (value == '\r')
                {
                    int next = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
                    return next == '\n' ? builder.ToString() : null;
                }

                if (value == '\n')
                {
                    return builder.ToString();
                }

                if (builder.Length >= maxLength)
                {
                    return null;
                }

                builder.Append((char)value);
            }
        }

        private async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken)
        {
            if (_position < _prefix.Length)
            {
                int n = Math.Min(destination.Length, _prefix.Length - _position);
                _prefix.AsSpan(_position, n).CopyTo(destination.Span);
                _position += n;
                return n;
            }

            if (_readOffset < _readCount)
            {
                int n = Math.Min(destination.Length, _readCount - _readOffset);
                _readBuffer.AsSpan(_readOffset, n).CopyTo(destination.Span);
                _readOffset += n;
                return n;
            }

            return await _stream.ReadAsync(destination, cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask<int> ReadByteAsync(CancellationToken cancellationToken)
        {
            if (_position < _prefix.Length)
            {
                return _prefix[_position++];
            }

            if (_readOffset >= _readCount)
            {
                _readBuffer ??= new byte[ReadBufferSize];
                _readOffset = 0;
                _readCount = await _stream.ReadAsync(_readBuffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (_readCount <= 0)
                {
                    _readCount = 0;
                    return -1;
                }
            }

            return _readBuffer![_readOffset++];
        }
    }

    private sealed class TranslateRequest
    {
        public List<string>? Texts { get; set; }

        public string? Target { get; set; }
    }

    private sealed class DetectRequest
    {
        public string? Text { get; set; }
    }

    private sealed class MTranSingleRequest
    {
        public string? From { get; set; }

        public string? To { get; set; }

        public string? Text { get; set; }

        public bool Html { get; set; }
    }

    private sealed class MTranBatchRequest
    {
        public string? From { get; set; }

        public string? To { get; set; }

        public List<string>? Texts { get; set; }

        public bool Html { get; set; }
    }

    private sealed class ImmeRequest
    {
        [System.Text.Json.Serialization.JsonPropertyName("source_lang")]
        public string? SourceLang { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("target_lang")]
        public string? TargetLang { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("text_list")]
        public List<string>? TextList { get; set; }
    }

    private sealed class KissRequest
    {
        public string? From { get; set; }

        public string? To { get; set; }

        public string? Text { get; set; }

        public List<string>? Texts { get; set; }
    }

    private sealed class DeeplxRequest
    {
        public string? Text { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("source_lang")]
        public string? SourceLang { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("target_lang")]
        public string? TargetLang { get; set; }
    }

    private sealed class HcfyRequest
    {
        public string? Text { get; set; }

        public List<string>? Destination { get; set; }

        public string? Source { get; set; }
    }

    private sealed record RouteTranslateCall(
        IReadOnlyList<string> Texts,
        string? FromLang,
        string TargetLang,
        bool IsHtml,
        Func<IReadOnlyList<string>, string> FormatResponse);
}
