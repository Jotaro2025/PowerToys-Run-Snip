// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Sdcb.SimdPaddleOCR;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class SimdPaddleOcrServiceTests
{
    // Set when one integration recognition times out: the wedged call
    // still holds the service's process-wide gate, so every later
    // integration test would only queue behind it and burn its own
    // 3-minute ceiling before failing the same way. Report those as
    // inconclusive instead of cascading one hang into ~18 minutes of
    // identical timeouts (and an installer job repeating them).
    private static int _inferenceTimedOut;

    private static PaddleOcrDetectionBox Quad(float x1, float y1, float x2, float y2, float x3, float y3, float x4, float y4)
        => new(x1, y1, x2, y2, x3, y3, x4, y4, 1f);

    private static PaddleOcrLine Line(PaddleOcrDetectionBox box, string text, float score = 0f)
        => new()
        {
            Box = box,
            Text = text,
            RecognitionScore = score,
            ClassificationScore = 0f,
            ClassificationLabel = 0u,
            AppliedRotationDegrees = 0,
            EmittedCount = 0u,
        };

    private static PaddleOcrResult Result(params PaddleOcrLine[] lines)
        => new()
        {
            Lines = lines,
            DetectedCount = lines.Length,
            DetectorResizedWidth = 0,
            DetectorResizedHeight = 0,
        };

    // OCR may split a digit run with spaces/punctuation or emit full-width
    // digits on some machines; assertions compare the digit stream only.
    private static string DigitsOnly(string text)
        => string.Concat(text.Select(c => c switch
        {
            >= '0' and <= '9' => c,
            >= '\uFF10' and <= '\uFF19' => (char)('0' + (c - '\uFF10')),
            _ => '\0',
        }).Where(c => c != '\0'));

    private static string DigitsOnly(IEnumerable<OcrTextLine> lines)
        => DigitsOnly(string.Join(" ", lines.Select(l => l.Text)));

    private static int CountDigitSequence(string digits, string sequence)
    {
        int count = 0;
        for (int i = digits.IndexOf(sequence, StringComparison.Ordinal); i >= 0;
            i = digits.IndexOf(sequence, i + sequence.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    [TestMethod]
    public void ExtractLines_MapsQuadSortsByReadingOrder()
    {
        var result = Result(
            Line(Quad(200, 60, 300, 60, 300, 80, 200, 80), "second", 0.86f),
            Line(Quad(10, 10, 90, 10, 90, 40, 10, 40), "first", 0.97f));

        var lines = SimdPaddleOcrService.ExtractLines(result);

        Assert.HasCount(2, lines);
        Assert.AreEqual("first", lines[0].Text);
        Assert.AreEqual("second", lines[1].Text);
        Assert.AreEqual(new Rect(10, 10, 80, 30), lines[0].Box);
        Assert.AreEqual(0.97f, lines[0].Confidence, 0.0001f);

        // Corners keep the detector quad order (typically TL → TR → BR → BL).
        CollectionAssert.AreEqual(
            new[] { new Point(10, 10), new Point(90, 10), new Point(90, 40), new Point(10, 40) },
            lines[0].Corners.ToArray());
    }

    [TestMethod]
    public void ExtractLines_SkipsEmptyTextAndDegenerateBoxes()
    {
        var result = Result(
            Line(Quad(0, 0, 0, 0, 0, 0, 0, 0), "flat"),
            Line(Quad(0, 0, 100, 0, 100, 30, 0, 30), string.Empty),
            Line(Quad(0, 0, 100, 0, 100, 30, 0, 30), null),
            Line(Quad(5, 5, 60, 5, 60, 25, 5, 25), "kept"));

        var lines = SimdPaddleOcrService.ExtractLines(result);

        Assert.HasCount(1, lines);
        Assert.AreEqual("kept", lines[0].Text);
    }

    [TestMethod]
    public void ExtractLines_NormalizesScoresAboveOne()
    {
        // The library's compact ArgMax path reports mean pre-softmax activations
        // (regularly above 1); those are squashed into 0..1, in-range values pass through.
        var result = Result(
            Line(Quad(0, 0, 100, 0, 100, 30, 0, 30), "logit", 37.08f),
            Line(Quad(0, 40, 100, 40, 100, 70, 0, 70), "prob", 0.86f));

        var lines = SimdPaddleOcrService.ExtractLines(result);

        Assert.HasCount(2, lines);
        Assert.IsTrue(lines[0].Confidence is > 0.9f and <= 1f, $"{lines[0].Confidence}");
        Assert.AreEqual(0.86f, lines[1].Confidence, 0.0001f);
    }

    [TestMethod]
    public void ExtractLines_EmptyResultYieldsEmpty()
    {
        Assert.IsEmpty(SimdPaddleOcrService.ExtractLines(null));
        Assert.IsEmpty(SimdPaddleOcrService.ExtractLines(Result()));
    }

    [TestMethod]
    public void BuildOptions_MapsBackendToEveryStage()
    {
        var cpu = SimdPaddleOcrService.BuildOptions(OcrBackendKind.Cpu);
        Assert.AreEqual(OcrBackend.Cpu, cpu.Detector.Backend);
        Assert.AreEqual(OcrBackend.Cpu, cpu.Classifier.Backend);
        Assert.AreEqual(OcrBackend.Cpu, cpu.Recognizer.Backend);
        Assert.AreEqual(4096, cpu.Detector.LimitSideLength);

        var vulkan = SimdPaddleOcrService.BuildOptions(OcrBackendKind.Vulkan);
        Assert.AreEqual(OcrBackend.Vulkan, vulkan.Detector.Backend);
        Assert.AreEqual(OcrBackend.Vulkan, vulkan.Classifier.Backend);
        Assert.AreEqual(OcrBackend.Vulkan, vulkan.Recognizer.Backend);

        var auto = SimdPaddleOcrService.BuildOptions(OcrBackendKind.Auto);
        Assert.AreEqual(OcrBackend.Auto, auto.Detector.Backend);
        Assert.AreEqual(OcrBackend.Auto, auto.Classifier.Backend);
        Assert.AreEqual(OcrBackend.Auto, auto.Recognizer.Backend);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task RecognizeLines_ReadsRenderedDigits()
    {
        // Real PP-OCRv6 inference on a rendered digit run (tiny models are
        // embedded in the plugin output, so this runs fully offline).
        byte[] png = RenderOnStaThread();
        Assert.IsNotNull(PngReader.TryReadSize(png));

        var lines = await RecognizeWithTimeoutAsync(token => SimdPaddleOcrService.RecognizeLinesAsync(png, token));

        Assert.IsNotEmpty(lines, "expected at least one recognized line");
        string all = string.Join(" ", lines.Select(l => l.Text));
        StringAssert.Contains(DigitsOnly(lines), "1234", $"digits misread: {all}");
        string confidences = string.Join(", ", lines.Select(l => $"{l.Text}={l.Confidence}"));

        // A line may legitimately score 0 after normalization; only the
        // 0..1 range is invariant.
        Assert.IsTrue(lines.All(l => l.Confidence is >= 0f and <= 1f), $"unexpected confidence: {confidences}");

        // CTC boxes are best-effort per line; at least one line must carry them.
        Assert.IsTrue(lines.Any(l => l.CharBoxes is { Count: > 0 }), "expected CTC character boxes from PaddleOCR 3.0");
    }

    [TestMethod]
    [DataRow(0)] // legacy Auto
    [DataRow(1)] // legacy WeChat
    [DataRow(2)] // legacy Windows
    [TestCategory("Integration")]
    public async Task RecognizeForTranslateAsync_IgnoresLegacyEngineSetting(int legacyValue)
    {
        // PaddleOCR is the only engine: a not-yet-migrated legacy OcrEngine
        // value (cast to avoid naming the obsolete enum members) must not
        // reject image-translate OCR anymore.
        byte[] png = RenderOnStaThread();
        var settings = new SnipSettings { OcrEngine = (OcrEngineKind)legacyValue };

        var lines = await RecognizeWithTimeoutAsync(token => OcrService.RecognizeForTranslateAsync(null, png, settings, token));

        Assert.IsNotEmpty(lines, "expected at least one recognized line");
        StringAssert.Contains(
            DigitsOnly(lines),
            "1234",
            $"digits misread: {string.Join(" | ", lines.Select(l => l.Text))}");
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task RecognizeLines_FullScreenSmallTextStaysReadable()
    {
        // Full-screen snip (3440x1440) with 14px UI text: the detector's side
        // limit must not downscale this into mush (at the library default 960
        // the rows misread and split). The service raises it to 4096.
        byte[] png = RenderOnStaThreadTall(3440, 1440, 12, fontSize: 14);

        var lines = await RecognizeWithTimeoutAsync(token => SimdPaddleOcrService.RecognizeLinesAsync(png, token));

        Assert.IsTrue(lines.Count >= 10, $"expected ~12 rows, got {lines.Count}");

        // Count digit runs over the joined, digit-only stream so a row
        // split across lines (or spaced digits) still counts; allow two
        // of the twelve rows to misread on a loaded/slow machine.
        Assert.IsTrue(
            CountDigitSequence(DigitsOnly(lines), "1234") >= 10,
            $"rows misread: {string.Join(" | ", lines.Select(l => l.Text))}");
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task RecognizeLines_FromBitmapSkipsPngRoundTrip()
    {
        // The image-translate / text-extraction windows hand the bitmap straight
        // to PaddleOCR; this path must not depend on an encoded PNG.
        BitmapSource bitmap = RenderBitmapOnStaThread();

        var lines = await RecognizeWithTimeoutAsync(token => SimdPaddleOcrService.RecognizeLinesAsync(bitmap, OcrBackendKind.Cpu, token));

        Assert.IsNotEmpty(lines);
        StringAssert.Contains(
            DigitsOnly(lines),
            "1234",
            $"digits misread: {string.Join(" | ", lines.Select(l => l.Text))}");
    }

    // Real inference on a 2-core CI runner is slow but bounded; without a
    // ceiling a wedged native call hangs the whole test host until the job
    // timeout instead of failing this one test with a name attached. The
    // token is passed into the recognition (not just WaitAsync) so a
    // call still queued on the gate is cancelled rather than starting
    // inference after the test has already failed.
    private static async Task<IReadOnlyList<OcrTextLine>> RecognizeWithTimeoutAsync(
        Func<CancellationToken, Task<IReadOnlyList<OcrTextLine>>> recognition)
    {
        if (Volatile.Read(ref _inferenceTimedOut) != 0)
        {
            Assert.Inconclusive("an earlier OCR integration test timed out; the shared pipeline is wedged");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            return await recognition(timeout.Token).WaitAsync(TimeSpan.FromMinutes(3));
        }
        catch (TimeoutException)
        {
            Interlocked.Exchange(ref _inferenceTimedOut, 1);
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            Interlocked.Exchange(ref _inferenceTimedOut, 1);
            throw new TimeoutException("OCR recognition did not finish within 3 minutes");
        }
    }

    private static BitmapSource RenderBitmapOnStaThread()
        => RunOnStaThread(() => RenderTextBitmap(320, 80, [("Snip 1234", 40, 12, 18)]));

    private static byte[] RenderOnStaThreadTall(int width, int height, int rows, int fontSize = 28)
        => RunOnStaThread(() => PngEncoder.Encode(RenderTextBitmap(
            width,
            height,
            Enumerable.Range(0, rows)
                .Select(i => ($"Row {i:00} count 1234", fontSize, 16, 20 + (i * ((height - 40) / rows))))
                .ToArray())));

    private static byte[] RenderOnStaThread()
        => RunOnStaThread(() => PngEncoder.Encode(
            RenderTextBitmap(320, 80, [("Snip 1234", 40, 12, 18)])));

    private static BitmapSource RenderTextBitmap(
        int width,
        int height,
        (string Text, int FontSize, int X, int Y)[] lines)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            foreach (var (text, fontSize, x, y) in lines)
            {
                var formatted = new FormattedText(
                    text,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Arial"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                    fontSize,
                    Brushes.Black,
                    1.0);
                dc.DrawText(formatted, new Point(x, y));
            }
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static T RunOnStaThread<T>(Func<T> action)
    {
        T result = default;
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                // Capture instead of letting it escape the STA thread:
                // an unhandled exception there crashes the test host and
                // every other test in the run reports as not executed.
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        // Background: a Join timeout must fail the test, not keep the
        // test host alive on a wedged foreground STA thread.
        thread.IsBackground = true;
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(30)), "test thread did not finish within 30s");
        return failure != null ? throw failure : result;
    }
}
