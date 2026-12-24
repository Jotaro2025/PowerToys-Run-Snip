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
using System.Reflection;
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
/// 127.0.0.1 only, requires a bearer token in the Authorization header
/// (never in the URL, where it would leak into logs/history), validates Host
/// (DNS rebinding), enforces an origin allowlist, request size limits and
/// rate limits, and supports HTTP/1.1 Keep-Alive connection reuse with
/// bounded idle timeouts. An empty origin allowlist does not mean CORS "*":
/// only loopback origins are echoed; other browser origins get no CORS
/// headers (preflight is refused) and must be allowlisted explicitly.
/// </summary>
internal sealed partial class LocalTranslationApiServer : IDisposable, IAsyncDisposable
{
    internal const int MaxHeaderBytes = 16 * 1024;
    internal const int MaxBodyBytes = 1024 * 1024;
    internal const int MaxTexts = 200;
    internal const int MaxTextChars = 4000;
    internal const int MaxTotalChars = 20000;
    internal const int DefaultMaxRequestsPerMinute = 120;
    private const int MaxKeepAliveRequests = 100;
    private static readonly TimeSpan KeepAliveIdleTimeout = TimeSpan.FromSeconds(15);

    private static readonly string[] SupportedLanguages =
    [
        "en", "zh-Hans", "zh-Hant", "ja", "ko", "fr", "de", "es", "ru",
        "pt", "it", "nl", "pl", "vi", "ar", "tr", "id", "uk", "cs",
        "sv", "da", "fi", "nb", "el", "he", "hu", "ro", "bg", "th", "hi",
    ];

    private static readonly string PluginVersionString = ResolvePluginVersion();

    private static string ResolvePluginVersion()
    {
        var asm = typeof(LocalTranslationApiServer).Assembly;
        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+', StringComparison.Ordinal);
            return plus > 0 ? info[..plus] : info;
        }

        return asm.GetName().Version?.ToString(3) ?? "unknown";
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _startLock = new();
    private readonly object _rateLock = new();
    private readonly Queue<long> _requestTimes = new();
    private readonly Queue<long> _unauthenticatedRequestTimes = new();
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
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            byte[] carryover = [];

            for (int requestIndex = 0; requestIndex < MaxKeepAliveRequests && !cancellationToken.IsCancellationRequested; requestIndex++)
            {
                using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                TimeSpan readTimeout = requestIndex == 0
                    ? _requestTimeout
                    : (_requestTimeout < KeepAliveIdleTimeout ? _requestTimeout : KeepAliveIdleTimeout);
                headerTimeout.CancelAfter(readTimeout);

                var (method, target, version, headers, bodyPrefix, cleanEof) =
                    await ReadRequestAsync(stream, carryover, headerTimeout.Token).ConfigureAwait(false);
                if (cleanEof)
                {
                    break;
                }

                Interlocked.Increment(ref _totalRequests);
                if (method == null || target == null || headers == null)
                {
                    // Malformed requests are part of the unauthenticated
                    // surface and share its rate-limit bucket.
                    bool withinLimit = TryAcquireUnauthenticatedRateLimit();
                    await WriteJsonAsync(
                        stream,
                        withinLimit ? 400 : 429,
                        withinLimit ? "Bad Request" : "Too Many Requests",
                        withinLimit ? "{\"error\":\"malformed request\"}" : "{\"error\":\"rate limit exceeded\"}",
                        null,
                        headerTimeout.Token,
                        keepAlive: false,
                        retryAfterSeconds: withinLimit ? null : 60).ConfigureAwait(false);
                    break;
                }

                bool clientWantsKeepAlive = string.Equals(version, "HTTP/1.1", StringComparison.OrdinalIgnoreCase)
                    && !(headers.TryGetValue("connection", out var connHdr) && connHdr.Contains("close", StringComparison.OrdinalIgnoreCase))
                    && requestIndex + 1 < MaxKeepAliveRequests;

                bool acquired = _concurrency.Wait(0, CancellationToken.None);
                if (!acquired)
                {
                    // Parse and consume the bounded request body before rejecting it,
                    // otherwise closing the Windows socket can discard the response.
                    using var rejectionTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    rejectionTimeout.CancelAfter(_requestTimeout);
                    await HandleRequestAsync(
                        client,
                        stream,
                        method,
                        target,
                        headers,
                        bodyPrefix,
                        rejectConcurrent: true,
                        keepAlive: false,
                        rejectionTimeout.Token).ConfigureAwait(false);
                    break;
                }

                try
                {
                    var (keepOpen, nextCarryover) = await HandleRequestAsync(
                        client,
                        stream,
                        method,
                        target,
                        headers,
                        bodyPrefix,
                        rejectConcurrent: false,
                        keepAlive: clientWantsKeepAlive,
                        cancellationToken).ConfigureAwait(false);
                    if (!keepOpen)
                    {
                        break;
                    }

                    carryover = nextCarryover;
                }
                finally
                {
                    _concurrency.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Server stopping / client gone / keep-alive idle timeout.
        }
        catch (Exception ex)
        {
            Log.Warn($"Snip local translate API request failed: {ex.Message}", typeof(LocalTranslationApiServer));
        }
        finally
        {
            _connections.Release();

            try
            {
                client.Client.Shutdown(SocketShutdown.Send);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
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

    private async Task<(bool KeepOpen, byte[] Carryover)> HandleRequestAsync(
        TcpClient client,
        NetworkStream stream,
        string method,
        string target,
        Dictionary<string, string> headers,
        byte[] bodyPrefix,
        bool rejectConcurrent,
        bool keepAlive,
        CancellationToken serverToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        timeout.CancelAfter(_requestTimeout);
        var cancellationToken = timeout.Token;

        string? origin = headers.TryGetValue("origin", out var originValue) ? originValue.Trim() : null;
        string? allowOrigin = ResolveAllowOrigin(origin);

        // GET/OPTIONS handlers below do not consume a request body. If
        // one is declared, keeping the connection open would parse the
        // body bytes (or the pipelined request after them) as the next
        // request line — a keep-alive desync. Close after responding.
        if ((string.Equals(method, "GET", StringComparison.Ordinal)
                || string.Equals(method, "OPTIONS", StringComparison.Ordinal))
            && HasDeclaredBody(headers))
        {
            keepAlive = false;
        }

        // The unauthenticated surface (liveness probes, CORS preflight,
        // failed-auth attempts, bad Host/Origin) has its own rate-limit
        // bucket, separate from the authorized translation budget: a local
        // process flooding /health or guessing tokens must not be able to
        // spin this server unbounded, nor starve legitimate translations
        // by exhausting their bucket. Authorized requests skip it (their
        // POSTs are limited below; concurrency bounds the rest).
        if (!IsAuthorized(headers) && !TryAcquireUnauthenticatedRateLimit())
        {
            await DrainSmallBodyBeforeCloseAsync(headers, bodyPrefix, stream, cancellationToken).ConfigureAwait(false);
            await WriteJsonAsync(stream, 429, "Too Many Requests", "{\"error\":\"rate limit exceeded\"}", allowOrigin, cancellationToken, keepAlive: false, retryAfterSeconds: 60).ConfigureAwait(false);
            return (false, []);
        }

        if (origin != null && _allowedOrigins.Length > 0 && allowOrigin == null)
        {
            // Explicit allowlist configured: foreign origins are refused
            // outright, not merely denied CORS headers.
            await DrainSmallBodyBeforeCloseAsync(headers, bodyPrefix, stream, cancellationToken).ConfigureAwait(false);
            await WriteJsonAsync(stream, 403, "Forbidden", "{\"error\":\"origin not allowed\"}", null, cancellationToken, keepAlive: false).ConfigureAwait(false);
            return (false, []);
        }

        if (!IsAllowedHost(headers))
        {
            await DrainSmallBodyBeforeCloseAsync(headers, bodyPrefix, stream, cancellationToken).ConfigureAwait(false);
            await WriteJsonAsync(stream, 400, "Bad Request", "{\"error\":\"invalid host\"}", allowOrigin, cancellationToken, keepAlive: false).ConfigureAwait(false);
            return (false, []);
        }

        if (string.Equals(method, "OPTIONS", StringComparison.Ordinal))
        {
            bool preflightOk = allowOrigin != null;
            await WritePreflightAsync(stream, allowOrigin, cancellationToken, keepAlive && preflightOk).ConfigureAwait(false);
            return (keepAlive && preflightOk, bodyPrefix);
        }

        string path = SplitPath(target);

        if (string.Equals(method, "GET", StringComparison.Ordinal)
            && (path.Equals("/health", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/__heartbeat__", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/__lbheartbeat__", StringComparison.OrdinalIgnoreCase)))
        {
            // Unauthenticated liveness only, kept for client health probes:
            // no engine/port/version fingerprint. Detailed health is
            // /v1/health and /version below, behind the token.
            await WriteJsonAsync(stream, 200, "OK", "{\"status\":\"ok\"}", allowOrigin, cancellationToken, keepAlive).ConfigureAwait(false);
            return (keepAlive, bodyPrefix);
        }

        bool deeplxTokenPath = IsDeeplxTokenPath(path);
        if (!IsAuthorized(headers))
        {
            await DrainSmallBodyBeforeCloseAsync(headers, bodyPrefix, stream, cancellationToken).ConfigureAwait(false);
            await WriteJsonAsync(stream, 401, "Unauthorized", "{\"error\":\"missing or invalid bearer token\"}", allowOrigin, cancellationToken, keepAlive: false).ConfigureAwait(false);
            return (false, []);
        }

        if (string.Equals(method, "GET", StringComparison.Ordinal))
        {
            if (path.Equals("/v1/health", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(
                    new { status = "ok", engine = "firefoxnmt", port = Port },
                    JsonOptions);
                await WriteJsonAsync(stream, 200, "OK", json, allowOrigin, cancellationToken, keepAlive).ConfigureAwait(false);
                return (keepAlive, bodyPrefix);
            }

            if (path.Equals("/version", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(
                    new { version = PluginVersionString, engine = "firefoxnmt" },
                    JsonOptions);
                await WriteJsonAsync(stream, 200, "OK", json, allowOrigin, cancellationToken, keepAlive).ConfigureAwait(false);
                return (keepAlive, bodyPrefix);
            }

            if (path.Equals("/languages", StringComparison.OrdinalIgnoreCase))
            {
                string json = JsonSerializer.Serialize(
                    new { languages = SupportedLanguages },
                    JsonOptions);
                await WriteJsonAsync(stream, 200, "OK", json, allowOrigin, cancellationToken, keepAlive).ConfigureAwait(false);
                return (keepAlive, bodyPrefix);
            }
        }

        if (!string.Equals(method, "POST", StringComparison.Ordinal) || !IsSupportedPostPath(path, deeplxTokenPath))
        {
            await DrainSmallBodyBeforeCloseAsync(headers, bodyPrefix, stream, cancellationToken).ConfigureAwait(false);
            await WriteJsonAsync(stream, 404, "Not Found", "{\"error\":\"not found\"}", allowOrigin, cancellationToken, keepAlive: false).ConfigureAwait(false);
            return (false, []);
        }

        // The rate-limit response must not be written before the request body is
        // consumed: closing a socket with unread request bytes makes Windows send
        // RST, which can discard the 429 and surface as a network error. Checked
        // after the body is read for that reason.
        // Clients that ask before sending a large body (curl, HttpClient
        // with ExpectContinue) wait for this interim response; without it
        // they stall until the request timeout.
        if (headers.TryGetValue("expect", out var expect)
            && expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            await stream.WriteAsync(
                Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"),
                cancellationToken).ConfigureAwait(false);
        }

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
                    cancellationToken,
                    keepAlive: false).ConfigureAwait(false);
                return (false, []);
            }

            body = chunkedBody;
        }
        else
        {
            if (!headers.TryGetValue("content-length", out var contentLengthText)
                || !int.TryParse(contentLengthText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int contentLength)
                || contentLength < 0)
            {
                await WriteJsonAsync(stream, 411, "Length Required", "{\"error\":\"content-length required\"}", allowOrigin, cancellationToken, keepAlive: false).ConfigureAwait(false);
                return (false, []);
            }

            if (contentLength > MaxBodyBytes)
            {
                await WriteJsonAsync(stream, 413, "Payload Too Large", "{\"error\":\"request body too large\"}", allowOrigin, cancellationToken, keepAlive: false).ConfigureAwait(false);
                return (false, []);
            }

            body = await bodyReader.ReadExactAsync(contentLength, cancellationToken).ConfigureAwait(false);
            if (body == null)
            {
                return (false, []);
            }
        }

        if (rejectConcurrent || !TryAcquireRateLimit())
        {
            string error = rejectConcurrent ? "too many concurrent requests" : "rate limit exceeded";
            await WriteJsonAsync(stream, 429, "Too Many Requests", ErrorJson(error), allowOrigin, cancellationToken, keepAlive: false, retryAfterSeconds: 60).ConfigureAwait(false);
            return (false, []);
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
                await WriteJsonAsync(stream, 400, "Bad Request", "{\"error\":\"invalid json\"}", allowOrigin, cancellationToken, keepAlive: false).ConfigureAwait(false);
                return (false, []);
            }

            if (detectReq == null || string.IsNullOrWhiteSpace(detectReq.Text))
            {
                await WriteJsonAsync(stream, 400, "Bad Request", "{\"error\":\"text is required\"}", allowOrigin, cancellationToken, keepAlive: false).ConfigureAwait(false);
                return (false, []);
            }

            if (detectReq.Text.Length > MaxTotalChars)
            {
                await WriteJsonAsync(stream, 413, "Payload Too Large", "{\"error\":\"text too long\"}", allowOrigin, cancellationToken, keepAlive: false).ConfigureAwait(false);
                return (false, []);
            }

            string detected = FirefoxNmtTranslator.DetectSourceLanguage(detectReq.Text, "en");
            string detectJson = JsonSerializer.Serialize(new { language = detected }, JsonOptions);
            await WriteJsonAsync(stream, 200, "OK", detectJson, allowOrigin, cancellationToken, keepAlive).ConfigureAwait(false);
            return (keepAlive, bodyReader.GetRemainingBytes());
        }

        var (parseError, normalizedCall) = ParseRouteTranslateCall(path, deeplxTokenPath, body);
        if (parseError != null || normalizedCall == null)
        {
            int status = parseError == "too many texts" || parseError == "text too long" || parseError == "texts too large" ? 413 : 400;
            string reason = status == 400 ? "Bad Request" : "Payload Too Large";
            await WriteJsonAsync(stream, status, reason, ErrorJson(parseError ?? "invalid request"), allowOrigin, cancellationToken, keepAlive: false).ConfigureAwait(false);
            return (false, []);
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
                await WriteJsonAsync(stream, 502, "Bad Gateway", "{\"error\":\"translator returned an unexpected result\"}", allowOrigin, cancellationToken, keepAlive: false).ConfigureAwait(false);
                return (false, []);
            }

            Interlocked.Add(ref _translatedSegments, translations.Count);
            string json = normalizedCall.FormatResponse(translations);
            await WriteJsonAsync(stream, 200, "OK", json, allowOrigin, cancellationToken, keepAlive).ConfigureAwait(false);
            return (keepAlive, bodyReader.GetRemainingBytes());
        }
        catch (LocalApiUnavailableException ex)
        {
            timeout.CancelAfter(_requestTimeout);
            await WriteJsonAsync(stream, 503, "Service Unavailable", ErrorJson(ex.Message), allowOrigin, cancellationToken, keepAlive: false).ConfigureAwait(false);
        }
        catch (TranslatorException ex)
        {
            timeout.CancelAfter(_requestTimeout);
            await WriteJsonAsync(stream, 503, "Service Unavailable", ErrorJson(ex.Message), allowOrigin, cancellationToken, keepAlive: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!serverToken.IsCancellationRequested && inferenceTimeout.IsCancellationRequested)
        {
            timeout.CancelAfter(_requestTimeout);
            await WriteJsonAsync(stream, 504, "Gateway Timeout", "{\"error\":\"translation timed out\"}", allowOrigin, cancellationToken, keepAlive: false).ConfigureAwait(false);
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
            await WriteJsonAsync(stream, 500, "Internal Server Error", "{\"error\":\"translation failed\"}", allowOrigin, cancellationToken, keepAlive: false).ConfigureAwait(false);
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

        return (false, []);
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

    private bool TryAcquireRateLimit() => TryAcquireRateLimit(_requestTimes);

    /// <summary>
    /// Same per-minute budget as authorized translations, in a separate
    /// bucket for requests without a valid token (see HandleRequestAsync).
    /// </summary>
    private bool TryAcquireUnauthenticatedRateLimit() => TryAcquireRateLimit(_unauthenticatedRequestTimes);

    private bool TryAcquireRateLimit(Queue<long> requestTimes)
    {
        long now = Environment.TickCount64;
        lock (_rateLock)
        {
            while (requestTimes.Count > 0 && now - requestTimes.Peek() > 60_000)
            {
                requestTimes.Dequeue();
            }

            if (requestTimes.Count >= _maxRequestsPerMinute)
            {
                return false;
            }

            requestTimes.Enqueue(now);
            return true;
        }
    }

    private static bool HasDeclaredBody(IReadOnlyDictionary<string, string> headers)
        => headers.ContainsKey("transfer-encoding")
            || (headers.TryGetValue("content-length", out var length)
                && int.TryParse(length, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed)
                && parsed > 0);

    private static async Task DrainSmallBodyBeforeCloseAsync(
        IReadOnlyDictionary<string, string> headers,
        byte[] bodyPrefix,
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        if (!headers.TryGetValue("content-length", out var lenText)
            || !int.TryParse(lenText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int contentLength)
            || contentLength <= 0
            || contentLength > 65536)
        {
            return;
        }

        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        drainCts.CancelAfter(500);
        try
        {
            await new RequestBodyReader(bodyPrefix, stream).ReadExactAsync(contentLength, drainCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
        }
    }

    /// <summary>
    /// Header-only authentication. Tokens in the query string
    /// (<c>?token=</c>) or URL path (<c>/deeplx/{token}/translate</c>) are
    /// deliberately not accepted: URLs leak into logs, history and referers.
    /// The deeplx path shape still routes (see <see cref="IsDeeplxTokenPath"/>)
    /// so migrated clients only need to add the header, but the path segment
    /// is ignored.
    /// </summary>
    private bool IsAuthorized(IReadOnlyDictionary<string, string> headers)
    {
        if (_token.Length == 0)
        {
            return false;
        }

        if (!headers.TryGetValue("authorization", out var value))
        {
            return false;
        }

        // The auth scheme is case-insensitive (RFC 9110); the token is not.
        string trimmed = value.Trim();
        const string scheme = "Bearer ";
        return trimmed.Length > scheme.Length
            && trimmed.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)
            && FixedTimeTokenEquals(_token, trimmed[scheme.Length..]);
    }

    private static bool FixedTimeTokenEquals(string expectedValue, string actualValue)
    {
        byte[] expected = Encoding.UTF8.GetBytes(expectedValue);
        byte[] actual = Encoding.UTF8.GetBytes(actualValue);
        return actual.Length == expected.Length && CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static string SplitPath(string target)
    {
        int q = target.IndexOf('?', StringComparison.Ordinal);
        return q < 0 ? target : target[..q];
    }

    private static bool IsDeeplxTokenPath(string path)
    {
        // Matches the legacy /deeplx/{anything}/translate shape. The middle
        // segment used to carry the token; it is no longer read (header-only
        // auth), the shape is kept so existing client URLs still route once
        // they send Authorization.
        const string prefix = "/deeplx/";
        const string suffix = "/translate";
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            && path.Length > prefix.Length + suffix.Length;
    }

    private static bool IsSupportedPostPath(string path, bool deeplxTokenPath)
        => path.Equals("/v1/translate", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/translate", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/translate/batch", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/detect", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/imme", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/kiss", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/deeplx", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/deeplx/translate", StringComparison.OrdinalIgnoreCase)
            || deeplxTokenPath
            || path.Equals("/hcfy", StringComparison.OrdinalIgnoreCase);

    // Language fields are echoed in some route responses and fed to the
    // translator's language resolution; cap them well above any real
    // BCP-47 tag / language name so a 1 MB body cannot turn into a 1 MB
    // "language" echoed back or hashed around.
    private static bool IsPlausibleLanguageField(string? value)
        => value == null
            || (value.Length <= 64 && value.All(c => !char.IsControl(c)));

    private static (string? Error, RouteTranslateCall? Call) ParseRouteTranslateCall(string path, bool deeplxTokenPath, byte[] body)
    {
        try
        {
            if (path.Equals("/v1/translate", StringComparison.OrdinalIgnoreCase))
            {
                var req = JsonSerializer.Deserialize<TranslateRequest>(body, JsonOptions);
                if (!IsPlausibleLanguageField(req?.Target))
                {
                    return ("invalid language", null);
                }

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

                if (!IsPlausibleLanguageField(req.From) || !IsPlausibleLanguageField(req.To))
                {
                    return ("invalid language", null);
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

                if (!IsPlausibleLanguageField(req.From) || !IsPlausibleLanguageField(req.To))
                {
                    return ("invalid language", null);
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

                if (!IsPlausibleLanguageField(req.SourceLang) || !IsPlausibleLanguageField(req.TargetLang))
                {
                    return ("invalid language", null);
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

                if (!IsPlausibleLanguageField(req.From) || !IsPlausibleLanguageField(req.To))
                {
                    return ("invalid language", null);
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
                || deeplxTokenPath)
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

                if (!IsPlausibleLanguageField(req.SourceLang) || !IsPlausibleLanguageField(req.TargetLang))
                {
                    return ("invalid language", null);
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

                if (req.Destination.Count > 16
                    || !IsPlausibleLanguageField(req.Destination[0])
                    || !IsPlausibleLanguageField(req.Source))
                {
                    return ("invalid language", null);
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

    /// <summary>
    /// CORS origin to echo, or null for no CORS headers. With an explicit
    /// allowlist, exact matches are echoed ("*" only when the user
    /// configured it themselves). With an empty allowlist, only loopback
    /// origins are echoed — never "*" — so arbitrary websites cannot read
    /// responses (or preflight) even though the token remains the real gate;
    /// browser-extension origins must be allowlisted explicitly.
    /// </summary>
    private string? ResolveAllowOrigin(string? origin)
    {
        if (string.IsNullOrEmpty(origin))
        {
            return null;
        }

        if (_allowedOrigins.Length == 0)
        {
            return IsLoopbackOrigin(origin) ? origin : null;
        }

        foreach (string allowed in _allowedOrigins)
        {
            if (allowed == "*")
            {
                return "*";
            }

            if (string.Equals(allowed, origin, StringComparison.OrdinalIgnoreCase))
            {
                return origin;
            }
        }

        return null;
    }

    private static bool IsLoopbackOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        return uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }
}
