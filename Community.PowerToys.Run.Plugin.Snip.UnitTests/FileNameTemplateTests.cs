// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;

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
        Assert.IsFalse(FileNameTemplate.UsesSequence("a_{date}"));
        Assert.IsFalse(FileNameTemplate.UsesSequence(null));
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
        Assert.AreEqual(1, PngEncoder.ClampJpegQuality(0));
        Assert.AreEqual(100, PngEncoder.ClampJpegQuality(250));
        Assert.AreEqual(92, PngEncoder.ClampJpegQuality(92));
    }

    [TestMethod]
    public void WebPMagicCheck()
    {
        byte[] webp = [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P'];
        Assert.IsTrue(WicWebPEncoder.IsWebP(webp));
        Assert.IsFalse(WicWebPEncoder.IsWebP([0x89, (byte)'P', (byte)'N', (byte)'G', 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.IsFalse(WicWebPEncoder.IsWebP([]));
    }
}
