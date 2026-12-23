// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Sdcb.SimdCodecs;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Heif;
using Sdcb.SimdCodecs.Webp;

using CodecImageFormat = Sdcb.SimdCodecs.Abstractions.ImageFormat;
using CodecPixelFormat = Sdcb.SimdCodecs.Abstractions.PixelFormat;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Bundled image codecs (Sdcb.SimdCodecs, pure-managed SIMD): WebP/TIFF/GIF
/// encoding that does not depend on a system WIC encoder, and decoding for
/// the containers WIC cannot be relied on for (WebP, HEIC, TIFF, GIF, ICO,
/// QOI, Netpbm, JPEG 2000, JBIG2). HEIF ships as an opt-in package upstream
/// (HEVC patent notice) and is registered with the facade exactly once.
/// </summary>
public static class SimdImageCodec
{
    // Lazy gives exactly-once registration without the publish-before-register
    // race of a flag flipped before Register runs; a failed registration is
    // not latched as success (the exception propagates to the caller's guard).
    private static readonly Lazy<bool> HeifRegistration = new(
        () =>
        {
            ImageCodecs.Register(HeifImageDecoder.Registration);
            return true;
        },
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Header-only probe (format + stored dimensions) via the codec facade,
    /// used to preflight the formats <see cref="ImageFileLoader"/> has no
    /// hand-written header parser for. Returns <c>false</c> for unknown or
    /// malformed headers; callers must fail closed.
    /// </summary>
    public static bool TryReadInfo(ReadOnlySpan<byte> bytes, out int pixelWidth, out int pixelHeight)
    {
        pixelWidth = 0;
        pixelHeight = 0;
        try
        {
            EnsureHeifRegistered();
            if (!ImageCodecs.TryReadInfo(bytes, out ImageInfo info)
                || info.Width <= 0 || info.Height <= 0)
            {
                return false;
            }

            pixelWidth = info.Width;
            pixelHeight = info.Height;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException
            or IOException or InvalidOperationException or OverflowException or IndexOutOfRangeException)
        {
            return false;
        }
    }

    /// <summary>
    /// Decodes image bytes to the editor's BGRA32 form with EXIF/TIFF
    /// orientation applied (phone photos open upright). Only the first
    /// frame/page of a multi-frame file is decoded. Throws on corrupt or
    /// unsupported data; the caller maps that to a load error.
    /// </summary>
    public static WriteableBitmap DecodeToEditorBitmap(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        EnsureHeifRegistered();
        using PixelBuffer image = ImageCodecs.Decode(
            bytes,
            CodecPixelFormat.Bgra32,
            new DecodeOptions { ApplyOrientation = true });
        var bitmap = new WriteableBitmap(image.Width, image.Height, 96, 96, PixelFormats.Bgra32, null);
        bitmap.Lock();
        try
        {
            // Copy straight from the codec buffer into the back buffer:
            // WritePixels over image.Pixels.ToArray() would allocate and copy
            // a second full frame for every opened image.
            unsafe
            {
                byte* destination = (byte*)bitmap.BackBuffer;
                ReadOnlySpan<byte> source = image.Pixels;
                int rowBytes = checked(image.Width * 4);
                for (int y = 0; y < image.Height; y++)
                {
                    source.Slice(y * image.Stride, rowBytes)
                        .CopyTo(new Span<byte>(destination + (y * bitmap.BackBufferStride), rowBytes));
                }
            }

            bitmap.AddDirtyRect(new Int32Rect(0, 0, image.Width, image.Height));
        }
        finally
        {
            bitmap.Unlock();
        }

        return bitmap;
    }

    /// <summary>
    /// Encodes a bitmap as WebP (lossy, <paramref name="quality"/> 1-100),
    /// TIFF or GIF through the bundled codecs. Alpha is preserved where the
    /// container supports it (WebP/TIFF; GIF quantizes to a palette).
    /// </summary>
    public static void Encode(BitmapSource bitmap, Stream stream, ImageFileFormat format, int quality)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ArgumentNullException.ThrowIfNull(stream);
        EnsureHeifRegistered();

        CodecImageFormat codecFormat = format switch
        {
            ImageFileFormat.WebP => CodecImageFormat.Webp,
            ImageFileFormat.Tiff => CodecImageFormat.Tiff,
            ImageFileFormat.Gif => CodecImageFormat.Gif,
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Not a SimdCodecs-encoded format."),
        };

        int width = bitmap.PixelWidth;
        int height = bitmap.PixelHeight;
        BitmapSource bgra = bitmap.Format == PixelFormats.Bgra32
            ? bitmap
            : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        int stride = checked(width * 4);
        byte[] pixels = new byte[checked(stride * height)];
        bgra.CopyPixels(pixels, stride, 0);

        EncodeOptions? options = format == ImageFileFormat.WebP
            ? new WebpLossyEncodeOptions { Quality = Math.Clamp(quality, 1, 100) }
            : null;
        ImageCodecs.Encode(
            pixels,
            width,
            height,
            CodecPixelFormat.Bgra32,
            codecFormat,
            stream,
            stride: stride,
            options: options);
    }

    /// <summary>Encodes raw BGRA32 pixels as WebP; the round-trip seam for tests.</summary>
    internal static byte[] EncodeWebP(byte[] bgraPixels, int width, int height, int quality)
    {
        EnsureHeifRegistered();
        using var stream = new MemoryStream();
        ImageCodecs.Encode(
            bgraPixels,
            width,
            height,
            CodecPixelFormat.Bgra32,
            CodecImageFormat.Webp,
            stream,
            stride: checked(width * 4),
            options: new WebpLossyEncodeOptions { Quality = Math.Clamp(quality, 1, 100) });
        return stream.ToArray();
    }

    /// <summary>Encodes raw BGRA32 pixels to TIFF/GIF bytes; the round-trip seam for tests.</summary>
    internal static byte[] EncodeToBytes(byte[] bgraPixels, int width, int height, ImageFileFormat format)
    {
        EnsureHeifRegistered();
        using var stream = new MemoryStream();
        ImageCodecs.Encode(
            bgraPixels,
            width,
            height,
            CodecPixelFormat.Bgra32,
            format == ImageFileFormat.Tiff ? CodecImageFormat.Tiff : CodecImageFormat.Gif,
            stream,
            stride: checked(width * 4));
        return stream.ToArray();
    }

    /// <summary>Decodes image bytes to raw BGRA32 pixels; the round-trip seam for tests.</summary>
    internal static (byte[] Pixels, int Width, int Height) DecodeToBgra(byte[] bytes)
    {
        EnsureHeifRegistered();
        using PixelBuffer image = ImageCodecs.Decode(
            bytes,
            CodecPixelFormat.Bgra32,
            new DecodeOptions { ApplyOrientation = true });
        return (image.Pixels.ToArray(), image.Width, image.Height);
    }

    private static void EnsureHeifRegistered() => _ = HeifRegistration.Value;
}
