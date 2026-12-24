// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Linq;

using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public sealed class FileNameTemplateTests
{
    private static readonly DateTime Now = new DateTime(2026, 12, 23, 8, 5, 9, 42);

    [TestMethod]
    public void ExpandAllPlaceholders()
    {
        Assert.AreEqual(
            "shot_20261223_080509_1920x1080_042",
            FileNameTemplate.Expand("shot_{date}_{time}_{width}x{height}_{ms}", Now, 1920, 1080));
        Assert.AreEqual(
            "20261223_080509",
            FileNameTemplate.Expand("{datetime}", Now, 1, 1));
        Assert.AreEqual(
            "img-7",
            FileNameTemplate.Expand("img-{seq}", Now, 1, 1, sequence: 7));
        Assert.AreEqual(
            "img-007",
            FileNameTemplate.Expand("img-{SEQ:000}", Now, 1, 1, sequence: 7));
    }

    [TestMethod]
    public void ExpandEmptyTemplateIsHistoricalName()
    {
        Assert.AreEqual("snapshot_20261223_080509_042", FileNameTemplate.Expand(null, Now, 10, 10));
        Assert.AreEqual("snapshot_20261223_080509_042", FileNameTemplate.Expand("  ", Now, 10, 10));
    }

    [TestMethod]
    public void ExpandSanitizesIllegalCharactersAndExtension()
    {
        // Path separators and Windows-invalid characters become underscores;
        // a typed image extension is stripped (the real one is appended).
        Assert.AreEqual(
            "a_b_c_d_e_f_g_h_i",
            FileNameTemplate.Expand(@"a/b\c:d*e?f""g<h>i.png", Now, 1, 1));
        Assert.AreEqual("name", FileNameTemplate.Expand("name.JPG", Now, 1, 1));
        Assert.AreEqual("trailing", FileNameTemplate.Expand("trailing...  ", Now, 1, 1));
    }

    [TestMethod]
    public void ExpandReservedAndDegenerateNames()
    {
        Assert.AreEqual("_CON", FileNameTemplate.Expand("CON", Now, 1, 1));
        Assert.AreEqual("_nul.txt", FileNameTemplate.Expand("nul.txt", Now, 1, 1));

        // A template that sanitizes to nothing falls back to the default.
        Assert.AreEqual("snapshot_20261223_080509_042", FileNameTemplate.Expand("...", Now, 1, 1));
    }

    [TestMethod]
    public void ExpandCapsLengthAndKeepsUnknownPlaceholders()
    {
        string expanded = FileNameTemplate.Expand(new string('a', 400), Now, 1, 1);
        Assert.AreEqual(FileNameTemplate.MaxBaseNameLength, expanded.Length);
        Assert.AreEqual("x{foo}y", FileNameTemplate.Expand("x{foo}y", Now, 1, 1));
    }

    [TestMethod]
    public void UsesSequenceDetection()
    {
        Assert.IsTrue(FileNameTemplate.UsesSequence("a_{seq}"));
        Assert.IsTrue(FileNameTemplate.UsesSequence("a_{SEQ:00}"));
        Assert.IsTrue(FileNameTemplate.UsesSequence("a_{seq:000000}"));
        Assert.IsFalse(FileNameTemplate.UsesSequence("a_{date}"));
        Assert.IsFalse(FileNameTemplate.UsesSequence(null));

        // Detection must agree with Expand: these stay literal there, so
        // they must not count as sequence placeholders here.
        Assert.IsFalse(FileNameTemplate.UsesSequence("a_{sequence}"));
        Assert.IsFalse(FileNameTemplate.UsesSequence("a_{seq:0000000}"));
        Assert.IsFalse(FileNameTemplate.UsesSequence("a_{seq:abc}"));
        Assert.IsFalse(FileNameTemplate.UsesSequence("a_{seq"));
        Assert.AreEqual("a_{sequence}", FileNameTemplate.Expand("a_{sequence}", Now, 1, 1));
    }

    [TestMethod]
    public void BuildUniquePathWithSequencePicksFirstFree()
    {
        string dir = Path.Combine(Path.GetTempPath(), "SnipTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "shot_1.png"), [1]);
            File.WriteAllBytes(Path.Combine(dir, "shot_2.png"), [1]);
            string path = ScreenshotFileSaver.BuildUniquePath(dir, "shot_{seq}", 800, 600);
            Assert.AreEqual(Path.Combine(dir, "shot_3.png"), path);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public void BuildUniquePathWithoutSequenceSuffixesOnCollision()
    {
        string dir = Path.Combine(Path.GetTempPath(), "SnipTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "fixed_800x600.png"), [1]);
            string path = ScreenshotFileSaver.BuildUniquePath(dir, "fixed_{width}x{height}", 800, 600);
            Assert.AreEqual(Path.Combine(dir, "fixed_800x600_1.png"), path);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public void FormatMappingIncludesWebP()
    {
        Assert.AreEqual(ImageFileFormat.WebP, PngEncoder.FormatFromPath(@"C:\a\b.WEBP"));
        Assert.AreEqual(ImageFileFormat.Jpeg, PngEncoder.FormatFromPath("a.jpeg"));
        Assert.AreEqual(ImageFileFormat.Png, PngEncoder.FormatFromPath("a.unknown"));
        Assert.AreEqual(".webp", PngEncoder.ExtensionFor(ImageFileFormat.WebP));
        Assert.AreEqual(ImageFileFormat.Tiff, PngEncoder.FormatFromPath("a.tif"));
        Assert.AreEqual(ImageFileFormat.Tiff, PngEncoder.FormatFromPath("a.TIFF"));
        Assert.AreEqual(ImageFileFormat.Gif, PngEncoder.FormatFromPath("a.gif"));
        Assert.AreEqual(".tiff", PngEncoder.ExtensionFor(ImageFileFormat.Tiff));
        Assert.AreEqual(".gif", PngEncoder.ExtensionFor(ImageFileFormat.Gif));
        Assert.AreEqual(1, PngEncoder.ClampJpegQuality(0));
        Assert.AreEqual(100, PngEncoder.ClampJpegQuality(250));
        Assert.AreEqual(92, PngEncoder.ClampJpegQuality(92));
    }

    [TestMethod]
    public void ExpandClampsNegativeDimensionsAndFormatsSequenceBounds()
    {
        // Negative dimensions clamp to zero instead of leaking a '-' into
        // the name; zero is a legitimate (if degenerate) size.
        Assert.AreEqual("0x0", FileNameTemplate.Expand("{width}x{height}", Now, -5, 0));
        Assert.AreEqual("0x0", FileNameTemplate.Expand("{width}x{height}", Now, 0, -1));

        // Sequence 0, values wider than the pad width, and the widest
        // supported pad (6 zeros) all format without truncation.
        Assert.AreEqual("img-0", FileNameTemplate.Expand("img-{seq}", Now, 1, 1, sequence: 0));
        Assert.AreEqual("img-000", FileNameTemplate.Expand("img-{seq:000}", Now, 1, 1, sequence: 0));
        Assert.AreEqual("img-1234", FileNameTemplate.Expand("img-{seq:00}", Now, 1, 1, sequence: 1234));
        Assert.AreEqual("img-7", FileNameTemplate.Expand("img-{seq:0}", Now, 1, 1, sequence: 7));
        Assert.AreEqual("img-000007", FileNameTemplate.Expand("img-{seq:000000}", Now, 1, 1, sequence: 7));

        // Seven zeros exceed the grammar: the placeholder stays literal,
        // in lockstep with UsesSequence, and SanitizeBaseName replaces ':' with '_'.
        Assert.AreEqual("img-{seq_0000000}", FileNameTemplate.Expand("img-{seq:0000000}", Now, 1, 1, sequence: 7));
    }

    [TestMethod]
    public void ExpandRepeatedAdjacentAndMixedCasePlaceholders()
    {
        Assert.AreEqual(
            "2026122320261223042",
            FileNameTemplate.Expand("{DATE}{date}{Ms}", Now, 1, 1));
        Assert.AreEqual("19201080", FileNameTemplate.Expand("{width}{height}", Now, 1920, 1080));
        Assert.AreEqual(
            "shot_1_shot_1",
            FileNameTemplate.Expand("  shot_{seq}_shot_{seq}  ", Now, 1, 1));
    }

    [TestMethod]
    public void ExpandMidnightAndMillisecondPadding()
    {
        var midnight = new DateTime(2026, 1, 2, 0, 0, 0, 5);
        Assert.AreEqual(
            "20260102_000000_005",
            FileNameTemplate.Expand("{datetime}_{ms}", midnight, 1, 1));
        var lastMs = new DateTime(2026, 12, 31, 23, 59, 59, 999);
        Assert.AreEqual(
            "20261231_235959_999",
            FileNameTemplate.Expand("{datetime}_{ms}", lastMs, 1, 1));
    }

    [TestMethod]
    public void UsesSequenceDegenerateTemplates()
    {
        Assert.IsFalse(FileNameTemplate.UsesSequence(string.Empty));
        Assert.IsFalse(FileNameTemplate.UsesSequence("   "));
        Assert.IsTrue(FileNameTemplate.UsesSequence("{seq:0}"));
        Assert.IsTrue(FileNameTemplate.UsesSequence("x{seq}y{seq:000}z"));
        Assert.IsFalse(FileNameTemplate.UsesSequence("{seq:}"));
        Assert.IsFalse(FileNameTemplate.UsesSequence("{seq:00 }"));
    }

    [TestMethod]
    public void SanitizeBaseNameBoundaries()
    {
        Assert.AreEqual(string.Empty, FileNameTemplate.SanitizeBaseName(null));
        Assert.AreEqual(string.Empty, FileNameTemplate.SanitizeBaseName("   "));
        Assert.AreEqual(string.Empty, FileNameTemplate.SanitizeBaseName("..."));

        // Interior control characters become underscores.
        Assert.AreEqual("a_b_c", FileNameTemplate.SanitizeBaseName("a\tb\nc"));

        // Only one trailing known extension is stripped.
        Assert.AreEqual("name.png", FileNameTemplate.SanitizeBaseName("name.png.png"));
        Assert.AreEqual("name.txt", FileNameTemplate.SanitizeBaseName("name.txt"));
        Assert.AreEqual("shot", FileNameTemplate.SanitizeBaseName("shot.tiff"));
        Assert.AreEqual("shot", FileNameTemplate.SanitizeBaseName("shot.TIF"));

        // Reserved names: exact head match only, case-insensitive, and a
        // trailing dot does not dodge the check.
        Assert.AreEqual("_CON", FileNameTemplate.SanitizeBaseName("CON."));
        Assert.AreEqual("_con.txt", FileNameTemplate.SanitizeBaseName("con.txt"));
        Assert.AreEqual("_LPT9", FileNameTemplate.SanitizeBaseName("LPT9"));
        Assert.AreEqual("COM0", FileNameTemplate.SanitizeBaseName("COM0"));
        Assert.AreEqual("COM10", FileNameTemplate.SanitizeBaseName("COM10"));
        Assert.AreEqual("auxiliary", FileNameTemplate.SanitizeBaseName("auxiliary"));
        Assert.AreEqual("console", FileNameTemplate.SanitizeBaseName("console"));

        // Exactly at the cap is untouched; a dot landing on the cap
        // boundary is trimmed after truncation.
        string exact = new string('a', FileNameTemplate.MaxBaseNameLength);
        Assert.AreEqual(exact, FileNameTemplate.SanitizeBaseName(exact));
        string dotted = FileNameTemplate.SanitizeBaseName(
            new string('a', FileNameTemplate.MaxBaseNameLength - 1) + ".bbb");
        Assert.AreEqual(FileNameTemplate.MaxBaseNameLength - 1, dotted.Length);
        Assert.IsTrue(dotted.All(c => c == 'a'));
    }

    [TestMethod]
    public void SanitizeBaseNameAdversarialBoundaries()
    {
        // Reserved name exactly at the cap: the "_" prefix stays within it.
        string reserved = FileNameTemplate.SanitizeBaseName(
            "CON." + new string('a', FileNameTemplate.MaxBaseNameLength - 4));
        Assert.IsTrue(reserved.Length <= FileNameTemplate.MaxBaseNameLength);
        Assert.IsTrue(reserved.StartsWith("_CON", StringComparison.Ordinal));

        // Extension-only template has no base name: Expand falls back to
        // the historical default instead of ".png.png".
        Assert.AreEqual(string.Empty, FileNameTemplate.SanitizeBaseName(".png"));
        string expanded = FileNameTemplate.Expand(".png", new DateTime(2026, 12, 23, 1, 2, 3, 4), 1, 1);
        Assert.IsTrue(expanded.StartsWith("snapshot_", StringComparison.Ordinal));

        // Truncation never splits a surrogate pair.
        string emoji = FileNameTemplate.SanitizeBaseName(
            new string('a', FileNameTemplate.MaxBaseNameLength - 1) + "😀bbb");
        Assert.IsTrue(emoji.Length <= FileNameTemplate.MaxBaseNameLength);
        Assert.IsFalse(char.IsHighSurrogate(emoji[^1]), "no lone high surrogate at the cap");
    }
}
