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
        Assert.IsFalse(ImageFileLoader.IsSupportedExtension("photo.gif"));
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
        thread.Start();
        thread.Join();
        if (failure != null)
        {
            throw failure;
        }
    }
}
