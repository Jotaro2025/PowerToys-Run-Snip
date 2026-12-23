// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Encodes a <see cref="BitmapSource"/> to PNG bytes so callers do not have to
/// manage the encoder and stream themselves.
/// </summary>
public static class PngEncoder
{
    public static byte[] Encode(BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return MaterializeBuffer(ms);
    }

    /// <summary>
    /// Freezes a snapshot on the calling (UI) thread, then PNG-encodes on the
    /// thread pool so large captures do not stall the STA dispatcher.
    /// </summary>
    public static Task<byte[]> EncodeAsync(BitmapSource bitmap, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        // Snapshot must happen on the bitmap's dispatcher thread (normally UI).
        BitmapSource frozen = FreezeSnapshot(bitmap);
        return Task.Run(() => Encode(frozen), cancellationToken);
    }

    /// <summary>
    /// Encodes in any supported format on the thread pool (auto-save in
    /// the configured default format must not stall the capture STA on a
    /// large TIFF/GIF/WebP encode). Snapshot rules as
    /// <see cref="EncodeAsync(BitmapSource, CancellationToken)"/>.
    /// </summary>
    public static Task<byte[]> EncodeAsync(
        BitmapSource bitmap,
        ImageFileFormat format,
        int jpegQuality,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        BitmapSource frozen = FreezeSnapshot(bitmap);
        return Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var buffer = new MemoryStream();
                EncodeToStream(frozen, buffer, format, jpegQuality);
                return MaterializeBuffer(buffer);
            },
            cancellationToken);
    }

    /// <summary>
    /// Encodes PNG straight into <paramref name="stream"/> (no intermediate
    /// <c>byte[]</c>). Caller owns the stream.
    /// </summary>
    public static void EncodeToStream(BitmapSource bitmap, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ArgumentNullException.ThrowIfNull(stream);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
    }

    /// <summary>
    /// Encodes to a file with an explicit JPEG quality (1-100, clamped).
    /// Freezes on the calling thread, then writes on the thread pool without
    /// building a full extra <c>byte[]</c> via <see cref="MemoryStream.ToArray"/>.
    /// </summary>
    public static Task EncodeToFileAsync(
        BitmapSource bitmap,
        string path,
        ImageFileFormat format,
        int jpegQuality,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        BitmapSource frozen = FreezeSnapshot(bitmap);
        return Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (format is ImageFileFormat.WebP or ImageFileFormat.Tiff or ImageFileFormat.Gif)
                {
                    // Encode fully in memory first: a codec failure throws
                    // before any file is created, so a failed save never
                    // leaves an empty or partial file behind.
                    using var buffer = new MemoryStream();
                    EncodeToStream(frozen, buffer, format, jpegQuality);
                    File.WriteAllBytes(path, buffer.ToArray());
                    return;
                }

                using var fs = new FileStream(
                    path,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.Read,
                    bufferSize: 64 * 1024,
                    FileOptions.Asynchronous);
                EncodeToStream(frozen, fs, format, jpegQuality);
                fs.Flush();
            },
            cancellationToken);
    }

    /// <summary>Maps a file path extension to <see cref="ImageFileFormat"/> (default PNG).</summary>
    public static ImageFileFormat FormatFromPath(string path)
    {
        var ext = Path.GetExtension(path)?.ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" => ImageFileFormat.Jpeg,
            ".webp" => ImageFileFormat.WebP,
            ".bmp" => ImageFileFormat.Bmp,
            ".tif" or ".tiff" => ImageFileFormat.Tiff,
            ".gif" => ImageFileFormat.Gif,
            _ => ImageFileFormat.Png,
        };
    }

    /// <summary>File extension (with dot) for a format.</summary>
    public static string ExtensionFor(ImageFileFormat format) => format switch
    {
        ImageFileFormat.Jpeg => ".jpg",
        ImageFileFormat.WebP => ".webp",
        ImageFileFormat.Bmp => ".bmp",
        ImageFileFormat.Tiff => ".tiff",
        ImageFileFormat.Gif => ".gif",
        _ => ".png",
    };

    /// <summary>
    /// 1-based index into the <c>save_dialog_filter</c> resource
    /// (PNG|JPEG|WebP|BMP|TIFF|GIF) so save dialogs preselect the
    /// configured default format.
    /// </summary>
    public static int SaveDialogFilterIndex(ImageFileFormat format) => format switch
    {
        ImageFileFormat.Jpeg => 2,
        ImageFileFormat.WebP => 3,
        ImageFileFormat.Bmp => 4,
        ImageFileFormat.Tiff => 5,
        ImageFileFormat.Gif => 6,
        _ => 1,
    };

    /// <summary>Clamps a configured JPEG/WebP quality into the encoder's 1-100 range.</summary>
    public static int ClampJpegQuality(int quality) => Math.Clamp(quality, 1, 100);

    public static void EncodeToStream(BitmapSource bitmap, Stream stream, ImageFileFormat format, int jpegQuality)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ArgumentNullException.ThrowIfNull(stream);

        if (format == ImageFileFormat.WebP)
        {
            WebPEncoding.Encoder.Encode(bitmap, stream, ClampJpegQuality(jpegQuality));
            return;
        }

        if (format is ImageFileFormat.Tiff or ImageFileFormat.Gif)
        {
            SimdImageCodec.Encode(bitmap, stream, format, jpegQuality);
            return;
        }

        BitmapEncoder encoder = format switch
        {
            ImageFileFormat.Jpeg => new JpegBitmapEncoder { QualityLevel = ClampJpegQuality(jpegQuality) },
            ImageFileFormat.Bmp => new BmpBitmapEncoder(),
            _ => new PngBitmapEncoder(),
        };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
    }

    /// <summary>
    /// Prefer <see cref="MemoryStream.TryGetBuffer"/> so we only allocate an
    /// exact-sized array when the expandable buffer is larger than <c>Length</c>
    /// (avoids an opaque <see cref="MemoryStream.ToArray"/> when possible).
    /// </summary>
    internal static byte[] MaterializeBuffer(MemoryStream ms)
    {
        ArgumentNullException.ThrowIfNull(ms);

        if (ms.TryGetBuffer(out ArraySegment<byte> segment))
        {
            if (segment.Array != null
                && segment.Offset == 0
                && segment.Count == segment.Array.Length)
            {
                // Internal buffer is already exact-sized — hand it off.
                return segment.Array;
            }

            var exact = new byte[segment.Count];
            if (segment.Count > 0)
            {
                Buffer.BlockCopy(segment.Array!, segment.Offset, exact, 0, segment.Count);
            }

            return exact;
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Frozen snapshot for thread-pool encoding. Materializing copies only
    /// this bitmap's own pixels; Clone would deep-copy a chained source
    /// (e.g. a crop over the whole virtual desktop) on the UI thread.
    /// Already-frozen inputs (the normal export path) are returned as-is.
    /// </summary>
    private static BitmapSource FreezeSnapshot(BitmapSource bitmap)
        => bitmap.IsFrozen ? bitmap : BitmapPreview.MaterializeFrozen(bitmap);
}

/// <summary>On-disk image formats supported by the save dialog (PNG remains default).</summary>
public enum ImageFileFormat
{
    Png,
    Jpeg,
    Bmp,

    /// <summary>Encoded via the bundled codec; see <see cref="SimdWebPEncoder"/>.</summary>
    WebP,

    /// <summary>Encoded via the bundled codec; see <see cref="SimdImageCodec"/>.</summary>
    Tiff,

    /// <summary>Encoded via the bundled codec (palette-quantized); see <see cref="SimdImageCodec"/>.</summary>
    Gif,
}
