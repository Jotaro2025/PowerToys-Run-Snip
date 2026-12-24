// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

internal sealed partial class LocalTranslationApiServer
{
    private async Task WritePreflightAsync(NetworkStream stream, string? allowOrigin, CancellationToken cancellationToken, bool keepAlive = false)
    {
        if (allowOrigin == null)
        {
            await WriteJsonAsync(stream, 403, "Forbidden", "{\"error\":\"origin not allowed\"}", null, cancellationToken, keepAlive: false).ConfigureAwait(false);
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
            .Append(keepAlive ? "Connection: keep-alive\r\nKeep-Alive: timeout=15, max=100\r\n\r\n" : "Connection: close\r\n\r\n")
            .ToString();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(
        NetworkStream stream,
        int status,
        string reason,
        string json,
        string? allowOrigin,
        CancellationToken cancellationToken,
        bool keepAlive = false,
        int? retryAfterSeconds = null)
    {
        byte[] body = Encoding.UTF8.GetBytes(json);
        var head = new StringBuilder()
            .Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n")
            .Append("Content-Type: application/json; charset=utf-8\r\n")
            .Append("Content-Length: ").Append(body.Length).Append("\r\n")
            .Append("Cache-Control: no-store\r\n")
            .Append(keepAlive ? "Connection: keep-alive\r\nKeep-Alive: timeout=15, max=100\r\n" : "Connection: close\r\n");

        if (retryAfterSeconds.HasValue)
        {
            head.Append("Retry-After: ").Append(retryAfterSeconds.Value).Append("\r\n");
        }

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
                // Consume optional trailers up to the terminating empty
                // line, bounded in count so an endless trailer stream
                // cannot hold the connection until the request timeout.
                for (int trailers = 0; ; trailers++)
                {
                    if (trailers > 64)
                    {
                        return (null, 400);
                    }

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

    private static async Task<(string? Method, string? Target, string? Version, Dictionary<string, string>? Headers, byte[] BodyPrefix, bool CleanEof)> ReadRequestAsync(
        NetworkStream stream,
        byte[] carryover,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaxHeaderBytes);
        try
        {
            int used = 0;
            if (carryover.Length > 0)
            {
                int copy = Math.Min(carryover.Length, MaxHeaderBytes);
                carryover.AsSpan(0, copy).CopyTo(buffer);
                used = copy;
            }

            int headerEnd = FindHeaderEnd(buffer, used);
            while (headerEnd < 0 && used < MaxHeaderBytes)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(used, MaxHeaderBytes - used), cancellationToken).ConfigureAwait(false);
                if (n <= 0)
                {
                    return (null, null, null, null, [], used == 0);
                }

                used += n;
                headerEnd = FindHeaderEnd(buffer, used);
            }

            if (headerEnd < 0)
            {
                return (null, null, null, null, [], false);
            }

            string text = Encoding.Latin1.GetString(buffer, 0, headerEnd);
            string[] lines = text.Split("\r\n", StringSplitOptions.None);
            if (lines.Length == 0)
            {
                return (null, null, null, null, [], false);
            }

            string[] requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (requestLine.Length < 2)
            {
                return (null, null, null, null, [], false);
            }

            string version = requestLine.Length >= 3 ? requestLine[2] : "HTTP/1.0";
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
                    return (null, null, null, null, [], false);
                }

                string name = line[..colon].Trim();
                string value = line[(colon + 1)..].Trim();

                // Header names are tokens; values must not carry control
                // characters (a smuggled CR/LF cannot appear here — the
                // block was split on CRLF — but other controls can).
                if (name.Length == 0
                    || name.Any(c => c <= ' ' || c >= 0x7F || "()<>@,;:\\\"/[]?={}".Contains(c))
                    || value.Any(c => (c < ' ' && c != '\t') || c == 0x7F))
                {
                    return (null, null, null, null, [], false);
                }

                // Duplicates of the headers that decide auth, framing or
                // routing are ambiguous (first-vs-last reader splits are
                // the classic request-smuggling shape); reject instead of
                // silently taking the last. Other duplicates keep the
                // historical last-wins behavior.
                if (headers.ContainsKey(name)
                    && (name.Equals("authorization", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("content-length", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("host", StringComparison.OrdinalIgnoreCase)))
                {
                    return (null, null, null, null, [], false);
                }

                headers[name] = value;
            }

            int prefixLength = Math.Max(0, used - (headerEnd + 4));
            byte[] bodyPrefix = prefixLength > 0
                ? buffer.AsSpan(headerEnd + 4, prefixLength).ToArray()
                : [];
            return (requestLine[0], requestLine[1], version, headers, bodyPrefix, false);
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

        public byte[] GetRemainingBytes()
        {
            int prefixRem = Math.Max(0, _prefix.Length - _position);
            int bufRem = Math.Max(0, _readCount - _readOffset);
            if (prefixRem == 0 && bufRem == 0)
            {
                return [];
            }

            var remaining = new byte[prefixRem + bufRem];
            if (prefixRem > 0)
            {
                _prefix.AsSpan(_position, prefixRem).CopyTo(remaining);
            }

            if (bufRem > 0 && _readBuffer != null)
            {
                _readBuffer.AsSpan(_readOffset, bufRem).CopyTo(remaining.AsSpan(prefixRem));
            }

            return remaining;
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
