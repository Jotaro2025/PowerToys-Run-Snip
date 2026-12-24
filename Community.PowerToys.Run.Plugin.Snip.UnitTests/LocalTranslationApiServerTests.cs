// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class LocalTranslationApiServerTests
{
    private const string Token = "test-token-123";

    private sealed class Reply
    {
        public int Status { get; init; }

        public string Body { get; init; }

        public Dictionary<string, string> Headers { get; init; }
    }

    private static LocalTranslationApiServer Start(
        Func<IReadOnlyList<string>, string, CancellationToken, Task<IReadOnlyList<string>>> translate,
        IReadOnlyList<string> origins = null,
        int rateLimit = LocalTranslationApiServer.DefaultMaxRequestsPerMinute,
        TimeSpan? requestTimeout = null,
        TimeSpan? translationTimeout = null)
    {
        var server = new LocalTranslationApiServer(0, Token, origins ?? [], translate, rateLimit, requestTimeout, translationTimeout);
        server.Start();
        Assert.IsTrue(server.IsRunning, server.LastError);
        Assert.IsTrue(server.Port > 0);
        return server;
    }

    private static Func<IReadOnlyList<string>, string, CancellationToken, Task<IReadOnlyList<string>>> Echo(
        List<(string[] Texts, string Target)> calls = null)
        => (texts, target, _) =>
        {
            if (calls != null)
            {
                lock (calls)
                {
                    calls.Add((texts.ToArray(), target));
                }
            }

            return Task.FromResult<IReadOnlyList<string>>(texts.Select(t => "T:" + t).ToArray());
        };

    private static async Task<Reply> SendAsync(
        LocalTranslationApiServer server,
        string method,
        string path,
        string body = null,
        bool authorized = true,
        string origin = null,
        string host = null,
        string contentType = "application/json")
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port).WaitAsync(TimeSpan.FromSeconds(15));
        using var stream = client.GetStream();

        var request = new StringBuilder()
            .Append(method).Append(' ').Append(path).Append(" HTTP/1.1\r\n")
            .Append("Host: ").Append(host ?? $"127.0.0.1:{server.Port}").Append("\r\n")
            .Append("Connection: close\r\n");

        if (authorized)
        {
            request.Append("Authorization: Bearer ").Append(Token).Append("\r\n");
        }

        if (origin != null)
        {
            request.Append("Origin: ").Append(origin).Append("\r\n");
        }

        byte[] bodyBytes = body == null ? [] : Encoding.UTF8.GetBytes(body);
        if (body != null)
        {
            request.Append("Content-Type: ").Append(contentType).Append("\r\n");
            request.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n");
        }

        request.Append("\r\n");
        byte[] headBytes = Encoding.ASCII.GetBytes(request.ToString());
        await stream.WriteAsync(headBytes).AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes).AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var reader = new System.IO.StreamReader(stream, Encoding.UTF8);
        string raw = await reader.ReadToEndAsync(timeout.Token);
        return Parse(raw);
    }

    private static Reply Parse(string raw)
    {
        int split = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.IsTrue(split > 0, "missing header terminator: " + raw);
        string head = raw[..split];
        string body = raw[(split + 4)..];
        string[] lines = head.Split("\r\n");
        string[] status = lines[0].Split(' ');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }

        return new Reply
        {
            Status = int.Parse(status[1], System.Globalization.CultureInfo.InvariantCulture),
            Body = body,
            Headers = headers,
        };
    }

    private static string TranslateJson(params string[] texts)
        => JsonSerializer.Serialize(new { texts, target = "English" });

    [TestMethod]
    public async Task HealthRequiresToken()
    {
        using var server = Start(Echo());

        var unauthorized = await SendAsync(server, "GET", "/v1/health", authorized: false);
        Assert.AreEqual(401, unauthorized.Status);

        var health = await SendAsync(server, "GET", "/v1/health");
        Assert.AreEqual(200, health.Status);
        StringAssert.Contains(health.Body, "\"status\":\"ok\"");
        Assert.IsFalse(
            health.Headers.ContainsKey("Access-Control-Allow-Origin"),
            "empty origin allowlist must not produce CORS * (no Origin header was sent)");
    }

    [TestMethod]
    public async Task TranslatePreservesOrderAndTarget()
    {
        var calls = new List<(string[] Texts, string Target)>();
        using var server = Start(Echo(calls));

        var reply = await SendAsync(server, "POST", "/v1/translate", TranslateJson("alpha", "beta"));

        Assert.AreEqual(200, reply.Status, reply.Body);
        StringAssert.Contains(reply.Body, "\"translations\"");
        StringAssert.Contains(reply.Body, "T:alpha");
        StringAssert.Contains(reply.Body, "T:beta");
        Assert.HasCount(1, calls);
        CollectionAssert.AreEqual(new[] { "alpha", "beta" }, calls[0].Texts);
        Assert.AreEqual("English", calls[0].Target);
    }

    [TestMethod]
    public async Task RejectsForeignHost()
    {
        using var server = Start(Echo());

        var reply = await SendAsync(server, "GET", "/v1/health", host: "evil.example:17853");

        Assert.AreEqual(400, reply.Status);
    }

    [TestMethod]
    public async Task OriginAllowlistControlsCorsAndPreflight()
    {
        using var server = Start(Echo(), ["chrome-extension://abc"]);

        var allowed = await SendAsync(server, "OPTIONS", "/v1/translate", origin: "chrome-extension://abc");
        Assert.AreEqual(204, allowed.Status);
        Assert.AreEqual("chrome-extension://abc", allowed.Headers["Access-Control-Allow-Origin"]);
        StringAssert.Contains(allowed.Headers["Access-Control-Allow-Headers"], "authorization");

        var denied = await SendAsync(server, "OPTIONS", "/v1/translate", origin: "https://evil.example");
        Assert.AreEqual(403, denied.Status);

        var translated = await SendAsync(server, "POST", "/v1/translate", TranslateJson("x"), origin: "chrome-extension://abc");
        Assert.AreEqual(200, translated.Status);
        Assert.AreEqual("chrome-extension://abc", translated.Headers["Access-Control-Allow-Origin"]);
    }

    [TestMethod]
    public async Task RejectsTooManyTexts()
    {
        using var server = Start(Echo());
        string[] texts = Enumerable.Range(0, LocalTranslationApiServer.MaxTexts + 1).Select(i => "t" + i).ToArray();

        var reply = await SendAsync(server, "POST", "/v1/translate", TranslateJson(texts));

        Assert.AreEqual(413, reply.Status);
    }

    [TestMethod]
    public async Task UnavailableEngineMapsTo503()
    {
        using var server = Start((_, _, _) => throw new LocalApiUnavailableException("provider off"));

        var reply = await SendAsync(server, "POST", "/v1/translate", TranslateJson("x"));

        Assert.AreEqual(503, reply.Status);
        StringAssert.Contains(reply.Body, "provider off");
    }

    [TestMethod]
    public async Task RateLimitReturns429()
    {
        using var server = Start(Echo(), rateLimit: 2);

        Assert.AreEqual(200, (await SendAsync(server, "POST", "/v1/translate", TranslateJson("a"))).Status);
        Assert.AreEqual(200, (await SendAsync(server, "POST", "/v1/translate", TranslateJson("b"))).Status);
        Assert.AreEqual(429, (await SendAsync(server, "POST", "/v1/translate", TranslateJson("c"))).Status);
    }

    [TestMethod]
    public async Task ConcurrentLimitReturnsReadable429WithCorsAndDrainsLargeBody()
    {
        int entered = 0;
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = Start(async (texts, _, token) =>
        {
            if (Interlocked.Increment(ref entered) == 4)
            {
                allEntered.TrySetResult();
            }

            await release.Task.WaitAsync(token);
            return texts;
        }, ["chrome-extension://abc"]);
        var pending = Enumerable.Range(0, 4)
            .Select(i => SendAsync(server, "POST", "/v1/translate", TranslateJson(i.ToString(System.Globalization.CultureInfo.InvariantCulture))))
            .ToArray();
        try
        {
            await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            string largeBody = TranslateJson("fifth") + new string(' ', 200_000);
            var rejected = await SendAsync(server, "POST", "/v1/translate", largeBody, origin: "chrome-extension://abc");
            Assert.AreEqual(429, rejected.Status);
            Assert.AreEqual("chrome-extension://abc", rejected.Headers["Access-Control-Allow-Origin"]);
            StringAssert.Contains(rejected.Body, "too many concurrent requests");
            Assert.AreEqual(4, entered);
            Assert.AreEqual(200, (await SendAsync(server, "GET", "/v1/health")).Status);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(pending);
        }
    }

    [TestMethod]
    public async Task TranslationHasIndependentBudgetAndReturns504BeforeNativeWorkFinishes()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = Start(async (texts, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return texts;
        }, translationTimeout: TimeSpan.FromMilliseconds(1500));
        var pending = SendAsync(server, "POST", "/v1/translate", TranslateJson("slow"));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var reply = await pending.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(504, reply.Status);
            StringAssert.Contains(reply.Body, "translation timed out");
            var stopping = server.StopAsync();
            Assert.IsFalse(stopping.IsCompleted, "StopAsync must track native work until it really exits");
            release.TrySetResult();
            await stopping.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestMethod]
    public async Task RequestDeadlineDoesNotCancelLongerInference()
    {
        await using var server = Start(async (texts, _, token) =>
        {
            await Task.Delay(3000, token);
            return texts;
        }, requestTimeout: TimeSpan.FromMilliseconds(1000), translationTimeout: TimeSpan.FromSeconds(15));

        Assert.AreEqual(200, (await SendAsync(server, "POST", "/v1/translate", TranslateJson("slow"))).Status);
    }

    [TestMethod]
    public async Task StopAsyncCancelsAndDrainsActiveRequestsThenAllowsRestart()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0;
        await using var server = Start(async (texts, _, token) =>
        {
            Interlocked.Increment(ref active);
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return texts;
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        });
        var pending = SendAsync(server, "POST", "/v1/translate", TranslateJson("cancel"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await server.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.AreEqual(0, active);
        Assert.IsFalse(server.IsRunning);
        try
        {
            await pending;
        }
        catch (Exception ex) when (ex is AssertFailedException or System.IO.IOException)
        {
            // A stopped server closes the client without an HTTP response.
        }

        server.Start();
        Assert.IsTrue(server.IsRunning, server.LastError);
        Assert.AreEqual(200, (await SendAsync(server, "GET", "/v1/health")).Status);
    }

    [TestMethod]
    public async Task RejectsMissingBodyFields()
    {
        using var server = Start(Echo());

        var reply = await SendAsync(server, "POST", "/v1/translate", "{\"target\":\"English\"}");

        Assert.AreEqual(400, reply.Status);
    }

    [TestMethod]
    public void ParseOriginsSplitsCommaAndSemicolon()
    {
        CollectionAssert.AreEqual(
            new[] { "chrome-extension://a", "moz-extension://b" },
            LocalTranslationApi.ParseOrigins("chrome-extension://a, moz-extension://b;").ToArray());
        Assert.IsEmpty(LocalTranslationApi.ParseOrigins(null));
        Assert.IsEmpty(LocalTranslationApi.ParseOrigins("   "));
    }

    [TestMethod]
    public void GenerateTokenIsRandomAndStableLength()
    {
        string a = LocalTranslationApi.GenerateToken();
        string b = LocalTranslationApi.GenerateToken();
        Assert.AreEqual(48, a.Length);
        Assert.AreEqual(48, b.Length);
        Assert.AreNotEqual(a, b);
        Assert.IsTrue(a.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'));
    }

    [TestMethod]
    public async Task ChunkedRequestSpanningReadBufferIsParsedAccurately()
    {
        await using var server = Start(Echo());
        string[] items = Enumerable.Range(0, 20).Select(i => $"item-{i:D2}-" + new string((char)('a' + i), 300)).ToArray();
        string body = System.Text.Json.JsonSerializer.Serialize(new { texts = items, target = "English" });
        int split = body.Length / 2;
        string part1 = body[..split];
        string part2 = body[split..];

        string rawRequest =
            $"POST /v1/translate HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            $"Authorization: Bearer {Token}\r\n" +
            $"Content-Type: application/json\r\n" +
            $"Transfer-Encoding: chunked\r\n" +
            $"Connection: close\r\n\r\n" +
            $"{System.Text.Encoding.UTF8.GetByteCount(part1):X}\r\n{part1}\r\n" +
            $"{System.Text.Encoding.UTF8.GetByteCount(part2):X}\r\n{part2}\r\n" +
            $"0\r\n\r\n";

        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(System.Net.IPAddress.Loopback, server.Port).WaitAsync(TimeSpan.FromSeconds(15));
        await using var stream = tcp.GetStream();
        byte[] requestBytes = System.Text.Encoding.UTF8.GetBytes(rawRequest);
        await stream.WriteAsync(requestBytes);
        await stream.FlushAsync();

        using var reader = new System.IO.StreamReader(stream, System.Text.Encoding.UTF8);
        using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        string response = await reader.ReadToEndAsync(readTimeout.Token);
        StringAssert.Contains(response, "200 OK");
        StringAssert.Contains(response, items[0]);
        StringAssert.Contains(response, items[19]);
    }

    [TestMethod]
    public async Task MTranServerCompatibleEndpointsReturnExpectedPayloads()
    {
        await using var server = Start(Echo());

        // Unauthenticated liveness only: no engine/version fingerprint.
        var health = await SendAsync(server, "GET", "/health", authorized: false);
        Assert.AreEqual(200, health.Status);
        StringAssert.Contains(health.Body, "\"status\":\"ok\"");
        Assert.IsFalse(health.Body.Contains("firefoxnmt"), "unauthenticated /health must not fingerprint the engine");

        var version = await SendAsync(server, "GET", "/version", authorized: false);
        Assert.AreEqual(401, version.Status, "/version requires the token");
        var versionAuthed = await SendAsync(server, "GET", "/version");
        Assert.AreEqual(200, versionAuthed.Status);
        StringAssert.Contains(versionAuthed.Body, "firefoxnmt");

        var langs = await SendAsync(server, "GET", "/languages");
        Assert.AreEqual(200, langs.Status);
        StringAssert.Contains(langs.Body, "zh-Hans");

        var detect = await SendAsync(server, "POST", "/detect", """{"text":"你好世界"}""");
        Assert.AreEqual(200, detect.Status);
        StringAssert.Contains(detect.Body, "zh-Hans");

        // Header-only auth: a query-string token is not accepted...
        var queryToken = await SendAsync(server, "POST", $"/translate?token={Token}", """{"from":"en","to":"zh-Hans","text":"Hello"}""", authorized: false);
        Assert.AreEqual(401, queryToken.Status, "query-string tokens must not authenticate");

        var single = await SendAsync(server, "POST", "/translate", """{"from":"en","to":"zh-Hans","text":"Hello"}""");
        Assert.AreEqual(200, single.Status);
        StringAssert.Contains(single.Body, "\"result\":\"T:Hello\"");

        var batch = await SendAsync(server, "POST", "/translate/batch", """{"from":"en","to":"zh-Hans","texts":["Hello","World"]}""");
        Assert.AreEqual(200, batch.Status);
        StringAssert.Contains(batch.Body, "T:Hello");
        StringAssert.Contains(batch.Body, "T:World");

        var imme = await SendAsync(server, "POST", "/imme", """{"source_lang":"en","target_lang":"zh-Hans","text_list":["Hi"]}""");
        Assert.AreEqual(200, imme.Status);
        StringAssert.Contains(imme.Body, "T:Hi");

        var kiss = await SendAsync(server, "POST", "/kiss", """{"from":"en","to":"zh-Hans","text":"Hi"}""");
        Assert.AreEqual(200, kiss.Status);
        StringAssert.Contains(kiss.Body, "T:Hi");

        // ...and neither is a deeplx path token. The path shape still
        // routes once the client sends the Authorization header.
        var deeplxPathToken = await SendAsync(server, "POST", $"/deeplx/{Token}/translate", """{"source_lang":"EN","target_lang":"ZH","text":"Hi"}""", authorized: false);
        Assert.AreEqual(401, deeplxPathToken.Status, "path tokens must not authenticate");

        var deeplx = await SendAsync(server, "POST", $"/deeplx/{Token}/translate", """{"source_lang":"EN","target_lang":"ZH","text":"Hi"}""");
        Assert.AreEqual(200, deeplx.Status);
        StringAssert.Contains(deeplx.Body, "\"code\":200");
        StringAssert.Contains(deeplx.Body, "T:Hi");

        var hcfy = await SendAsync(server, "POST", "/hcfy", """{"source":"英语","destination":["中文(简体)"],"text":"Line1\nLine2"}""");
        Assert.AreEqual(200, hcfy.Status);
        StringAssert.Contains(hcfy.Body, "Line1");
        StringAssert.Contains(hcfy.Body, "Line2");
    }

    [TestMethod]
    public async Task SixteenConcurrentImmeRequestsSucceedWithout429WhenConfigured()
    {
        await using var server = new LocalTranslationApiServer(
            0,
            Token,
            [],
            Echo(),
            translateWithOptions: null,
            maxRequestsPerMinute: 2000,
            maxConcurrentRequests: 32,
            maxConnections: 64);
        server.Start();
        Assert.IsTrue(server.IsRunning, server.LastError);

        var tasks = Enumerable.Range(0, 16)
            .Select(i => SendAsync(
                server,
                "POST",
                "/imme",
                $$"""{"source_lang":"en","target_lang":"zh-Hans","text_list":["Line {{i}}"]}"""))
            .ToArray();

        var replies = await Task.WhenAll(tasks);
        foreach (var reply in replies)
        {
            Assert.AreEqual(200, reply.Status, reply.Body);
        }
    }

    [TestMethod]
    public async Task EmptyOriginAllowlistEchoesOnlyLoopbackOrigins()
    {
        using var server = Start(Echo());

        var loopback = await SendAsync(server, "OPTIONS", "/v1/translate", origin: "http://127.0.0.1:5173");
        Assert.AreEqual(204, loopback.Status);
        Assert.AreEqual("http://127.0.0.1:5173", loopback.Headers["Access-Control-Allow-Origin"]);

        var localhost = await SendAsync(server, "GET", "/v1/health", origin: "http://localhost:3000");
        Assert.AreEqual("http://localhost:3000", localhost.Headers["Access-Control-Allow-Origin"]);

        // Arbitrary websites / extensions get no CORS grant by default.
        var foreign = await SendAsync(server, "OPTIONS", "/v1/translate", origin: "https://evil.example");
        Assert.AreEqual(403, foreign.Status);
        Assert.IsFalse(foreign.Headers.ContainsKey("Access-Control-Allow-Origin"));

        var extension = await SendAsync(server, "OPTIONS", "/v1/translate", origin: "chrome-extension://abc");
        Assert.AreEqual(403, extension.Status, "extension origins must be allowlisted explicitly");

        var foreignActual = await SendAsync(server, "POST", "/v1/translate", TranslateJson("x"), origin: "https://evil.example");
        Assert.IsFalse(foreignActual.Headers.ContainsKey("Access-Control-Allow-Origin"));
    }

    [TestMethod]
    public async Task ExplicitWildcardOriginIsHonored()
    {
        using var server = Start(Echo(), ["*"]);

        var preflight = await SendAsync(server, "OPTIONS", "/v1/translate", origin: "https://example.com");
        Assert.AreEqual(204, preflight.Status);
        Assert.AreEqual("*", preflight.Headers["Access-Control-Allow-Origin"]);
    }

    [TestMethod]
    public async Task KeepAlive_ReusesSingleTcpConnectionAcrossRequests()
    {
        using var server = new LocalTranslationApiServer(0, Token, Array.Empty<string>(), Echo());
        server.Start();
        Assert.IsTrue(server.IsRunning, server.LastError);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port).WaitAsync(TimeSpan.FromSeconds(15));
        using var stream = client.GetStream();

        string body1 = """{"texts":["hello"],"target":"zh-Hans"}""";
        string req1 =
            $"POST /v1/translate HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            $"Authorization: Bearer {Token}\r\n" +
            $"Content-Type: application/json\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(body1)}\r\n" +
            "\r\n" +
            body1;
        await stream.WriteAsync(Encoding.UTF8.GetBytes(req1));

        string resp1 = await ReadHttpResponseAsync(stream);
        StringAssert.Contains(resp1, "HTTP/1.1 200 OK");
        StringAssert.Contains(resp1, "Connection: keep-alive");
        StringAssert.Contains(resp1, "T:hello");

        string body2 = """{"texts":["world"],"target":"zh-Hans"}""";
        string req2 =
            $"POST /v1/translate HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{server.Port}\r\n" +
            $"Authorization: Bearer {Token}\r\n" +
            $"Content-Type: application/json\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(body2)}\r\n" +
            $"Connection: close\r\n" +
            "\r\n" +
            body2;
        await stream.WriteAsync(Encoding.UTF8.GetBytes(req2));

        string resp2 = await ReadHttpResponseAsync(stream);
        StringAssert.Contains(resp2, "HTTP/1.1 200 OK");
        StringAssert.Contains(resp2, "Connection: close");
        StringAssert.Contains(resp2, "T:world");
        Assert.AreEqual(2, server.TotalRequests);
    }

    private static async Task<string> ReadHttpResponseAsync(NetworkStream stream)
    {
        var buffer = new byte[4096];
        var sb = new StringBuilder();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            int n = await stream.ReadAsync(buffer, cts.Token);
            if (n <= 0)
            {
                break;
            }

            sb.Append(Encoding.UTF8.GetString(buffer, 0, n));
            string current = sb.ToString();
            int headerEnd = current.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd >= 0)
            {
                int contentLength = 0;
                foreach (string line in current[..headerEnd].Split("\r\n"))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength);
                    }
                }

                int bodyBytes = Encoding.UTF8.GetByteCount(current[(headerEnd + 4)..]);
                if (bodyBytes >= contentLength)
                {
                    return current;
                }
            }
        }

        return sb.ToString();
    }
}
