// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Text;

using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public sealed class SimdImageCodecTests
{
    [TestMethod]
    public void WebPRoundTripPreservesDimensionsAndAlpha()
    {
        // 8x4 solid semi-transparent red in BGRA order.
        byte[] pixels = new byte[8 * 4 * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 2] = 255;
            pixels[i + 3] = 128;
        }

        byte[] webp = SimdImageCodec.EncodeWebP(pixels, 8, 4, quality: 92);
        Assert.AreEqual(DetectedImageFormat.WebP, ImageFileLoader.DetectFormat(webp));
        Assert.IsTrue(ImageFileLoader.TryParseHeaderDimensions(webp, out long width, out long height));
        Assert.AreEqual(8, width);
        Assert.AreEqual(4, height);

        var (decoded, decodedWidth, decodedHeight) = SimdImageCodec.DecodeToBgra(webp);
        Assert.AreEqual(8, decodedWidth);
        Assert.AreEqual(4, decodedHeight);
        // Lossy codec: alpha must survive approximately, not bit-exactly
        // (exact value varies with encoder version / SIMD path).
        Assert.IsTrue(decoded[3] is >= 112 and <= 144, $"alpha survives the lossy round trip, got {decoded[3]}");
        Assert.IsTrue(decoded[2] > 200, "red channel survives the lossy round trip");
    }

    [TestMethod]
    public void DetectNewContainerFormats()
    {
        Assert.AreEqual(DetectedImageFormat.Gif, ImageFileLoader.DetectFormat("GIF89a"u8));
        Assert.AreEqual(DetectedImageFormat.Gif, ImageFileLoader.DetectFormat("GIF87a"u8));
        Assert.AreEqual(DetectedImageFormat.Tiff, ImageFileLoader.DetectFormat(new byte[] { (byte)'I', (byte)'I', 42, 0 }));
        Assert.AreEqual(DetectedImageFormat.Tiff, ImageFileLoader.DetectFormat(new byte[] { (byte)'M', (byte)'M', 0, 43 }));
        Assert.AreEqual(DetectedImageFormat.Ico, ImageFileLoader.DetectFormat(new byte[] { 0, 0, 1, 0, 1, 0 }));
        Assert.AreEqual(DetectedImageFormat.Ico, ImageFileLoader.DetectFormat(new byte[] { 0, 0, 2, 0, 1, 0 }));
        Assert.AreEqual(DetectedImageFormat.Qoi, ImageFileLoader.DetectFormat("qoif"u8));
        Assert.AreEqual(DetectedImageFormat.Pnm, ImageFileLoader.DetectFormat("P6\n"u8));
        Assert.AreEqual(DetectedImageFormat.Pnm, ImageFileLoader.DetectFormat("PF\n"u8));
        Assert.AreEqual(
            DetectedImageFormat.Jpeg2000,
            ImageFileLoader.DetectFormat(new byte[] { 0xFF, 0x4F, 0xFF, 0x51 }));
        Assert.AreEqual(
            DetectedImageFormat.Jbig2,
            ImageFileLoader.DetectFormat(new byte[] { 0x97, (byte)'J', (byte)'B', (byte)'2', 0x0D, 0x0A, 0x1A, 0x0A }));
    }

    [TestMethod]
    public void DetectHeifBrandsButNotAvif()
    {
        Assert.AreEqual(DetectedImageFormat.Heif, ImageFileLoader.DetectFormat(MakeFtyp("heic", "mif1")));
        Assert.AreEqual(DetectedImageFormat.Heif, ImageFileLoader.DetectFormat(MakeFtyp("mif1", "heic")));
        Assert.AreEqual(DetectedImageFormat.Unknown, ImageFileLoader.DetectFormat(MakeFtyp("avif", "avis")));
        Assert.AreEqual(DetectedImageFormat.Unknown, ImageFileLoader.DetectFormat(MakeFtyp("isom", "iso2")));
    }

    [TestMethod]
    public void HeaderPreflightNewFormats()
    {
        // Real encoded files: the codec header probe needs more than a
        // bare signature, exactly as in DecodeBytes (full payload).
        byte[] pixels = new byte[16 * 8 * 4];
        byte[] gif = SimdImageCodec.EncodeToBytes(pixels, 16, 8, ImageFileFormat.Gif);
        Assert.AreEqual(DetectedImageFormat.Gif, ImageFileLoader.DetectFormat(gif));
        Assert.IsTrue(ImageFileLoader.TryParseHeaderDimensions(gif, out long gifWidth, out long gifHeight));
        Assert.AreEqual(16, gifWidth);
        Assert.AreEqual(8, gifHeight);

        byte[] tiff = SimdImageCodec.EncodeToBytes(pixels, 16, 8, ImageFileFormat.Tiff);
        Assert.AreEqual(DetectedImageFormat.Tiff, ImageFileLoader.DetectFormat(tiff));
        Assert.IsTrue(ImageFileLoader.TryParseHeaderDimensions(tiff, out long tiffWidth, out long tiffHeight));
        Assert.AreEqual(16, tiffWidth);
        Assert.AreEqual(8, tiffHeight);

        // QOI header (14) + end marker (8): width/height BE32 at offset 4.
        byte[] qoi = new byte[22];
        "qoif"u8.CopyTo(qoi);
        qoi[6] = 0x02;
        qoi[10] = 0x01;
        qoi[12] = 4;
        qoi[21] = 1;
        Assert.IsTrue(ImageFileLoader.TryParseHeaderDimensions(qoi, out long qoiWidth, out long qoiHeight));
        Assert.AreEqual(512, qoiWidth);
        Assert.AreEqual(256, qoiHeight);

        // Truncated/malformed new-format headers fail closed.
        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions("GIF89a"u8, out _, out _));
        Assert.IsFalse(ImageFileLoader.TryParseHeaderDimensions(MakeFtyp("heic", "mif1"), out _, out _));
    }

    [TestMethod]
    public void SupportedExtensionsCoverNewFormats()
    {
        foreach (string ext in new[]
        {
            ".gif", ".tif", ".tiff", ".heic", ".heif", ".ico", ".cur", ".qoi",
            ".pbm", ".pgm", ".ppm", ".pam", ".pfm", ".jp2", ".j2k", ".jb2",
        })
        {
            Assert.IsTrue(ImageFileLoader.IsSupportedExtension("photo" + ext), ext);
        }

        Assert.IsFalse(ImageFileLoader.IsSupportedExtension("photo.avif"));
        Assert.IsFalse(ImageFileLoader.IsSupportedExtension("photo.txt"));
    }

    private static byte[] MakeFtyp(string majorBrand, string compatibleBrand)
    {
        byte[] bytes = new byte[24];
        bytes[3] = 24;
        Encoding.ASCII.GetBytes("ftyp").CopyTo(bytes, 4);
        Encoding.ASCII.GetBytes(majorBrand).CopyTo(bytes, 8);
        Encoding.ASCII.GetBytes(compatibleBrand).CopyTo(bytes, 16);
        return bytes;
    }
}
