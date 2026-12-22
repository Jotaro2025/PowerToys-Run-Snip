// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Raised when no WebP encoder is available on this system.</summary>
public sealed class WebPEncoderUnavailableException : Exception
{
    public WebPEncoderUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Seam for WebP encoding. The default implementation
/// (<see cref="WicWebPEncoder"/>) uses whatever WIC WebP encoder is
/// registered on the system; a future bundled codec (e.g. libwebp) can be
/// dropped in here without touching the save paths.
/// </summary>
public interface IWebPEncoder
{
    /// <summary>Encodes <paramref name="bitmap"/> as WebP into <paramref name="stream"/>.</summary>
    /// <exception cref="WebPEncoderUnavailableException">No usable WebP encoder.</exception>
    void Encode(BitmapSource bitmap, Stream stream);
}

/// <summary>Process-wide WebP encoder selection (WIC by default).</summary>
public static class WebPEncoding
{
    /// <summary>The encoder used by <see cref="PngEncoder"/> for <see cref="ImageFileFormat.WebP"/>.</summary>
    public static IWebPEncoder Encoder { get; set; } = new WicWebPEncoder();
}

/// <summary>
/// WebP encoding through the system WIC codec registry
/// (<see cref="BitmapEncoder.Create(Guid)"/> with the WebP container format).
/// </summary>
/// <remarks>
/// WPF has no built-in WebP encoder, the WinRT
/// <c>Windows.Graphics.Imaging.BitmapEncoder</c> format list has no WebP, and
/// Microsoft's WebP Image Extension registers only a WIC <em>decoder</em>
/// (there is no <c>CLSID_WICWebpEncoder</c>), so on a stock Windows install
/// this throws <see cref="WebPEncoderUnavailableException"/> and the caller
/// tells the user instead of writing a mislabeled file. Systems with a
/// third-party WIC WebP encoder registered (which also provides the decoder
/// used to discover the container GUID) encode successfully. The output is
/// magic-checked (RIFF/WEBP) before anything reaches the target stream, so a
/// codec that silently substitutes another container can never produce a
/// PNG-in-a-.webp file. Encoder options such as quality cannot be passed
/// through WPF's <see cref="BitmapEncoder"/>, so the registered codec's
/// defaults apply.
/// </remarks>
/// <remarks>
/// The container probe is cached, but a negative result expires after
/// <see cref="NegativeProbeCacheTtl"/> so installing a WebP codec while
/// PowerToys keeps running is picked up without a restart; a positive
/// result is invalidated when encoding then fails as codec-unavailable
/// (codec removed). Encode failures are classified: only codec-shaped
/// errors become <see cref="WebPEncoderUnavailableException"/> — unrelated
/// failures (bad bitmap, out of memory, …) propagate as themselves instead
/// of being misreported as "no WebP encoder".
/// </remarks>
public sealed class WicWebPEncoder : IWebPEncoder
{
    // Smallest valid WebP (1x1 transparent, lossless). Decoded once to learn
    // the WebP container-format GUID from the registered decoder instead of
    // hard-coding a GUID value.
    private const string ProbeWebPBase64 = "UklGRiIAAABXRUJQVlA4IBYAAAAwAQCdASoBAAEADsD+JaQAA3AAAAAA";

    private static readonly object ProbeSync = new();
    private static Guid? _cachedContainer;
    private static bool _probeCached;
    private static DateTime _probedUtc;

    /// <summary>How long a "no WebP codec" probe result is trusted.</summary>
    internal static TimeSpan NegativeProbeCacheTtl { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Test hook: replaces the WIC probe (null = no codec).</summary>
    internal static Func<Guid?>? ProbeOverrideForTests { get; set; }

    public void Encode(BitmapSource bitmap, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ArgumentNullException.ThrowIfNull(stream);

        Guid? container = GetContainerFormat();
        if (container == null)
        {
            throw new WebPEncoderUnavailableException(Properties.Resources.msg_webp_unavailable);
        }

        byte[] bytes;
        try
        {
            var encoder = BitmapEncoder.Create(container.Value);
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var buffer = new MemoryStream();
            encoder.Save(buffer);
            bytes = buffer.ToArray();
        }
        catch (Exception ex) when (IsCodecUnavailableException(ex))
        {
            // No encoder registered for the container (the stock-Windows
            // case) surfaces here as a COM/FileFormat failure from WIC.
            // The cached positive probe is stale (codec removed or never
            // had an encoder half): drop it so the next save re-probes
            // instead of failing the same way forever.
            InvalidateProbeCache();
            throw new WebPEncoderUnavailableException(Properties.Resources.msg_webp_unavailable, ex);
        }

        if (!IsWebP(bytes))
        {
            InvalidateProbeCache();
            throw new WebPEncoderUnavailableException(Properties.Resources.msg_webp_unavailable);
        }

        stream.Write(bytes, 0, bytes.Length);
    }

    /// <summary>
    /// True for failures that mean "no usable WebP codec" (WIC component
    /// not found / unsupported container), as opposed to unrelated encode
    /// failures that must not be reported as a missing codec.
    /// </summary>
    internal static bool IsCodecUnavailableException(Exception ex)
        => ex is COMException or FileFormatException or NotSupportedException;

    /// <summary>
    /// Cached container-format probe. Positive results are kept until
    /// invalidated by an encode failure; negative results expire after
    /// <see cref="NegativeProbeCacheTtl"/>.
    /// </summary>
    internal static Guid? GetContainerFormat()
    {
        lock (ProbeSync)
        {
            if (_probeCached
                && (_cachedContainer != null
                    || DateTime.UtcNow - _probedUtc < NegativeProbeCacheTtl))
            {
                return _cachedContainer;
            }

            _cachedContainer = ProbeOverrideForTests?.Invoke() ?? ProbeContainerFormat();
            _probedUtc = DateTime.UtcNow;
            _probeCached = true;
            return _cachedContainer;
        }
    }

    /// <summary>Drops the cached probe so the next encode re-probes WIC.</summary>
    internal static void InvalidateProbeCache()
    {
        lock (ProbeSync)
        {
            _probeCached = false;
            _cachedContainer = null;
        }
    }

    /// <summary>True when <paramref name="bytes"/> start with the RIFF/WEBP magic.</summary>
    internal static bool IsWebP(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 12
            && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P';

    private static Guid? ProbeContainerFormat()
    {
        try
        {
            byte[] probe = Convert.FromBase64String(ProbeWebPBase64);
            using var stream = new MemoryStream(probe);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Guid container = decoder.CodecInfo.ContainerFormat;
            return container == Guid.Empty ? null : container;
        }
        catch (Exception)
        {
            // No WebP decoder registered either; encoding is certainly
            // unavailable through WIC on this system.
            return null;
        }
    }
}
