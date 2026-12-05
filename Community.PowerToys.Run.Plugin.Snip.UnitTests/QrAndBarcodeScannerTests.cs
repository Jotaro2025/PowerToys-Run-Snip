// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Linq;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Community.PowerToys.Run.Plugin.Snip.UI;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class QrAndBarcodeScannerTests
{
    [TestMethod]
    public void ScanBgraDecodesVersion1QrCodeWithHttpsUrl()
    {
        const string expectedUrl = "https://example.com";
        byte[] bgra = QrAndBarcodeScanner.RenderQrBgra(
            expectedUrl,
            modulePixels: 6,
            quietZoneModules: 4,
            out int width,
            out int height,
            out int stride);

        var results = QrAndBarcodeScanner.ScanBgra(bgra, width, height, stride);
        Assert.AreEqual(1, results.Count);
        Assert.AreEqual("QR", results[0].Format);
        Assert.AreEqual(expectedUrl, results[0].Text);
        Assert.IsNotNull(results[0].HttpUri);
        Assert.AreEqual(new Uri(expectedUrl), results[0].HttpUri);
    }

    [TestMethod]
    public void ScanBgraDecodesCode128Barcode()
    {
        const string expectedPayload = "SNIP-2026";
        byte[] bgra = QrAndBarcodeScanner.RenderCode128Bgra(
            expectedPayload,
            moduleWidth: 4,
            barHeight: 60,
            quietZoneModules: 10,
            out int width,
            out int height,
            out int stride);

        var results = QrAndBarcodeScanner.ScanBgra(bgra, width, height, stride);
        Assert.AreEqual(1, results.Count);
        Assert.AreEqual("CODE-128", results[0].Format);
        Assert.AreEqual(expectedPayload, results[0].Text);
        Assert.IsNull(results[0].HttpUri);
    }


    [TestMethod]
    public void ScanBgraFindsTwoSideBySideQrCodes()
    {
        byte[] first = QrAndBarcodeScanner.RenderQrBgra(
            "https://example.com/a", modulePixels: 4, quietZoneModules: 4,
            out int w1, out int h1, out int s1);
        byte[] second = QrAndBarcodeScanner.RenderQrBgra(
            "https://example.com/b", modulePixels: 4, quietZoneModules: 4,
            out int w2, out int h2, out int s2);

        int canvasW = w1 + w2;
        int canvasH = Math.Max(h1, h2);
        int canvasStride = canvasW * 4;
        var canvas = new byte[canvasStride * canvasH];
        for (int y = 0; y < h1; y++)
        {
            Array.Copy(first, y * s1, canvas, (y * canvasStride), s1);
        }

        for (int y = 0; y < h2; y++)
        {
            Array.Copy(second, y * s2, canvas, (y * canvasStride) + w1 * 4, s2);
        }

        var results = QrAndBarcodeScanner.ScanBgra(canvas, canvasW, canvasH, canvasStride);
        var urls = results.Select(r => r.Text).ToHashSet();
        Assert.IsTrue(urls.Contains("https://example.com/a"), $"first code missing, got: {string.Join("; ", results.Select(r => r.Text))}");
        Assert.IsTrue(urls.Contains("https://example.com/b"), $"second code missing, got: {string.Join("; ", results.Select(r => r.Text))}");
    }

    [TestMethod]
    public void TryNormalizeHttpUrlAcceptsOnlyHttpAndHttps()
    {
        Assert.IsTrue(QrAndBarcodeScanner.TryNormalizeHttpUrl("  https://github.com/Jotaro2025  ", out Uri httpsUri));
        Assert.AreEqual("https://github.com/Jotaro2025", httpsUri.AbsoluteUri);

        Assert.IsTrue(QrAndBarcodeScanner.TryNormalizeHttpUrl("http://example.org/test", out _));
        Assert.IsFalse(QrAndBarcodeScanner.TryNormalizeHttpUrl("javascript:alert(1)", out _));
        Assert.IsFalse(QrAndBarcodeScanner.TryNormalizeHttpUrl("plain text", out _));
    }

    [TestMethod]
    public void TryDecodeQrBitstream_RejectsOutOfRangeAlphanumericPair()
    {
        // Version 1 Alphanumeric: 4-bit mode (0010) + 9-bit count (2) + 11-bit value (2025..2047).
        // 2025 / 45 == 45 == AlphanumericTable.Length, which previously threw IndexOutOfRangeException.
        foreach (int invalidPair in new[] { 2025, 2047 })
        {
            byte[] codewords = PackBits(
                (0b0010, 4),
                (2, 9),
                (invalidPair, 11));

            bool ok = QrAndBarcodeScanner.TryDecodeQrBitstream(codewords, version: 1, out string text);
            Assert.IsFalse(ok, $"expected false for invalid alphanumeric value {invalidPair}");
            Assert.IsNull(text);
        }
    }

    [TestMethod]
    public void TryDecodeQrBitstream_RejectsOutOfRangeNumericValues()
    {
        // Version 1 Numeric: 4-bit mode (0001) + 10-bit count (3) + 10-bit value (1000..1023).
        byte[] codewords = PackBits(
            (0b0001, 4),
            (3, 10),
            (1000, 10));

        bool ok = QrAndBarcodeScanner.TryDecodeQrBitstream(codewords, version: 1, out string text);
        Assert.IsFalse(ok);
        Assert.IsNull(text);
    }

    [TestMethod]
    public void ScanCodesSafely_IsolatesUnexpectedScannerException()
    {
        var bmp = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0, 0, 0, 255 }, 4);
        bmp.Freeze();

        var results = OcrResultWindow.ScanCodesSafely(
            bmp,
            CancellationToken.None,
            (_, _) => throw new IndexOutOfRangeException("Index was outside the bounds of the array."));

        Assert.IsNotNull(results);
        Assert.AreEqual(0, results.Count);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            OcrResultWindow.ScanCodesSafely(
                bmp,
                cts.Token,
                (_, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    return Array.Empty<QrAndBarcodeScanner.ScanResult>();
                }));
    }

    private static byte[] PackBits(params (int Value, int Width)[] fields)
    {
        int totalBits = fields.Sum(f => f.Width);
        byte[] buf = new byte[(totalBits + 7) / 8];
        int bitPos = 0;
        foreach (var (value, width) in fields)
        {
            for (int i = width - 1; i >= 0; i--)
            {
                if (((value >> i) & 1) != 0)
                {
                    buf[bitPos >> 3] |= (byte)(1 << (7 - (bitPos & 7)));
                }

                bitPos++;
            }
        }

        return buf;
    }
}
