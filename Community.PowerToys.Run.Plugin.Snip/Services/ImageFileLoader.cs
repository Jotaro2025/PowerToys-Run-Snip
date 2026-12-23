// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Image container detected from magic bytes (not the file extension).</summary>
public enum DetectedImageFormat
{
    Unknown = 0,
    Png = 1,
    Jpeg = 2,
    WebP = 3,
    Bmp = 4,
    Gif = 5,
    Tiff = 6,
    Heif = 7,
    Ico = 8,
    Qoi = 9,
    Pnm = 10,
    Jpeg2000 = 11,
    Jbig2 = 12,
}

/// <summary>Why an image could not be opened for editing.</summary>
public enum ImageLoadError
{
    None = 0,

    /// <summary>Not a supported image, or the decoder rejected it.</summary>
    Unsupported = 1,

    /// <summary>Pixel dimensions or file size exceed the editor caps.</summary>
    TooLarge = 2,

    /// <summary>The file does not exist or could not be read.</summary>
    Unreadable = 3,

    /// <summary>The clipboard holds no image (and no image file).</summary>
    NoClipboardImage = 4,
}

/// <summary>
/// Loads an existing image (file or clipboard) into the bitmap form the snip
/// editor expects: an unfrozen BGRA32 <see cref="WriteableBitmap"/> at the
/// image's original resolution. Format probing and size validation are pure
/// functions so they can be unit-tested without WPF decoding.
/// </summary>
/// <remarks>
/// Supported containers are PNG, JPEG, WebP, BMP, GIF, TIFF, HEIF/HEIC,
/// ICO/CUR, QOI, Netpbm (PBM/PGM/PPM/PAM/PFM), JPEG 2000 and JBIG2, detected
/// by magic bytes;
/// a mismatched extension is ignored in favor of the actual content. Pixel
/// dimensions are preflighted from the container header before the decoder
/// runs, so a small compressed file cannot expand into an unbounded bitmap
/// (decompression bomb). The preflight is fail-closed: a recognized
/// container whose header dimensions cannot be parsed is rejected as
/// <see cref="ImageLoadError.Unsupported"/> without invoking the decoder,
/// so no crafted header can route around the caps into an unbounded
/// decode (the tradeoff is that exotic-but-valid files the header parser
/// does not understand — e.g. a JPEG whose height is deferred to a DNL
/// segment — are refused rather than decoded). Clipboard payloads get the
/// same treatment as far as the clipboard allows: the PNG stream is read
/// with a hard byte cap, and CF_DIB is byte/dimension-checked from its
/// BITMAPINFOHEADER before <see cref="Clipboard.GetImage"/> materializes
/// a bitmap. PNG/JPEG/BMP decode through WIC first (the historical path,
/// preserving its color/EXIF behavior) with the bundled Sdcb.SimdCodecs
/// codec as fallback; WebP and the newer containers decode through the
/// bundled codec first (stock Windows has no HEIC/QOI/Netpbm decoder and
/// only an optional WebP one) with WIC as fallback. A decode failure in
/// both is <see cref="ImageLoadError.Unsupported"/>, never a throw into
/// the host. Only the first frame/page of a multi-frame file is edited.
/// EXIF/TIFF orientation is applied so phone photos open upright; other
/// metadata is dropped (the editor exports a fresh PNG).
/// </remarks>
public static class ImageFileLoader
{
    /// <summary>Largest accepted image edge, in pixels.</summary>
    public const int MaxImageEdge = 32767;

    /// <summary>
    /// Largest accepted pixel count. 100 MP is ~400 MB as BGRA32 — already far
    /// beyond any screenshot (8K is 33 MP) while still bounding the memory a
    /// crafted or accidental huge image can make the host process allocate.
    /// </summary>
    public const long MaxImagePixels = 100_000_000;

    /// <summary>Largest accepted image payload (file or clipboard), in bytes.</summary>
    public const long MaxImageFileBytes = 200L * 1024 * 1024;

    /// <summary>Detects the container from magic bytes; <see cref="DetectedImageFormat.Unknown"/> when unrecognized or too short.</summary>
    public static DetectedImageFormat DetectFormat(ReadOnlySpan<byte> header)
    {
        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (header.Length >= 8
            && header[0] == 0x89 && header[1] == (byte)'P' && header[2] == (byte)'N' && header[3] == (byte)'G'
            && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A)
        {
            return DetectedImageFormat.Png;
        }

        // JPEG: FF D8 FF
        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
        {
            return DetectedImageFormat.Jpeg;
        }

        // WebP: "RIFF" .... "WEBP"
        if (header.Length >= 12
            && header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F'
            && header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P')
        {
            return DetectedImageFormat.WebP;
        }

        // BMP: "BM" plus a plausible reserved field (bytes 6-9 are zero).
        if (header.Length >= 14
            && header[0] == (byte)'B' && header[1] == (byte)'M'
            && header[6] == 0 && header[7] == 0 && header[8] == 0 && header[9] == 0)
        {
            return DetectedImageFormat.Bmp;
        }

        // GIF: "GIF87a" / "GIF89a"
        if (header.Length >= 6
            && header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F'
            && header[3] == (byte)'8' && (header[4] == (byte)'7' || header[4] == (byte)'9')
            && header[5] == (byte)'a')
        {
            return DetectedImageFormat.Gif;
        }

        // TIFF: "II*\0" (little-endian), "MM\0*" (big-endian), BigTIFF 43.
        if (header.Length >= 4
            && ((header[0] == (byte)'I' && header[1] == (byte)'I' && header[2] == 42 && header[3] == 0)
                || (header[0] == (byte)'M' && header[1] == (byte)'M' && header[2] == 0 && header[3] == 42)
                || (header[0] == (byte)'I' && header[1] == (byte)'I' && header[2] == 43 && header[3] == 0)
                || (header[0] == (byte)'M' && header[1] == (byte)'M' && header[2] == 0 && header[3] == 43)))
        {
            return DetectedImageFormat.Tiff;
        }

        // HEIF/HEIC: ISO-BMFF "ftyp" box with a HEIF brand. AVIF brands are
        // deliberately not matched: the bundled codec does not decode AVIF.
        if (header.Length >= 12
            && header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p'
            && IsHeifBrand(header))
        {
            return DetectedImageFormat.Heif;
        }

        // ICO/CUR: reserved 0, type 1 (icon) or 2 (cursor), count >= 1.
        if (header.Length >= 6
            && header[0] == 0 && header[1] == 0
            && (header[2] == 1 || header[2] == 2) && header[3] == 0
            && (header[4] != 0 || header[5] != 0))
        {
            return DetectedImageFormat.Ico;
        }

        // QOI: "qoif"
        if (header.Length >= 4
            && header[0] == (byte)'q' && header[1] == (byte)'o' && header[2] == (byte)'i' && header[3] == (byte)'f')
        {
            return DetectedImageFormat.Qoi;
        }

        // Netpbm: P1-P7 (PBM/PGM/PPM plain+raw, PAM) and PFM "PF"/"Pf",
        // followed by whitespace.
        if (header.Length >= 3 && header[0] == (byte)'P'
            && ((header[1] >= (byte)'1' && header[1] <= (byte)'7')
                || header[1] == (byte)'F' || header[1] == (byte)'f')
            && (header[2] == (byte)' ' || header[2] == (byte)'\t' || header[2] == (byte)'\r'
                || header[2] == (byte)'\n' || header[2] == (byte)'#'))
        {
            return DetectedImageFormat.Pnm;
        }

        // JPEG 2000 codestream: FF 4F FF 51; JP2 container signature box.
        if (header.Length >= 4
            && ((header[0] == 0xFF && header[1] == 0x4F && header[2] == 0xFF && header[3] == 0x51)
                || (header.Length >= 12
                    && header[0] == 0 && header[1] == 0 && header[2] == 0 && header[3] == 12
                    && header[4] == (byte)'j' && header[5] == (byte)'P'
                    && header[6] == 0x20 && header[7] == 0x20)))
        {
            return DetectedImageFormat.Jpeg2000;
        }

        // JBIG2 file header: 97 4A 42 32 0D 0A 1A 0A
        if (header.Length >= 8
            && header[0] == 0x97 && header[1] == (byte)'J' && header[2] == (byte)'B' && header[3] == (byte)'2'
            && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A)
        {
            return DetectedImageFormat.Jbig2;
        }

        return DetectedImageFormat.Unknown;
    }

    /// <summary>True when the path's extension names a supported image container.</summary>
    public static bool IsSupportedExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string ext = Path.GetExtension(path.Trim());
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".heic", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".heif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ico", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".cur", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".qoi", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pbm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pgm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ppm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pam", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pfm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jp2", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".j2k", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jb2", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validates decoded dimensions against the editor caps. Returns
    /// <see cref="ImageLoadError.None"/> when the image may be materialized.
    /// </summary>
    public static ImageLoadError ValidateDimensions(int pixelWidth, int pixelHeight)
        => ValidateDimensions((long)pixelWidth, pixelHeight);

    /// <summary>
    /// Validates an image payload's byte count (file or clipboard) against
    /// <see cref="MaxImageFileBytes"/>. Returns
    /// <see cref="ImageLoadError.TooLarge"/> when the cap is exceeded.
    /// </summary>
    public static ImageLoadError ValidateByteCount(long byteCount)
        => byteCount > MaxImageFileBytes ? ImageLoadError.TooLarge : ImageLoadError.None;

    /// <summary>
    /// Parses pixel dimensions from the container header without decoding:
    /// PNG IHDR, the first JPEG SOF segment, the BMP DIB header, or the WebP
    /// VP8/VP8L/VP8X chunk (hand-written, strict); the newer containers go
    /// through the bundled codec's header probe
    /// (<see cref="SimdImageCodec.TryReadInfo"/>). Returns <c>false</c> when the format is unknown,
    /// the header is truncated or malformed, or it carries no usable
    /// dimensions (e.g. a JPEG SOF height of 0, defined later by DNL) — the
    /// caller must reject the image (fail-closed), never fall back to
    /// decoding it unchecked. Dimensions are <see cref="long"/> because
    /// PNG/BMP headers can declare values beyond <see cref="int.MaxValue"/>.
    /// </summary>
    public static bool TryParseHeaderDimensions(ReadOnlySpan<byte> header, out long pixelWidth, out long pixelHeight)
    {
        pixelWidth = 0;
        pixelHeight = 0;
        bool parsed = DetectFormat(header) switch
        {
            DetectedImageFormat.Png => TryParsePngDimensions(header, out pixelWidth, out pixelHeight),
            DetectedImageFormat.Jpeg => TryParseJpegDimensions(header, out pixelWidth, out pixelHeight),
            DetectedImageFormat.WebP => TryParseWebPDimensions(header, out pixelWidth, out pixelHeight),
            DetectedImageFormat.Bmp => TryParseBmpDimensions(header, out pixelWidth, out pixelHeight),
            DetectedImageFormat.Unknown => false,
            _ => SimdImageCodec.TryReadInfo(header, out int infoWidth, out int infoHeight)
                && AssignDimensions(infoWidth, infoHeight, out pixelWidth, out pixelHeight),
        };
        if (!parsed)
        {
            pixelWidth = 0;
            pixelHeight = 0;
        }

        return parsed;
    }

    /// <summary>
    /// Maps a JPEG EXIF orientation value (1-8) to the rotation/flip needed to
    /// display the image upright. Unknown values are treated as upright.
    /// </summary>
    public static (double RotationDegrees, bool FlipHorizontal) ExifOrientationTransform(int orientation)
        => orientation switch
        {
            2 => (0, true),
            3 => (180, false),
            4 => (180, true),
            5 => (270, true),
            6 => (90, false),
            7 => (90, true),
            8 => (270, false),
            _ => (0, false),
        };

    /// <summary>
    /// Normalizes a path typed after the Run keyword (e.g. <c>snip open "C:\a b.png"</c>):
    /// trims whitespace and one pair of surrounding double quotes. Returns
    /// <c>null</c> when nothing usable remains.
    /// </summary>
    public static string? NormalizePathArgument(string? argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
        {
            return null;
        }

        string path = argument.Trim();
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"')
        {
            path = path[1..^1].Trim();
        }

        return path.Length == 0 ? null : path;
    }

    /// <summary>
    /// Reads and decodes an image file. Safe to call off the UI thread; the
    /// returned bitmap is frozen so it can cross to the editor STA, where
    /// <see cref="ToEditorBitmap"/> materializes the unfrozen working copy.
    /// </summary>
    public static (WriteableBitmap? Bitmap, ImageLoadError Error) LoadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return (null, ImageLoadError.Unreadable);
            }

            if (ValidateByteCount(info.Length) == ImageLoadError.TooLarge)
            {
                return (null, ImageLoadError.TooLarge);
            }

            byte[] bytes = File.ReadAllBytes(path);
            return DecodeBytes(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Log.Warn($"Snip image file load failed for '{path}': {ex.Message}", typeof(ImageFileLoader));
            return (null, ImageLoadError.Unreadable);
        }
    }

    /// <summary>
    /// Decodes image bytes (any supported container) into an editor bitmap.
    /// The container is probed from magic bytes first, so a text file renamed
    /// to <c>.png</c> is rejected before the decoder ever sees it. The byte
    /// cap and the header dimension preflight also run before decoding, so
    /// an oversized payload — file or clipboard — never reaches the decoder.
    /// </summary>
    public static (WriteableBitmap? Bitmap, ImageLoadError Error) DecodeBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0 || DetectFormat(bytes) == DetectedImageFormat.Unknown)
        {
            return (null, ImageLoadError.Unsupported);
        }

        if (ValidateByteCount(bytes.Length) == ImageLoadError.TooLarge)
        {
            return (null, ImageLoadError.TooLarge);
        }

        // Reject decompression bombs from the header alone, fail-closed:
        // a recognized container whose header dimensions cannot be parsed
        // is refused here instead of being handed to the decoder, whose
        // allocation would then be bounded only after the fact. The frame
        // check below remains as a second line of defense (e.g. a header
        // that understates the decoded frame).
        if (!TryParseHeaderDimensions(bytes, out long headerWidth, out long headerHeight))
        {
            Log.Warn(
                $"Snip image rejected: {DetectFormat(bytes)} header dimensions could not be parsed.",
                typeof(ImageFileLoader));
            return (null, ImageLoadError.Unsupported);
        }

        var headerError = ValidateDimensions(headerWidth, headerHeight);
        if (headerError != ImageLoadError.None)
        {
            return (null, headerError);
        }

        // PNG/JPEG/BMP keep the historical WIC-first path; WebP and the
        // newer containers go through the bundled codec first. Either way
        // the other decoder is the fallback, and the decoded size is
        // re-validated (a header may understate the frame, and EXIF
        // orientation may swap the axes).
        bool simdFirst = DetectFormat(bytes) is not (DetectedImageFormat.Png
            or DetectedImageFormat.Jpeg or DetectedImageFormat.Bmp);
        WriteableBitmap? bitmap = simdFirst
            ? TryDecodeSimd(bytes) ?? TryDecodeWic(bytes)
            : TryDecodeWic(bytes) ?? TryDecodeSimd(bytes);
        if (bitmap == null)
        {
            return (null, ImageLoadError.Unsupported);
        }

        var sizeError = ValidateDimensions(bitmap.PixelWidth, bitmap.PixelHeight);
        if (sizeError != ImageLoadError.None)
        {
            return (null, sizeError);
        }

        return (Freeze(bitmap), ImageLoadError.None);
    }

    private static WriteableBitmap? TryDecodeSimd(byte[] bytes)
    {
        try
        {
            return SimdImageCodec.DecodeToEditorBitmap(bytes);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            Log.Warn($"Snip image decode (bundled codec) failed: {ex.Message}", typeof(ImageFileLoader));
            return null;
        }
    }

    private static WriteableBitmap? TryDecodeWic(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
            {
                return null;
            }

            BitmapFrame frame = decoder.Frames[0];
            if (ValidateDimensions(frame.PixelWidth, frame.PixelHeight) != ImageLoadError.None)
            {
                return null;
            }

            return ToEditorBitmap(ApplyExifOrientation(frame));
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            // Includes "no WIC codec for this container" and corrupt files.
            Log.Warn($"Snip image decode (WIC) failed: {ex.Message}", typeof(ImageFileLoader));
            return null;
        }
    }

    private static bool AssignDimensions(int width, int height, out long pixelWidth, out long pixelHeight)
    {
        pixelWidth = width;
        pixelHeight = height;
        return width > 0 && height > 0;
    }

    private static bool IsHeifBrand(ReadOnlySpan<byte> header)
    {
        // Major brand at offset 8; compatible brands follow the minor
        // version (offset 16), four bytes each, bounded by the box size.
        if (IsHeifBrandCode(header, 8))
        {
            return true;
        }

        long boxSize = ReadUInt32BigEndian(header, 0);
        long limit = boxSize >= 16 && boxSize <= header.Length ? boxSize : header.Length;
        for (int offset = 16; offset + 4 <= limit; offset += 4)
        {
            if (IsHeifBrandCode(header, offset))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHeifBrandCode(ReadOnlySpan<byte> header, int offset)
    {
        if (offset + 4 > header.Length)
        {
            return false;
        }

        ReadOnlySpan<byte> brand = header.Slice(offset, 4);
        return brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8)
            || brand.SequenceEqual("hevc"u8) || brand.SequenceEqual("hevx"u8)
            || brand.SequenceEqual("heim"u8) || brand.SequenceEqual("heis"u8)
            || brand.SequenceEqual("hevm"u8) || brand.SequenceEqual("hevs"u8)
            || brand.SequenceEqual("mif1"u8) || brand.SequenceEqual("mif2"u8)
            || brand.SequenceEqual("msf1"u8);
    }

    /// <summary>
    /// Takes the current clipboard image, if any. The returned bitmap is
    /// frozen; materialize it with <see cref="ToEditorBitmap"/> on the editor
    /// STA before use. Prefers a PNG clipboard
    /// payload (lossless, keeps alpha), then the standard bitmap, then the
    /// first supported image in a copied file list. Must run on an STA thread.
    /// </summary>
    public static (WriteableBitmap? Bitmap, ImageLoadError Error, bool FromFile) LoadClipboard()
    {
        try
        {
            IDataObject? data = Clipboard.GetDataObject();
            if (data == null)
            {
                return (null, ImageLoadError.NoClipboardImage, false);
            }

            // Many apps (browsers, other screenshot tools) place a "PNG" stream
            // next to CF_DIB; it preserves alpha that DIB round-trips lose.
            if (data.GetDataPresent("PNG") && data.GetData("PNG") is Stream pngStream)
            {
                // Bounded read: at most MaxImageFileBytes+1 bytes are ever
                // materialized, however large (or dishonest about its
                // length) the clipboard stream is. DecodeBytes re-checks
                // the cap and preflights the header dimensions.
                byte[]? png = ReadStreamCapped(pngStream, MaxImageFileBytes);
                if (png == null)
                {
                    return (null, ImageLoadError.TooLarge, false);
                }

                if (png.Length > 0 && DetectFormat(png) == DetectedImageFormat.Png)
                {
                    var (bitmap, error) = DecodeBytes(png);
                    if (bitmap != null)
                    {
                        return (bitmap, ImageLoadError.None, false);
                    }

                    if (error == ImageLoadError.TooLarge)
                    {
                        return (null, error, false);
                    }
                }
            }

            // CF_DIB preflight, as far as the clipboard allows: when the
            // DIB is exposed as a stream, check its byte count and its
            // BITMAPINFOHEADER dimensions from the first header bytes
            // only, before Clipboard.GetImage() materializes a bitmap (and
            // ToEditorBitmap a second, editor-sized copy). OLE may already
            // have copied the DIB into that stream — that copy is the
            // clipboard's, not ours — but an over-cap DIB is rejected
            // without any bitmap allocation on top of it. When no stream
            // is exposed, GetImage() is the first materialization and its
            // dimensions are validated immediately, before any copy.
            var dibError = PreflightClipboardDib(data);
            if (dibError != ImageLoadError.None)
            {
                return (null, dibError, false);
            }

            if (Clipboard.ContainsImage())
            {
                BitmapSource? image = Clipboard.GetImage();
                if (image != null)
                {
                    var sizeError = ValidateDimensions(image.PixelWidth, image.PixelHeight);
                    if (sizeError != ImageLoadError.None)
                    {
                        // Drop the only reference before returning: the
                        // over-cap bitmap must not be kept alive by this
                        // frame, and no editor copy is made from it.
                        image = null;
                        return (null, sizeError, false);
                    }

                    return (Freeze(ToEditorBitmap(image)), ImageLoadError.None, false);
                }
            }

            if (data.GetDataPresent(DataFormats.FileDrop)
                && data.GetData(DataFormats.FileDrop) is string[] files)
            {
                foreach (string file in files)
                {
                    if (!IsSupportedExtension(file))
                    {
                        continue;
                    }

                    var (bitmap, error) = LoadFile(file);
                    if (bitmap != null)
                    {
                        return (bitmap, ImageLoadError.None, true);
                    }

                    return (null, error, true);
                }
            }

            return (null, ImageLoadError.NoClipboardImage, false);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            // Clipboard locked by another process or unavailable.
            Log.Warn($"Snip clipboard image load failed: {ex.Message}", typeof(ImageFileLoader));
            return (null, ImageLoadError.NoClipboardImage, false);
        }
    }

    /// <summary>
    /// Reads a stream fully but never materializes more than
    /// <paramref name="maxBytes"/>+1 bytes: returns <c>null</c> as soon as
    /// the stream proves longer than the cap, without reading (or
    /// allocating for) the rest. A seekable stream is rewound first, so a
    /// clipboard stream left positioned at its end still reads from the
    /// start. The stream is not disposed (the clipboard owns it).
    /// </summary>
    internal static byte[]? ReadStreamCapped(Stream stream, long maxBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (stream.CanSeek)
        {
            // Length alone can settle the common over-cap case without a
            // single read; the bounded loop below covers streams whose
            // length is unavailable or understated.
            if (stream.Length > maxBytes)
            {
                return null;
            }

            stream.Position = 0;
        }

        using var buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Validates a CF_DIB payload from its header bytes and total byte
    /// count, without decoding: <see cref="ImageLoadError.Unsupported"/>
    /// when the BITMAPINFOHEADER/BITMAPCOREHEADER cannot be parsed
    /// (fail-closed, same as container headers), and
    /// <see cref="ImageLoadError.TooLarge"/> when the payload exceeds
    /// <see cref="MaxImageFileBytes"/>, the declared dimensions exceed the
    /// pixel caps, or the uncompressed pixel data the header implies
    /// (stride × height) exceeds the byte cap. A negative
    /// <paramref name="totalBytes"/> means the length is unknown; the
    /// header-implied size is still checked.
    /// </summary>
    internal static ImageLoadError ValidateDibHeader(ReadOnlySpan<byte> header, long totalBytes)
    {
        if (totalBytes > MaxImageFileBytes)
        {
            return ImageLoadError.TooLarge;
        }

        if (!TryParseDibDimensions(
                header,
                out long pixelWidth,
                out long pixelHeight,
                out int bitCount,
                out uint compression))
        {
            return ImageLoadError.Unsupported;
        }

        var sizeError = ValidateDimensions(pixelWidth, pixelHeight);
        if (sizeError != ImageLoadError.None)
        {
            return sizeError;
        }

        // BI_RGB (0) / BI_BITFIELDS (3) are uncompressed: the pixel array
        // is stride*height bytes, so an over-cap payload is provable from
        // the header alone even when the stream length is unknown. Other
        // compressions (BI_JPEG/BI_PNG) carry an embedded image whose size
        // only the total byte count above can bound; the dimension caps
        // still bound what decoding it may allocate.
        if (compression is 0 or 3 && bitCount > 0)
        {
            long stride = ((pixelWidth * bitCount) + 31) / 32 * 4;
            if (stride > MaxImageFileBytes / pixelHeight)
            {
                return ImageLoadError.TooLarge;
            }
        }

        return ImageLoadError.None;
    }

    /// <summary>
    /// Parses dimensions/bit depth/compression from a DIB header (the
    /// BITMAPINFOHEADER family, without the 14-byte BMP file header).
    /// </summary>
    internal static bool TryParseDibDimensions(
        ReadOnlySpan<byte> header,
        out long pixelWidth,
        out long pixelHeight,
        out int bitCount,
        out uint compression)
    {
        pixelWidth = 0;
        pixelHeight = 0;
        bitCount = 0;
        compression = 0;
        if (header.Length < 12)
        {
            return false;
        }

        uint dibHeaderSize = ReadUInt32LittleEndian(header, 0);
        if (dibHeaderSize == 12)
        {
            // BITMAPCOREHEADER: 16-bit width/height/planes/bit count.
            pixelWidth = ReadUInt16LittleEndian(header, 4);
            pixelHeight = ReadUInt16LittleEndian(header, 6);
            bitCount = ReadUInt16LittleEndian(header, 10);
            return pixelWidth > 0 && pixelHeight > 0;
        }

        if (dibHeaderSize < 16 || header.Length < 16)
        {
            return false;
        }

        int width = (int)ReadUInt32LittleEndian(header, 4);
        long height = (int)ReadUInt32LittleEndian(header, 8);
        if (width <= 0 || height == 0)
        {
            return false;
        }

        pixelWidth = width;
        pixelHeight = height < 0 ? -height : height;
        bitCount = ReadUInt16LittleEndian(header, 14);
        if (dibHeaderSize >= 20 && header.Length >= 20)
        {
            compression = ReadUInt32LittleEndian(header, 16);
        }

        return true;
    }

    /// <summary>
    /// Byte/dimension preflight for the clipboard's CF_DIB when it is
    /// exposed as a stream; <see cref="ImageLoadError.None"/> when there
    /// is no DIB stream to check (the caller then validates the
    /// materialized bitmap immediately) or the DIB is within caps. Only
    /// the header bytes are read, never the whole payload.
    /// </summary>
    private static ImageLoadError PreflightClipboardDib(IDataObject data)
    {
        if (!data.GetDataPresent(DataFormats.Dib) || data.GetData(DataFormats.Dib) is not Stream dibStream)
        {
            return ImageLoadError.None;
        }

        long totalBytes = -1;
        if (dibStream.CanSeek)
        {
            totalBytes = dibStream.Length;
            if (ValidateByteCount(totalBytes) == ImageLoadError.TooLarge)
            {
                return ImageLoadError.TooLarge;
            }

            dibStream.Position = 0;
        }

        // Largest DIB header (BITMAPV5HEADER) is 124 bytes.
        byte[] header = new byte[124];
        int headerBytes = 0;
        int read;
        while (headerBytes < header.Length
            && (read = dibStream.Read(header, headerBytes, header.Length - headerBytes)) > 0)
        {
            headerBytes += read;
        }

        if (headerBytes == 0)
        {
            return ImageLoadError.None;
        }

        return ValidateDibHeader(header.AsSpan(0, headerBytes), totalBytes);
    }

    /// <summary>
    /// Copies any <see cref="BitmapSource"/> into an unfrozen BGRA32
    /// <see cref="WriteableBitmap"/> (the editor's source form: the magnifier
    /// and mosaic sampler read its back buffer directly).
    /// </summary>
    public static WriteableBitmap ToEditorBitmap(BitmapSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        int width = source.PixelWidth;
        int height = source.PixelHeight;
        BitmapSource bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        bitmap.Lock();
        try
        {
            bgra.CopyPixels(
                new Int32Rect(0, 0, width, height),
                bitmap.BackBuffer,
                checked(bitmap.BackBufferStride * height),
                bitmap.BackBufferStride);
            bitmap.AddDirtyRect(new Int32Rect(0, 0, width, height));
        }
        finally
        {
            bitmap.Unlock();
        }

        return bitmap;
    }

    private static ImageLoadError ValidateDimensions(long pixelWidth, long pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
        {
            return ImageLoadError.Unsupported;
        }

        // Edge caps are checked first (short-circuit), so the product below
        // only runs when both edges are <= MaxImageEdge and cannot overflow.
        if (pixelWidth > MaxImageEdge || pixelHeight > MaxImageEdge
            || pixelWidth * pixelHeight > MaxImagePixels)
        {
            return ImageLoadError.TooLarge;
        }

        return ImageLoadError.None;
    }

    private static bool TryParsePngDimensions(ReadOnlySpan<byte> header, out long pixelWidth, out long pixelHeight)
    {
        pixelWidth = 0;
        pixelHeight = 0;

        // Signature (8) + chunk length (4) + "IHDR" (4) + width/height (8).
        // IHDR is always the first chunk and always 13 bytes of data.
        if (header.Length < 24
            || ReadUInt32BigEndian(header, 8) != 13
            || header[12] != (byte)'I' || header[13] != (byte)'H'
            || header[14] != (byte)'D' || header[15] != (byte)'R')
        {
            return false;
        }

        pixelWidth = ReadUInt32BigEndian(header, 16);
        pixelHeight = ReadUInt32BigEndian(header, 20);
        return pixelWidth > 0 && pixelHeight > 0;
    }

    private static bool TryParseJpegDimensions(ReadOnlySpan<byte> header, out long pixelWidth, out long pixelHeight)
    {
        pixelWidth = 0;
        pixelHeight = 0;

        // Walk marker segments past SOI (FF D8), skipping each segment by its
        // declared length so marker-like bytes inside APPn payloads (e.g. an
        // EXIF thumbnail) are never mistaken for the frame header.
        int offset = 2;
        while (offset + 1 < header.Length)
        {
            if (header[offset] != 0xFF)
            {
                return false;
            }

            // Skip 0xFF fill bytes before the marker code.
            int markerOffset = offset + 1;
            while (markerOffset < header.Length && header[markerOffset] == 0xFF)
            {
                markerOffset++;
            }

            if (markerOffset >= header.Length)
            {
                return false;
            }

            byte marker = header[markerOffset];
            if (marker == 0x00 || marker == 0xD9 || marker == 0xDA)
            {
                // Stuffed byte, EOI, or SOS: entropy data follows and no SOF
                // was seen, so there is no frame header to preflight.
                return false;
            }

            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
            {
                // TEM / RSTn / SOI carry no length field.
                offset = markerOffset + 1;
                continue;
            }

            if (markerOffset + 2 >= header.Length)
            {
                return false;
            }

            int segmentLength = ReadUInt16BigEndian(header, markerOffset + 1);
            if (segmentLength < 2)
            {
                return false;
            }

            // SOF0-SOF15 except DHT (C4), JPG (C8) and DAC (CC).
            bool isStartOfFrame = marker >= 0xC0 && marker <= 0xCF
                && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
            if (isStartOfFrame)
            {
                // Length (2) + precision (1) + height (2) + width (2) must
                // fit in both the segment and the available bytes. A height
                // of 0 means "defined by a later DNL segment" — not usable
                // for preflight, so fall back to the decoder.
                if (segmentLength < 7 || markerOffset + 7 >= header.Length)
                {
                    return false;
                }

                pixelHeight = ReadUInt16BigEndian(header, markerOffset + 4);
                pixelWidth = ReadUInt16BigEndian(header, markerOffset + 6);
                return pixelWidth > 0 && pixelHeight > 0;
            }

            offset = markerOffset + 1 + segmentLength;
        }

        return false;
    }

    private static bool TryParseWebPDimensions(ReadOnlySpan<byte> header, out long pixelWidth, out long pixelHeight)
    {
        pixelWidth = 0;
        pixelHeight = 0;

        // RIFF header (12) + chunk FourCC (4) + chunk size (4). The first
        // chunk is VP8X (extended), VP8L (lossless) or "VP8 " (lossy).
        if (header.Length < 20)
        {
            return false;
        }

        uint chunkSize = ReadUInt32LittleEndian(header, 16);
        if (FourCcEquals(header, "VP8X"))
        {
            // Flags/reserved (4) + canvas width-1 and height-1 as LE24.
            if (chunkSize < 10 || header.Length < 30)
            {
                return false;
            }

            pixelWidth = ReadUInt24LittleEndian(header, 24) + 1L;
            pixelHeight = ReadUInt24LittleEndian(header, 27) + 1L;
            return true;
        }

        if (FourCcEquals(header, "VP8L"))
        {
            // Signature byte 0x2F, then width-1 and height-1 as packed
            // 14-bit little-endian fields.
            if (chunkSize < 5 || header.Length < 25 || header[20] != 0x2F)
            {
                return false;
            }

            uint bits = ReadUInt32LittleEndian(header, 21);
            pixelWidth = (bits & 0x3FFF) + 1L;
            pixelHeight = ((bits >> 14) & 0x3FFF) + 1L;
            return true;
        }

        if (FourCcEquals(header, "VP8 "))
        {
            // Frame tag (3, bit 0 = 0 for a keyframe) + start code
            // 9D 01 2A + scale/width and scale/height as LE16 whose low
            // 14 bits are the dimensions.
            if (chunkSize < 10 || header.Length < 30
                || (header[20] & 0x01) != 0
                || header[23] != 0x9D || header[24] != 0x01 || header[25] != 0x2A)
            {
                return false;
            }

            pixelWidth = ReadUInt16LittleEndian(header, 26) & 0x3FFF;
            pixelHeight = ReadUInt16LittleEndian(header, 28) & 0x3FFF;
            return pixelWidth > 0 && pixelHeight > 0;
        }

        return false;
    }

    private static bool TryParseBmpDimensions(ReadOnlySpan<byte> header, out long pixelWidth, out long pixelHeight)
    {
        pixelWidth = 0;
        pixelHeight = 0;

        // File header (14) + DIB header size (4). BITMAPCOREHEADER (12)
        // stores 16-bit dimensions; every later header (16-byte OS/2 2.x
        // through 124-byte BITMAPV5HEADER) stores 32-bit width/height at
        // the same offsets, with a negative height marking top-down rows.
        if (header.Length < 18)
        {
            return false;
        }

        uint dibHeaderSize = ReadUInt32LittleEndian(header, 14);
        if (dibHeaderSize == 12)
        {
            if (header.Length < 22)
            {
                return false;
            }

            pixelWidth = ReadUInt16LittleEndian(header, 18);
            pixelHeight = ReadUInt16LittleEndian(header, 20);
            return pixelWidth > 0 && pixelHeight > 0;
        }

        if (dibHeaderSize < 16 || header.Length < 26)
        {
            return false;
        }

        int width = (int)ReadUInt32LittleEndian(header, 18);
        long height = (int)ReadUInt32LittleEndian(header, 22);
        if (width <= 0 || height == 0)
        {
            return false;
        }

        pixelWidth = width;
        pixelHeight = height < 0 ? -height : height;
        return true;
    }

    private static bool FourCcEquals(ReadOnlySpan<byte> header, string fourCc)
        => header[12] == (byte)fourCc[0] && header[13] == (byte)fourCc[1]
            && header[14] == (byte)fourCc[2] && header[15] == (byte)fourCc[3];

    private static ushort ReadUInt16BigEndian(ReadOnlySpan<byte> bytes, int offset)
        => (ushort)((bytes[offset] << 8) | bytes[offset + 1]);

    private static uint ReadUInt32BigEndian(ReadOnlySpan<byte> bytes, int offset)
        => ((uint)bytes[offset] << 24) | ((uint)bytes[offset + 1] << 16)
            | ((uint)bytes[offset + 2] << 8) | bytes[offset + 3];

    private static ushort ReadUInt16LittleEndian(ReadOnlySpan<byte> bytes, int offset)
        => (ushort)(bytes[offset] | (bytes[offset + 1] << 8));

    private static int ReadUInt24LittleEndian(ReadOnlySpan<byte> bytes, int offset)
        => bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16);

    private static uint ReadUInt32LittleEndian(ReadOnlySpan<byte> bytes, int offset)
        => bytes[offset] | ((uint)bytes[offset + 1] << 8)
            | ((uint)bytes[offset + 2] << 16) | ((uint)bytes[offset + 3] << 24);

    private static WriteableBitmap Freeze(WriteableBitmap bitmap)
    {
        if (bitmap.CanFreeze)
        {
            bitmap.Freeze();
        }

        return bitmap;
    }

    private static BitmapSource ApplyExifOrientation(BitmapFrame frame)
    {
        int orientation = ReadExifOrientation(frame);
        var (rotation, flip) = ExifOrientationTransform(orientation);
        if (rotation == 0 && !flip)
        {
            return frame;
        }

        // Render through a DrawingVisual instead of TransformedBitmap: a
        // negative-scale flip is not reliably materialized by the latter.
        int width = frame.PixelWidth;
        int height = frame.PixelHeight;
        bool swapAxes = rotation is 90 or 270;
        int newWidth = swapAxes ? height : width;
        int newHeight = swapAxes ? width : height;

        var matrix = Matrix.Identity;
        matrix.Translate(-width / 2.0, -height / 2.0);
        if (flip)
        {
            matrix.Scale(-1, 1);
        }

        if (rotation != 0)
        {
            matrix.Rotate(rotation);
        }

        matrix.Translate(newWidth / 2.0, newHeight / 2.0);

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.PushTransform(new MatrixTransform(matrix));
            dc.DrawImage(frame, new Rect(0, 0, width, height));
            dc.Pop();
        }

        var rendered = new RenderTargetBitmap(newWidth, newHeight, 96, 96, PixelFormats.Pbgra32);
        rendered.Render(visual);
        return rendered;
    }

    private static int ReadExifOrientation(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata metadata)
            {
                // JPEG APP1 IFD0 orientation tag (0x0112).
                object? value = metadata.GetQuery("/app1/ifd/{ushort=274}");
                if (value is ushort orientation)
                {
                    return orientation;
                }
            }
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            // Metadata is best-effort; an unreadable EXIF block means upright.
        }

        return 1;
    }
}
