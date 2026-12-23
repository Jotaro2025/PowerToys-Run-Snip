// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class ImageFileLoaderTests
{
    private static readonly byte[] PngHeader = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];
    private static readonly byte[] JpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10];
    private static readonly byte[] WebPHeader =
        [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x24, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P'];
    private static readonly byte[] BmpHeader = [(byte)'B', (byte)'M', 0x46, 0, 0, 0, 0, 0, 0, 0, 0x36, 0, 0, 0];

    [TestMethod]
    public void DetectFormatReadsMagicBytes()
    {
        Assert.AreEqual(DetectedImageFormat.Png, ImageFileLoader.DetectFormat(PngHeader));
        Assert.AreEqual(DetectedImageFormat.Jpeg, ImageFileLoader.DetectFormat(JpegHeader));
        Assert.AreEqual(DetectedImageFormat.WebP, ImageFileLoader.DetectFormat(WebPHeader));
        Assert.AreEqual(DetectedImageFormat.Bmp, ImageFileLoader.DetectFormat(BmpHeader));
    }

    [TestMethod]
    public void DetectFormatRejectsUnknownAndShortHeaders()
    {
        Assert.AreEqual(DetectedImageFormat.Unknown, ImageFileLoader.DetectFormat(ReadOnlySpan<byte>.Empty));
        Assert.AreEqual(DetectedImageFormat.Unknown, ImageFileLoader.DetectFormat("hello world, not an image"u8));
        Assert.AreEqual(DetectedImageFormat.Unknown, ImageFileLoader.DetectFormat(PngHeader.AsSpan(0, 4)));

        // RIFF container that is not WebP (e.g. WAV) must not pass.
        byte[] wav = [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x24, 0, 0, 0, (byte)'W', (byte)'A', (byte)'V', (byte)'E'];
        Assert.AreEqual(DetectedImageFormat.Unknown, ImageFileLoader.DetectFormat(wav));

        // "BM" with non-zero reserved bytes is not a BMP header.
        byte[] fakeBmp = [(byte)'B', (byte)'M', 0, 0, 0, 0, 1, 2, 3, 4, 0, 0, 0, 0];
        Assert.AreEqual(DetectedImageFormat.Unknown, ImageFileLoader.DetectFormat(fakeBmp));
    }

    [TestMethod]
    public void IsSupportedExtensionCoversDocumentedFormats()
    {
        Assert.IsTrue(ImageFileLoader.IsSupportedExtension(@"C:\a\b.PNG"));
        Assert.IsTrue(ImageFileLoader.IsSupportedExtension("photo.jpg"));
        Assert.IsTrue(ImageFileLoader.IsSupportedExtension("photo.JPEG"));
        Assert.IsTrue(ImageFileLoader.IsSupportedExtension("photo.webp"));
        Assert.IsTrue(ImageFileLoader.IsSupportedExtension("photo.bmp"));
        Assert.IsTrue(ImageFileLoader.IsSupportedExtension("photo.gif"));
        Assert.IsFalse(ImageFileLoader.IsSupportedExtension("photo.txt"));
        Assert.IsFalse(ImageFileLoader.IsSupportedExtension("photo"));
        Assert.IsFalse(ImageFileLoader.IsSupportedExtension(null));
        Assert.IsFalse(ImageFileLoader.IsSupportedExtension("  "));
    }

    [TestMethod]
    public void ValidateDimensionsEnforcesCaps()
    {
        Assert.AreEqual(ImageLoadError.None, ImageFileLoader.ValidateDimensions(1920, 1080));
        Assert.AreEqual(ImageLoadError.None, ImageFileLoader.ValidateDimensions(7680, 4320));
        Assert.AreEqual(ImageLoadError.Unsupported, ImageFileLoader.ValidateDimensions(0, 100));
        Assert.AreEqual(ImageLoadError.Unsupported, ImageFileLoader.ValidateDimensions(100, -1));
        Assert.AreEqual(
            ImageLoadError.TooLarge,
            ImageFileLoader.ValidateDimensions(ImageFileLoader.MaxImageEdge + 1, 10));
        Assert.AreEqual(
            ImageLoadError.TooLarge,
            ImageFileLoader.ValidateDimensions(20000, 20000));
    }

    [TestMethod]
    public void ValidateByteCountEnforcesCap()
    {
        Assert.AreEqual(ImageLoadError.None, ImageFileLoader.ValidateByteCount(0));
        Assert.AreEqual(ImageLoadError.None, ImageFileLoader.ValidateByteCount(ImageFileLoader.MaxImageFileBytes));
        Assert.AreEqual(
            ImageLoadError.TooLarge,
            ImageFileLoader.ValidateByteCount(ImageFileLoader.MaxImageFileBytes + 1));
    }

    [TestMethod]
    public void TryParseHeaderDimensionsReadsEachSupportedFormat()
    {
        AssertHeaderDimensions(MakePngHeader(1920, 1080), 1920, 1080);
        AssertHeaderDimensions(MakeJpegHeader(1920, 1080), 1920, 1080);
        AssertHeaderDimensions(MakeWebPVp8xHeader(1920, 1080), 1920, 1080);
        AssertHeaderDimensions(MakeWebPVp8lHeader(1920, 1080), 1920, 1080);
        AssertHeaderDimensions(MakeWebPVp8Header(1920, 1080), 1920, 1080);
        AssertHeaderDimensions(MakeBmpHeader(1920, 1080), 1920, 1080);

        // BITMAPCOREHEADER stores 16-bit dimensions; a negative
        // BITMAPINFOHEADER height means top-down rows, not a negative size.
        AssertHeaderDimensions(MakeBmpCoreHeader(640, 480), 640, 480);
        AssertHeaderDimensions(MakeBmpHeader(1920, -1080), 1920, 1080);

        // VP8 scale bits above the 14-bit dimensions are not part of the size.
        byte[] scaledVp8 = MakeWebPVp8Header(1920, 1080);
        scaledVp8[27] |= 0xC0;
        scaledVp8[29] |= 0xC0;
        AssertHeaderDimensions(scaledVp8, 1920, 1080);

        // Header values beyond int range still parse (and are then rejected
        // by the dimension caps, not by an overflow).
        AssertHeaderDimensions(MakePngHeader(0xFFFFFFFFL, 10), 0xFFFFFFFFL, 10);
    }

    [TestMethod]
    public void TryParseJpegDimensionsSkipsSegmentPayloads()
    {
        // An APP1 payload containing a fake SOF with huge dimensions (as an
        // EXIF thumbnail might) must be skipped by segment length; the real
        // progressive SOF2 after a DHT segment wins.
        byte[] jpeg =
        [
            0xFF, 0xD8, // SOI
            0xFF, 0xE1, 0x00, 0x0A, // APP1, length 10
            0xFF, 0xC0, 0x00, 0x11, 0x08, 0xFF, 0xFF, 0xFF, // fake SOF payload
            0xFF, 0xC4, 0x00, 0x04, 0x00, 0x00, // DHT segment
            0xFF, 0xFF, 0xFF, 0xC2, 0x00, 0x0B, 0x08, // fill bytes + SOF2
            0x01, 0xE0, 0x02, 0x80, // height 480, width 640
            0x01, 0x01, 0x11, 0x00,
        ];
        AssertHeaderDimensions(jpeg, 640, 480);
    }

    [TestMethod]
    public void TryParseHeaderDimensionsRejectsTruncatedAndMalformedHeaders()
    {
        byte[][] malformed =
        [
            [],
            "GIF89a"u8.ToArray(), // truncated: no logical screen descriptor
            MakePngHeader(1920, 1080).AsSpan(0, 20).ToArray(), // cut inside IHDR height
            MakePngHeader(0, 1080),
            MakeJpegHeader(1920, 1080).AsSpan(0, 15).ToArray(), // cut inside SOF width
            [0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x08], // SOS before any SOF
            MakeJpegHeader(1920, 0), // height deferred to DNL: no preflight
            MakeWebPVp8xHeader(1920, 1080).AsSpan(0, 27).ToArray(),
            MakeWebPVp8lHeader(1920, 1080).AsSpan(0, 24).ToArray(),
            MakeWebPVp8Header(1920, 1080).AsSpan(0, 29).ToArray(),
            MakeBmpHeader(1920, 1080).AsSpan(0, 24).ToArray(), // cut inside height
            MakeBmpHeader(-1920, 1080),
            MakeBmpHeader(1920, 0),
        ];
        foreach (byte[] header in malformed)
        {
            Assert.IsFalse(
                ImageFileLoader.TryParseHeaderDimensions(header, out long width, out long height),
                "header should not parse: " + Convert.ToHexString(header));
            Assert.AreEqual(0, width);
            Assert.AreEqual(0, height);
        }

        // Corrupted signatures inside an otherwise well-formed header.
        byte[] png = MakePngHeader(1920, 1080);
        png[12] = (byte)'X'; // not IHDR
        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(png, out _, out _));

        byte[] vp8l = MakeWebPVp8lHeader(1920, 1080);
        vp8l[20] = 0x00; // not the VP8L signature byte
        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(vp8l, out _, out _));

        byte[] vp8 = MakeWebPVp8Header(1920, 1080);
        vp8[23] = 0x00; // not the VP8 start code
        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(vp8, out _, out _));

        byte[] bmp = MakeBmpHeader(1920, 1080);
        bmp[14] = 13; // no such DIB header size
        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(bmp, out _, out _));
    }

    [TestMethod]
    public void DecodeBytesRejectsOversizedHeadersBeforeDecoding()
    {
        RunOnStaThread(() =>
        {
            // Header-only payloads: the decoder could only call these
            // Unsupported (truncated), so TooLarge proves the header
            // preflight rejected them before any decoding happened.
            byte[][] oversized =
            [
                MakePngHeader(ImageFileLoader.MaxImageEdge + 1, 10),
                MakePngHeader(20000, 20000), // within edge cap, over pixel cap
                MakePngHeader(0xFFFFFFFFL, 0xFFFFFFFFL),
                MakeJpegHeader(65535, 65535),
                MakeWebPVp8xHeader(20000, 20000),
                MakeWebPVp8lHeader(16384, 16384),
                MakeWebPVp8Header(16383, 16383),
                MakeBmpHeader(20000, 20000),
                MakeBmpHeader(int.MaxValue, 10),
            ];
            foreach (byte[] header in oversized)
            {
                var (bitmap, error) = ImageFileLoader.DecodeBytes(header);
                Assert.IsNull(bitmap);
                Assert.AreEqual(
                    ImageLoadError.TooLarge,
                    error,
                    "header should be rejected as too large: " + Convert.ToHexString(header));
            }

            // A within-cap header with no image data falls through to the
            // decoder and is rejected there: preflight does not widen or
            // narrow what a truncated file gets.
            var (truncatedBitmap, truncatedError) = ImageFileLoader.DecodeBytes(MakePngHeader(1920, 1080));
            Assert.IsNull(truncatedBitmap);
            Assert.AreEqual(ImageLoadError.Unsupported, truncatedError);
        });
    }

    [TestMethod]
    public void DecodeBytesRejectsUnparseableHeadersFailClosed()
    {
        RunOnStaThread(() =>
        {
            // Recognized containers whose header dimensions cannot be
            // parsed are refused outright; the decoder is never invoked
            // as a fallback (its allocation would be unbounded until
            // after the fact).
            byte[] pngNotIhdr = MakePngHeader(1920, 1080);
            pngNotIhdr[12] = (byte)'X';
            byte[] webpBadSignature = MakeWebPVp8lHeader(1920, 1080);
            webpBadSignature[20] = 0x00;
            byte[] bmpBadDibSize = MakeBmpHeader(1920, 1080);
            bmpBadDibSize[14] = 13;
            byte[][] unparseable =
            [
                pngNotIhdr,
                MakePngHeader(0, 1080),
                [0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x08], // JPEG SOS before any SOF
                MakeJpegHeader(1920, 0), // JPEG height deferred to DNL
                webpBadSignature,
                bmpBadDibSize,
                MakeBmpHeader(-1920, 1080),
            ];
            foreach (byte[] header in unparseable)
            {
                Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(header, out _, out _));
                var (bitmap, error) = ImageFileLoader.DecodeBytes(header);
                Assert.IsNull(bitmap);
                Assert.AreEqual(
                    ImageLoadError.Unsupported,
                    error,
                    "unparseable header must be rejected: " + Convert.ToHexString(header));
            }
        });
    }

    [TestMethod]
    public void ValidateDibHeaderPreflightsClipboardBitmap()
    {
        // 1920x1080x32 uncompressed = ~8 MB payload: fine.
        Assert.AreEqual(
            ImageLoadError.None,
            ImageFileLoader.ValidateDibHeader(MakeDibHeader(1920, 1080, bitCount: 32), totalBytes: 1920L * 1080 * 4));

        // Top-down rows (negative height) and BITMAPCOREHEADER parse too.
        Assert.AreEqual(
            ImageLoadError.None,
            ImageFileLoader.ValidateDibHeader(MakeDibHeader(1920, -1080, bitCount: 24), totalBytes: -1));
        Assert.AreEqual(
            ImageLoadError.None,
            ImageFileLoader.ValidateDibHeader(MakeDibCoreHeader(640, 480, bitCount: 24), totalBytes: -1));

        // Declared dimensions over the pixel caps.
        Assert.AreEqual(
            ImageLoadError.TooLarge,
            ImageFileLoader.ValidateDibHeader(MakeDibHeader(20000, 20000, bitCount: 32), totalBytes: -1));

        // Payload byte count over the cap, whatever the header claims.
        Assert.AreEqual(
            ImageLoadError.TooLarge,
            ImageFileLoader.ValidateDibHeader(
                MakeDibHeader(100, 100, bitCount: 32),
                totalBytes: ImageFileLoader.MaxImageFileBytes + 1));

        // Within pixel caps (60 MP) but the uncompressed payload the
        // header implies (10000x6000x4 = 240 MB) exceeds the byte cap,
        // provable from the header alone with unknown stream length.
        Assert.AreEqual(
            ImageLoadError.TooLarge,
            ImageFileLoader.ValidateDibHeader(MakeDibHeader(10000, 6000, bitCount: 32), totalBytes: -1));

        // Unparseable headers fail closed.
        Assert.AreEqual(
            ImageLoadError.Unsupported,
            ImageFileLoader.ValidateDibHeader([1, 2, 3], totalBytes: -1));
        Assert.AreEqual(
            ImageLoadError.Unsupported,
            ImageFileLoader.ValidateDibHeader(MakeDibHeader(0, 1080, bitCount: 32), totalBytes: -1));
        byte[] badSize = MakeDibHeader(1920, 1080, bitCount: 32);
        badSize[0] = 13;
        Assert.AreEqual(
            ImageLoadError.Unsupported,
            ImageFileLoader.ValidateDibHeader(badSize, totalBytes: -1));
    }

    [TestMethod]
    public void ReadStreamCappedBoundsClipboardPngRead()
    {
        byte[] data = new byte[1000];
        Array.Fill(data, (byte)7);

        // Within cap: full content, rewound even if positioned at the end.
        using var within = new MemoryStream(data);
        within.Position = within.Length;
        CollectionAssert.AreEqual(data, ImageFileLoader.ReadStreamCapped(within, maxBytes: 1000));

        // Seekable over-cap: refused from the length alone.
        using var seekableOver = new MemoryStream(data);
        Assert.IsNull(ImageFileLoader.ReadStreamCapped(seekableOver, maxBytes: 999));

        // Non-seekable over-cap: refused as soon as the cap is exceeded,
        // without consuming (or materializing) the whole stream.
        var nonSeekable = new NonSeekableStream(new byte[200_000]);
        Assert.IsNull(ImageFileLoader.ReadStreamCapped(nonSeekable, maxBytes: 100));
        Assert.IsTrue(nonSeekable.BytesRead < 200_000, "over-cap stream must not be read to the end");
    }

    [TestMethod]
    public void ExifOrientationTransformMapsAllValues()
    {
        Assert.AreEqual((0.0, false), ImageFileLoader.ExifOrientationTransform(1));
        Assert.AreEqual((0.0, true), ImageFileLoader.ExifOrientationTransform(2));
        Assert.AreEqual((180.0, false), ImageFileLoader.ExifOrientationTransform(3));
        Assert.AreEqual((180.0, true), ImageFileLoader.ExifOrientationTransform(4));
        Assert.AreEqual((270.0, true), ImageFileLoader.ExifOrientationTransform(5));
        Assert.AreEqual((90.0, false), ImageFileLoader.ExifOrientationTransform(6));
        Assert.AreEqual((90.0, true), ImageFileLoader.ExifOrientationTransform(7));
        Assert.AreEqual((270.0, false), ImageFileLoader.ExifOrientationTransform(8));

        // Out-of-range values are treated as upright.
        Assert.AreEqual((0.0, false), ImageFileLoader.ExifOrientationTransform(0));
        Assert.AreEqual((0.0, false), ImageFileLoader.ExifOrientationTransform(99));
    }

    [TestMethod]
    public void CoerceExifOrientationAcceptsNumericTypes()
    {
        // SHORT is the spec type; LONG/other integer storage must coerce too.
        Assert.AreEqual(6, ImageFileLoader.CoerceExifOrientation((ushort)6));
        Assert.AreEqual(6, ImageFileLoader.CoerceExifOrientation((short)6));
        Assert.AreEqual(6, ImageFileLoader.CoerceExifOrientation(6u));
        Assert.AreEqual(6, ImageFileLoader.CoerceExifOrientation(6));
        Assert.AreEqual(6, ImageFileLoader.CoerceExifOrientation(6L));
        Assert.AreEqual(6, ImageFileLoader.CoerceExifOrientation((byte)6));
        Assert.AreEqual(1, ImageFileLoader.CoerceExifOrientation((ushort)1));
        Assert.AreEqual(8, ImageFileLoader.CoerceExifOrientation(8L));

        // Missing, non-numeric, or out-of-range values mean upright.
        Assert.AreEqual(1, ImageFileLoader.CoerceExifOrientation(null));
        Assert.AreEqual(1, ImageFileLoader.CoerceExifOrientation("6"));
        Assert.AreEqual(1, ImageFileLoader.CoerceExifOrientation(0));
        Assert.AreEqual(1, ImageFileLoader.CoerceExifOrientation(9));
        Assert.AreEqual(1, ImageFileLoader.CoerceExifOrientation(-6));
        Assert.AreEqual(1, ImageFileLoader.CoerceExifOrientation(uint.MaxValue));
        Assert.AreEqual(1, ImageFileLoader.CoerceExifOrientation(long.MaxValue));
    }

    [TestMethod]
    public void NormalizePathArgumentStripsQuotesAndWhitespace()
    {
        Assert.AreEqual(@"C:\a b\shot.png", ImageFileLoader.NormalizePathArgument("  \"C:\\a b\\shot.png\"  "));
        Assert.AreEqual(@"C:\shot.png", ImageFileLoader.NormalizePathArgument(@"C:\shot.png"));
        Assert.IsNull(ImageFileLoader.NormalizePathArgument(null));
        Assert.IsNull(ImageFileLoader.NormalizePathArgument("   "));
        Assert.IsNull(ImageFileLoader.NormalizePathArgument("\"\""));
    }

    [TestMethod]
    public void DecodeBytesRoundTripsPng()
    {
        RunOnStaThread(() =>
        {
            byte[] png = EncodeSolidPng(64, 48);
            var (bitmap, error) = ImageFileLoader.DecodeBytes(png);
            Assert.AreEqual(ImageLoadError.None, error);
            Assert.IsNotNull(bitmap);
            Assert.AreEqual(64, bitmap.PixelWidth);
            Assert.AreEqual(48, bitmap.PixelHeight);
            Assert.IsTrue(bitmap.IsFrozen, "decoded bitmaps cross threads frozen");
        });
    }

    [TestMethod]
    public void DecodeBytesAppliesExifOrientationEndToEnd()
    {
        RunOnStaThread(() =>
        {
            // 40x20, left half red, right half blue.
            byte[] jpeg = EncodeTwoToneJpeg(40, 20);

            // Orientation 6 (rotate 90 CW): axes swap, red half goes on top.
            var (bitmap, error) = ImageFileLoader.DecodeBytes(WithExifOrientation(jpeg, 6));
            Assert.AreEqual(ImageLoadError.None, error);
            Assert.IsNotNull(bitmap);
            Assert.AreEqual(20, bitmap.PixelWidth);
            Assert.AreEqual(40, bitmap.PixelHeight);
            Assert.IsTrue(SampleRed(bitmap, 10, 5) > 150, "top should be red after 90 CW");
            Assert.IsTrue(SampleBlue(bitmap, 10, 35) > 150, "bottom should be blue after 90 CW");

            // Orientation 2 (flip horizontal): size unchanged, halves swap.
            (bitmap, error) = ImageFileLoader.DecodeBytes(WithExifOrientation(jpeg, 2));
            Assert.AreEqual(ImageLoadError.None, error);
            Assert.IsNotNull(bitmap);
            Assert.AreEqual(40, bitmap.PixelWidth);
            Assert.AreEqual(20, bitmap.PixelHeight);
            Assert.IsTrue(SampleBlue(bitmap, 5, 10) > 150, "left should be blue after flip");
            Assert.IsTrue(SampleRed(bitmap, 35, 10) > 150, "right should be red after flip");

            // Orientation 3 (rotate 180): halves swap without axis change.
            (bitmap, error) = ImageFileLoader.DecodeBytes(WithExifOrientation(jpeg, 3));
            Assert.AreEqual(ImageLoadError.None, error);
            Assert.IsNotNull(bitmap);
            Assert.IsTrue(SampleBlue(bitmap, 5, 10) > 150, "left should be blue after 180");

            // Orientation stored as LONG (type 4) instead of SHORT: some
            // writers do this and WIC surfaces a wider CLR type, which
            // must not be dropped (same result as SHORT orientation 6).
            (bitmap, error) = ImageFileLoader.DecodeBytes(WithExifOrientation(jpeg, 6, type: 4));
            Assert.AreEqual(ImageLoadError.None, error);
            Assert.IsNotNull(bitmap);
            Assert.AreEqual(20, bitmap.PixelWidth);
            Assert.AreEqual(40, bitmap.PixelHeight);
            Assert.IsTrue(SampleRed(bitmap, 10, 5) > 150, "top should be red after LONG-typed 90 CW");
            Assert.IsTrue(SampleBlue(bitmap, 10, 35) > 150, "bottom should be blue after LONG-typed 90 CW");
        });
    }

    private static byte[] EncodeTwoToneJpeg(int width, int height)
    {
        var bmp = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = ((y * width) + x) * 4;
                if (x < width / 2)
                {
                    pixels[i + 2] = 255; // red (BGRA)
                }
                else
                {
                    pixels[i] = 255; // blue
                }

                pixels[i + 3] = 255;
            }
        }

        bmp.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
        var encoder = new JpegBitmapEncoder { QualityLevel = 100 };
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    // Inserts a minimal EXIF APP1 segment (one Orientation tag) after SOI.
    // Type 3 is SHORT (the spec type); type 4 is LONG, which some writers
    // use instead. The 4-byte value field holds either little-endian.
    private static byte[] WithExifOrientation(byte[] jpeg, ushort orientation, ushort type = 3)
    {
        byte[] app1 =
        [
            0xFF, 0xE1, 0x00, 0x22, // APP1, length 34
            (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
            (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, // TIFF header, IFD at 8
            1, 0, // one entry
            0x12, 0x01, (byte)type, (byte)(type >> 8), 1, 0, 0, 0, // tag 0x0112, count 1
            (byte)orientation, (byte)(orientation >> 8), 0, 0, // value (+ padding for SHORT)
            0, 0, 0, 0, // next IFD: none
        ];
        byte[] result = new byte[jpeg.Length + app1.Length];
        jpeg.AsSpan(0, 2).CopyTo(result);
        app1.CopyTo(result, 2);
        jpeg.AsSpan(2).CopyTo(result.AsSpan(2 + app1.Length));
        return result;
    }

    private static byte SampleChannel(BitmapSource bitmap, int x, int y, int channel)
    {
        byte[] pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return pixel[channel];
    }

    private static byte SampleRed(BitmapSource bitmap, int x, int y) => SampleChannel(bitmap, x, y, 2);

    private static byte SampleBlue(BitmapSource bitmap, int x, int y) => SampleChannel(bitmap, x, y, 0);

    [TestMethod]
    public void DecodeBytesRejectsNonImageAndTruncatedData()
    {
        RunOnStaThread(() =>
        {
            var (bitmap, error) = ImageFileLoader.DecodeBytes("not an image"u8.ToArray());
            Assert.IsNull(bitmap);
            Assert.AreEqual(ImageLoadError.Unsupported, error);

            // Valid PNG magic but no decodable frame.
            (bitmap, error) = ImageFileLoader.DecodeBytes(PngHeader);
            Assert.IsNull(bitmap);
            Assert.AreEqual(ImageLoadError.Unsupported, error);

            (bitmap, error) = ImageFileLoader.DecodeBytes([]);
            Assert.IsNull(bitmap);
            Assert.AreEqual(ImageLoadError.Unsupported, error);
        });
    }

    [TestMethod]
    public void LoadFileReportsMissingFile()
    {
        string missing = Path.Combine(Path.GetTempPath(), "SnipTests_missing_" + Guid.NewGuid().ToString("N") + ".png");
        var (bitmap, error) = ImageFileLoader.LoadFile(missing);
        Assert.IsNull(bitmap);
        Assert.AreEqual(ImageLoadError.Unreadable, error);
    }

    [TestMethod]
    public void LoadFileTrustsMagicBytesOverExtension()
    {
        RunOnStaThread(() =>
        {
            string path = Path.Combine(Path.GetTempPath(), "SnipTests_" + Guid.NewGuid().ToString("N") + ".jpg");
            try
            {
                // PNG content in a .jpg file still opens (content wins).
                File.WriteAllBytes(path, EncodeSolidPng(20, 10));
                var (bitmap, error) = ImageFileLoader.LoadFile(path);
                Assert.AreEqual(ImageLoadError.None, error);
                Assert.IsNotNull(bitmap);
                Assert.AreEqual(20, bitmap.PixelWidth);

                // Text content in a .jpg file is rejected before decoding.
                File.WriteAllText(path, "plain text, not a jpeg");
                (bitmap, error) = ImageFileLoader.LoadFile(path);
                Assert.IsNull(bitmap);
                Assert.AreEqual(ImageLoadError.Unsupported, error);
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [TestMethod]
    public void ValidateDimensionsExactCapBoundaries()
    {
        // Exactly at each cap is accepted; one past any cap is not.
        Assert.AreEqual(ImageLoadError.None, ImageFileLoader.ValidateDimensions(ImageFileLoader.MaxImageEdge, 1));
        Assert.AreEqual(ImageLoadError.None, ImageFileLoader.ValidateDimensions(1, ImageFileLoader.MaxImageEdge));
        Assert.AreEqual(ImageLoadError.None, ImageFileLoader.ValidateDimensions(10000, 10000));
        Assert.AreEqual(ImageLoadError.TooLarge, ImageFileLoader.ValidateDimensions(10001, 10000));
        Assert.AreEqual(ImageLoadError.TooLarge, ImageFileLoader.ValidateDimensions(1, ImageFileLoader.MaxImageEdge + 1));
        Assert.AreEqual(ImageLoadError.Unsupported, ImageFileLoader.ValidateDimensions(0, 0));
        Assert.AreEqual(ImageLoadError.Unsupported, ImageFileLoader.ValidateDimensions(-1, -1));
        Assert.AreEqual(ImageLoadError.Unsupported, ImageFileLoader.ValidateDimensions(int.MinValue, 10));

        Assert.AreEqual(ImageLoadError.None, ImageFileLoader.ValidateByteCount(ImageFileLoader.MaxImageFileBytes - 1));
        Assert.AreEqual(ImageLoadError.TooLarge, ImageFileLoader.ValidateByteCount(long.MaxValue));
    }

    [TestMethod]
    public void DetectFormatExactMinimumLengths()
    {
        // Each container at exactly its magic length, and one byte short.
        Assert.AreEqual(DetectedImageFormat.Png, ImageFileLoader.DetectFormat(PngHeader.AsSpan(0, 8)));
        Assert.AreEqual(DetectedImageFormat.Unknown, ImageFileLoader.DetectFormat(PngHeader.AsSpan(0, 7)));
        Assert.AreEqual(DetectedImageFormat.Jpeg, ImageFileLoader.DetectFormat(new byte[] { 0xFF, 0xD8, 0xFF }));
        Assert.AreEqual(DetectedImageFormat.Unknown, ImageFileLoader.DetectFormat(new byte[] { 0xFF, 0xD8 }));
        Assert.AreEqual(DetectedImageFormat.Unknown, ImageFileLoader.DetectFormat(new byte[] { 0xFF, 0xD8, 0x00 }));
        Assert.AreEqual(DetectedImageFormat.WebP, ImageFileLoader.DetectFormat(WebPHeader));
        Assert.AreEqual(DetectedImageFormat.Unknown, ImageFileLoader.DetectFormat(WebPHeader.AsSpan(0, 11)));
        Assert.AreEqual(DetectedImageFormat.Bmp, ImageFileLoader.DetectFormat(BmpHeader));
        Assert.AreEqual(DetectedImageFormat.Unknown, ImageFileLoader.DetectFormat(BmpHeader.AsSpan(0, 13)));

        // Magic bytes are case-sensitive and every PNG signature byte counts.
        byte[] lowerBmp = (byte[])BmpHeader.Clone();
        lowerBmp[0] = (byte)'b';
        Assert.AreEqual(DetectedImageFormat.Unknown, ImageFileLoader.DetectFormat(lowerBmp));
        byte[] badPng = (byte[])PngHeader.Clone();
        badPng[7] = 0x0B;
        Assert.AreEqual(DetectedImageFormat.Unknown, ImageFileLoader.DetectFormat(badPng));
    }

    [TestMethod]
    public void IsSupportedExtensionBoundaries()
    {
        Assert.IsTrue(ImageFileLoader.IsSupportedExtension("photo.PnG"));
        Assert.IsTrue(ImageFileLoader.IsSupportedExtension("  photo.png  "));
        Assert.IsTrue(ImageFileLoader.IsSupportedExtension(".png"));
        Assert.IsFalse(ImageFileLoader.IsSupportedExtension("photo.png.txt"));
        Assert.IsFalse(ImageFileLoader.IsSupportedExtension("photo.png?download=1"));
        Assert.IsFalse(ImageFileLoader.IsSupportedExtension("C:/dir.with.dots/photo"));
        Assert.IsFalse(ImageFileLoader.IsSupportedExtension("photo."));
        Assert.IsFalse(ImageFileLoader.IsSupportedExtension(string.Empty));
    }

    [TestMethod]
    public void TryParseHeaderDimensionsMoreMalformedHeaders()
    {
        // PNG: IHDR chunk length must be exactly 13; 1x1 parses.
        byte[] pngBadLength = MakePngHeader(1920, 1080);
        pngBadLength[11] = 12;
        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(pngBadLength, out _, out _));
        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(MakePngHeader(1920, 0), out _, out _));
        AssertHeaderDimensions(MakePngHeader(1, 1), 1, 1);

        // JPEG: EOI / stuffed byte / non-marker garbage / segment length
        // below 2 / zero SOF width all fail closed.
        byte[][] badJpegs =
        [
            [0xFF, 0xD8, 0xFF, 0xD9], // EOI before SOF
            [0xFF, 0xD8, 0xFF, 0x00, 0x11], // stuffed byte
            [0xFF, 0xD8, 0x00, 0x11, 0x22], // garbage where a marker belongs
            [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x01], // segment length 1
            [0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x06, 0x08, 0x00, 0x10], // SOF segment too short
        ];
        foreach (byte[] jpeg in badJpegs)
        {
            Assert.IsFalse(
                ImageFileLoader.TryParseHeaderDimensions(jpeg, out _, out _),
                "jpeg should not parse: " + Convert.ToHexString(jpeg));
        }

        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(MakeJpegHeader(0, 1080), out _, out _));

        // Standalone TEM/RST markers and a DAC segment (0xCC, in the SOF
        // range but not a frame) are skipped before the real SOF0.
        byte[] jpegWithStandalone =
        [
            0xFF, 0xD8,
            0xFF, 0x01, // TEM, no length
            0xFF, 0xD3, // RST3, no length
            0xFF, 0xCC, 0x00, 0x04, 0x00, 0x00, // DAC segment
            0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x01, 0xE0, 0x02, 0x80, 0x01, 0x01, 0x11, 0x00,
        ];
        AssertHeaderDimensions(jpegWithStandalone, 640, 480);

        // WebP: unknown first chunk, undersized chunk declarations, a
        // VP8 interframe and a zero VP8 width fail; stored-minus-one
        // extremes parse.
        byte[] webpAnim = MakeWebPVp8xHeader(1920, 1080);
        webpAnim[12] = (byte)'A';
        webpAnim[13] = (byte)'N';
        webpAnim[14] = (byte)'I';
        webpAnim[15] = (byte)'M';
        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(webpAnim, out _, out _));

        byte[] vp8xSmallChunk = MakeWebPVp8xHeader(1920, 1080);
        vp8xSmallChunk[16] = 9;
        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(vp8xSmallChunk, out _, out _));

        byte[] vp8lSmallChunk = MakeWebPVp8lHeader(1920, 1080);
        vp8lSmallChunk[16] = 4;
        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(vp8lSmallChunk, out _, out _));

        byte[] vp8Interframe = MakeWebPVp8Header(1920, 1080);
        vp8Interframe[20] = 1;
        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(vp8Interframe, out _, out _));
        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(MakeWebPVp8Header(0, 1080), out _, out _));
        AssertHeaderDimensions(MakeWebPVp8xHeader(1, 1), 1, 1);
        AssertHeaderDimensions(MakeWebPVp8lHeader(16384, 16384), 16384, 16384);

        // BMP: zero core width fails; any DIB size from 16 up parses;
        // int.MinValue height is top-down with a 2^31 magnitude.
        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(MakeBmpCoreHeader(0, 480), out _, out _));
        byte[] bmpOs2 = MakeBmpHeader(320, 200);
        bmpOs2[14] = 16;
        AssertHeaderDimensions(bmpOs2, 320, 200);
        AssertHeaderDimensions(MakeBmpHeader(10, int.MinValue), 10, 2147483648L);
    }

    [TestMethod]
    public void ValidateDibHeaderCompressionAndBitCountBoundaries()
    {
        // 10000x6000x32 implies 240 MB uncompressed: over the byte cap
        // for BI_RGB / BI_BITFIELDS, but BI_JPEG carries an embedded
        // image whose size only the total byte count can bound.
        byte[] jpegDib = MakeDibHeader(10000, 6000, bitCount: 32);
        jpegDib[16] = 4; // BI_JPEG
        Assert.AreEqual(ImageLoadError.None, ImageFileLoader.ValidateDibHeader(jpegDib, totalBytes: -1));

        byte[] bitfieldsDib = MakeDibHeader(10000, 6000, bitCount: 32);
        bitfieldsDib[16] = 3; // BI_BITFIELDS
        Assert.AreEqual(
            ImageLoadError.TooLarge,
            ImageFileLoader.ValidateDibHeader(bitfieldsDib, totalBytes: -1));

        // A zero bit count implies no provable payload size.
        Assert.AreEqual(
            ImageLoadError.None,
            ImageFileLoader.ValidateDibHeader(MakeDibHeader(10000, 6000, bitCount: 0), totalBytes: -1));

        // Exactly at the byte cap is accepted.
        Assert.AreEqual(
            ImageLoadError.None,
            ImageFileLoader.ValidateDibHeader(
                MakeDibHeader(100, 100, bitCount: 32),
                totalBytes: ImageFileLoader.MaxImageFileBytes));

        // Direct DIB parsing boundaries.
        Assert.IsFalse(ImageFileLoader.TryParseDibDimensions(
            new byte[11], out _, out _, out _, out _));
        Assert.IsFalse(ImageFileLoader.TryParseDibDimensions(
            MakeDibCoreHeader(0, 480, bitCount: 24), out _, out _, out _, out _));
        byte[] dib16 = MakeDibHeader(320, 200, bitCount: 24);
        dib16[0] = 16;
        Assert.IsFalse(ImageFileLoader.TryParseDibDimensions(
            dib16.AsSpan(0, 15), out _, out _, out _, out _));
        Assert.IsTrue(ImageFileLoader.TryParseDibDimensions(
            MakeDibHeader(10, int.MinValue, bitCount: 32),
            out long width, out long height, out int bitCount, out uint compression));
        Assert.AreEqual(10, width);
        Assert.AreEqual(2147483648L, height);
        Assert.AreEqual(32, bitCount);
        Assert.AreEqual(0u, compression);
    }

    [TestMethod]
    public void ReadStreamCappedArgumentAndZeroCapBoundaries()
    {
        _ = Assert.ThrowsExactly<ArgumentNullException>(
            () => ImageFileLoader.ReadStreamCapped(null, maxBytes: 10));
        _ = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => ImageFileLoader.ReadStreamCapped(new MemoryStream(), maxBytes: -1));

        // A zero cap accepts an empty stream but nothing else.
        Assert.AreEqual(0, ImageFileLoader.ReadStreamCapped(new MemoryStream(), maxBytes: 0).Length);
        Assert.IsNull(ImageFileLoader.ReadStreamCapped(new MemoryStream([1]), maxBytes: 0));

        // Non-seekable stream landing exactly on the cap is accepted whole.
        byte[] data = new byte[100];
        Array.Fill(data, (byte)3);
        CollectionAssert.AreEqual(
            data,
            ImageFileLoader.ReadStreamCapped(new NonSeekableStream(data), maxBytes: 100));
    }

    [TestMethod]
    public void NormalizePathArgumentQuoteBoundaries()
    {
        Assert.AreEqual("\"", ImageFileLoader.NormalizePathArgument("\""));
        Assert.AreEqual("\"a.png", ImageFileLoader.NormalizePathArgument("\"a.png"));
        Assert.AreEqual("a.png\"", ImageFileLoader.NormalizePathArgument("a.png\""));

        // Only one surrounding pair is stripped.
        Assert.AreEqual("\"a.png\"", ImageFileLoader.NormalizePathArgument("\"\"a.png\"\""));
        Assert.AreEqual("a.png", ImageFileLoader.NormalizePathArgument("\"  a.png  \""));
        Assert.IsNull(ImageFileLoader.NormalizePathArgument("\"   \""));
        Assert.IsNull(ImageFileLoader.NormalizePathArgument(string.Empty));
    }

    [TestMethod]
    public void LoadAndDecodeArgumentValidation()
    {
        _ = Assert.ThrowsExactly<ArgumentNullException>(() => ImageFileLoader.DecodeBytes(null));
        _ = Assert.ThrowsExactly<ArgumentNullException>(() => ImageFileLoader.LoadFile(null));
        _ = Assert.ThrowsExactly<ArgumentException>(() => ImageFileLoader.LoadFile("   "));
        _ = Assert.ThrowsExactly<ArgumentNullException>(() => ImageFileLoader.ToEditorBitmap(null));
        Assert.AreEqual((0.0, false), ImageFileLoader.ExifOrientationTransform(-1));
    }

    private static void AssertHeaderDimensions(byte[] header, long expectedWidth, long expectedHeight)
    {
        Assert.IsTrue(
            ImageFileLoader.TryParseHeaderDimensions(header, out long width, out long height),
            "header should parse: " + Convert.ToHexString(header));
        Assert.AreEqual(expectedWidth, width);
        Assert.AreEqual(expectedHeight, height);
    }

    // Minimal headers: only the bytes the preflight parser reads, no image data.
    private static byte[] MakePngHeader(long width, long height) =>
    [
        0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A,
        0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R',
        (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
        (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
    ];

    private static byte[] MakeJpegHeader(int width, int height) =>
    [
        0xFF, 0xD8, // SOI
        0xFF, 0xE0, 0x00, 0x04, (byte)'J', (byte)'F', // APP0
        0xFF, 0xC0, 0x00, 0x0B, 0x08, // SOF0, length 11, precision 8
        (byte)(height >> 8), (byte)height,
        (byte)(width >> 8), (byte)width,
        0x01, 0x01, 0x11, 0x00, // one component
    ];

    private static byte[] MakeWebPVp8xHeader(int width, int height)
    {
        int widthMinusOne = width - 1;
        int heightMinusOne = height - 1;
        return
        [
            (byte)'R', (byte)'I', (byte)'F', (byte)'F', 22, 0, 0, 0,
            (byte)'W', (byte)'E', (byte)'B', (byte)'P',
            (byte)'V', (byte)'P', (byte)'8', (byte)'X', 10, 0, 0, 0,
            0, 0, 0, 0, // flags + reserved
            (byte)widthMinusOne, (byte)(widthMinusOne >> 8), (byte)(widthMinusOne >> 16),
            (byte)heightMinusOne, (byte)(heightMinusOne >> 8), (byte)(heightMinusOne >> 16),
        ];
    }

    private static byte[] MakeWebPVp8lHeader(int width, int height)
    {
        uint bits = (uint)(width - 1) | ((uint)(height - 1) << 14);
        return
        [
            (byte)'R', (byte)'I', (byte)'F', (byte)'F', 17, 0, 0, 0,
            (byte)'W', (byte)'E', (byte)'B', (byte)'P',
            (byte)'V', (byte)'P', (byte)'8', (byte)'L', 5, 0, 0, 0,
            0x2F,
            (byte)bits, (byte)(bits >> 8), (byte)(bits >> 16), (byte)(bits >> 24),
        ];
    }

    private static byte[] MakeWebPVp8Header(int width, int height) =>
    [
        (byte)'R', (byte)'I', (byte)'F', (byte)'F', 22, 0, 0, 0,
        (byte)'W', (byte)'E', (byte)'B', (byte)'P',
        (byte)'V', (byte)'P', (byte)'8', (byte)' ', 10, 0, 0, 0,
        0, 0, 0, // frame tag (keyframe)
        0x9D, 0x01, 0x2A, // start code
        (byte)width, (byte)(width >> 8),
        (byte)height, (byte)(height >> 8),
    ];

    private static byte[] MakeBmpHeader(int width, int height) =>
    [
        (byte)'B', (byte)'M', 54, 0, 0, 0, 0, 0, 0, 0, 54, 0, 0, 0,
        40, 0, 0, 0, // BITMAPINFOHEADER size
        (byte)width, (byte)(width >> 8), (byte)(width >> 16), (byte)(width >> 24),
        (byte)height, (byte)(height >> 8), (byte)(height >> 16), (byte)(height >> 24),
    ];

    private static byte[] MakeBmpCoreHeader(int width, int height) =>
    [
        (byte)'B', (byte)'M', 26, 0, 0, 0, 0, 0, 0, 0, 26, 0, 0, 0,
        12, 0, 0, 0, // BITMAPCOREHEADER size
        (byte)width, (byte)(width >> 8),
        (byte)height, (byte)(height >> 8),
    ];

    // CF_DIB headers: BITMAPINFOHEADER (40) / BITMAPCOREHEADER (12),
    // without the 14-byte BMP file header.
    private static byte[] MakeDibHeader(int width, int height, int bitCount) =>
    [
        40, 0, 0, 0,
        (byte)width, (byte)(width >> 8), (byte)(width >> 16), (byte)(width >> 24),
        (byte)height, (byte)(height >> 8), (byte)(height >> 16), (byte)(height >> 24),
        1, 0, // planes
        (byte)bitCount, (byte)(bitCount >> 8),
        0, 0, 0, 0, // BI_RGB
    ];

    private static byte[] MakeDibCoreHeader(int width, int height, int bitCount) =>
    [
        12, 0, 0, 0,
        (byte)width, (byte)(width >> 8),
        (byte)height, (byte)(height >> 8),
        1, 0,
        (byte)bitCount, (byte)(bitCount >> 8),
    ];

    private sealed class NonSeekableStream : Stream
    {
        private readonly MemoryStream _inner;

        public NonSeekableStream(byte[] data) => _inner = new MemoryStream(data);

        public long BytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = _inner.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static byte[] EncodeSolidPng(int width, int height)
    {
        var bmp = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            pixels[(i * 4) + 3] = 255;
        }

        bmp.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
        return PngEncoder.Encode(bmp);
    }

    private static void RunOnStaThread(Action action)
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        // Background: a Join timeout must fail the test, not keep the
        // test host alive on a wedged foreground STA thread.
        thread.IsBackground = true;
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(30)), "test thread did not finish within 30s");
        if (failure != null)
        {
            throw failure;
        }
    }
}
