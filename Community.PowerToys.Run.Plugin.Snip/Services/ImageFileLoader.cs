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
}

/// <summary>Why an image could not be opened for editing.</summary>
public enum ImageLoadError
{
    None = 0,

    /// <summary>Not a PNG/JPEG/WebP/BMP image, or the decoder rejected it.</summary>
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
/// Supported containers are PNG, JPEG, WebP and BMP, detected by magic bytes;
/// a mismatched extension is ignored in favor of the actual content. WebP
/// decoding goes through WIC, so it needs the Windows WebP codec; when the
/// codec is missing the load fails as <see cref="ImageLoadError.Unsupported"/>
/// instead of throwing into the host. Only the first frame of a multi-frame
/// file is edited. JPEG EXIF orientation is applied so phone photos open
/// upright; other metadata is dropped (the editor exports a fresh PNG).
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

    /// <summary>Largest accepted image file, in bytes.</summary>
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
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validates decoded dimensions against the editor caps. Returns
    /// <see cref="ImageLoadError.None"/> when the image may be materialized.
    /// </summary>
    public static ImageLoadError ValidateDimensions(int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
        {
            return ImageLoadError.Unsupported;
        }

        if (pixelWidth > MaxImageEdge || pixelHeight > MaxImageEdge
            || (long)pixelWidth * pixelHeight > MaxImagePixels)
        {
            return ImageLoadError.TooLarge;
        }

        return ImageLoadError.None;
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

            if (info.Length > MaxImageFileBytes)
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
    /// to <c>.png</c> is rejected before the decoder ever sees it.
    /// </summary>
    public static (WriteableBitmap? Bitmap, ImageLoadError Error) DecodeBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0 || DetectFormat(bytes) == DetectedImageFormat.Unknown)
        {
            return (null, ImageLoadError.Unsupported);
        }

        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
            {
                return (null, ImageLoadError.Unsupported);
            }

            BitmapFrame frame = decoder.Frames[0];
            var sizeError = ValidateDimensions(frame.PixelWidth, frame.PixelHeight);
            if (sizeError != ImageLoadError.None)
            {
                return (null, sizeError);
            }

            BitmapSource oriented = ApplyExifOrientation(frame);
            return (Freeze(ToEditorBitmap(oriented)), ImageLoadError.None);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            // Includes "no WIC codec for this container" (e.g. WebP without the
            // Windows WebP extensions) and truncated/corrupt files.
            Log.Warn($"Snip image decode failed: {ex.Message}", typeof(ImageFileLoader));
            return (null, ImageLoadError.Unsupported);
        }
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
            if (data.GetDataPresent("PNG") && data.GetData("PNG") is MemoryStream pngStream)
            {
                byte[] png = pngStream.ToArray();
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

            if (Clipboard.ContainsImage())
            {
                BitmapSource? image = Clipboard.GetImage();
                if (image != null)
                {
                    var sizeError = ValidateDimensions(image.PixelWidth, image.PixelHeight);
                    if (sizeError != ImageLoadError.None)
                    {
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
