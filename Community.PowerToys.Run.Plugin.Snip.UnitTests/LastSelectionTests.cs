// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Windows;

using Community.PowerToys.Run.Plugin.Snip.Core;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public sealed class LastSelectionTests
{
    private static ScreenInfo Monitor(string name, double x, double y, double w, double h, double dpi = 1.0, bool primary = false)
        => new ScreenInfo(
            IntPtr.Zero,
            name,
            new Rect(x, y, w, h),
            new Rect(x, y, w, h),
            dpi,
            primary);

    private static LastSelection Stored(
        int x = 100,
        int y = 100,
        int w = 800,
        int h = 450,
        string device = @"\\.\DISPLAY1",
        int mx = 0,
        int my = 0,
        int mw = 1920,
        int mh = 1080,
        double dpi = 1.0)
        => new LastSelection(new Int32Rect(x, y, w, h), device, new Int32Rect(mx, my, mw, mh), dpi);

    [TestMethod]
    public void EncodeDecodeRoundTrips()
    {
        var stored = Stored(x: -1700, mx: -1920, dpi: 1.5);
        Assert.IsTrue(LastSelectionResolver.TryDecode(
            LastSelectionResolver.Encode(stored), out var decoded));
        Assert.AreEqual(stored, decoded);
    }

    [TestMethod]
    public void DecodeRejectsEmptyLegacyAndCorrupt()
    {
        Assert.IsFalse(LastSelectionResolver.TryDecode(null, out _));
        Assert.IsFalse(LastSelectionResolver.TryDecode(string.Empty, out _));
        Assert.IsFalse(LastSelectionResolver.TryDecode("100,100,800,450", out _));
        Assert.IsFalse(LastSelectionResolver.TryDecode("v1|100|100|4|450|0|0|1920|1080|1|DISPLAY1", out _));
        Assert.IsFalse(LastSelectionResolver.TryDecode("v1|a|100|800|450|0|0|1920|1080|1|DISPLAY1", out _));
        Assert.IsFalse(LastSelectionResolver.TryDecode("v2|100|100|800|450|0|0|1920|1080|1|DISPLAY1", out _));
    }

    [TestMethod]
    public void ResolveSameMonitorIsExactEvenWhenDpiChanged()
    {
        var monitors = new[] { Monitor(@"\\.\DISPLAY1", 0, 0, 1920, 1080, dpi: 1.5, primary: true) };
        var rect = LastSelectionResolver.Resolve(Stored(dpi: 1.0), monitors, out var resolution);
        Assert.AreEqual(LastSelectionResolution.Exact, resolution);
        Assert.AreEqual(new Int32Rect(100, 100, 800, 450), rect);
    }

    [TestMethod]
    public void ResolveResolutionChangeScalesProportionally()
    {
        // Monitor went 1920x1080 -> 3840x2160 and moved right of primary.
        var monitors = new[]
        {
            Monitor(@"\\.\DISPLAY2", 0, 0, 1920, 1080, primary: true),
            Monitor(@"\\.\DISPLAY1", 1920, 0, 3840, 2160, dpi: 2.0),
        };
        var rect = LastSelectionResolver.Resolve(Stored(), monitors, out var resolution);
        Assert.AreEqual(LastSelectionResolution.ScaledToMonitor, resolution);
        Assert.AreEqual(new Int32Rect(2120, 200, 1600, 900), rect);
    }

    [TestMethod]
    public void ResolveRemovedMonitorClampsIntoPrimary()
    {
        var monitors = new[] { Monitor(@"\\.\DISPLAY2", 0, 0, 1920, 1080, primary: true) };
        var stored = Stored(x: 2100, y: 100, device: @"\\.\DISPLAY1", mx: 1920);
        var rect = LastSelectionResolver.Resolve(stored, monitors, out var resolution);
        Assert.AreEqual(LastSelectionResolution.ClampedToDesktop, resolution);

        // Size preserved, shifted fully inside the primary monitor.
        Assert.AreEqual(new Int32Rect(1120, 100, 800, 450), rect);
    }

    [TestMethod]
    public void ResolveRemovedMonitorShrinksOversizedSelection()
    {
        var monitors = new[] { Monitor(@"\\.\DISPLAY2", 0, 0, 1280, 720, primary: true) };
        var stored = Stored(x: 2000, y: 0, w: 1920, h: 1080, device: @"\\.\DISPLAY1", mx: 1920, mw: 1920, mh: 1080);
        var rect = LastSelectionResolver.Resolve(stored, monitors, out var resolution);
        Assert.AreEqual(LastSelectionResolution.ClampedToDesktop, resolution);
        Assert.AreEqual(new Int32Rect(0, 0, 1280, 720), rect);
    }

    [TestMethod]
    public void ResolveSpanningSelectionIntersectsRemainingDesktop()
    {
        // Selection spanned DISPLAY1+DISPLAY2; DISPLAY2 was unplugged but the
        // anchor monitor is unchanged, so the on-desktop part is kept.
        var monitors = new[] { Monitor(@"\\.\DISPLAY1", 0, 0, 1920, 1080, primary: true) };
        var stored = Stored(x: 1600, y: 100, w: 800, h: 450);
        var rect = LastSelectionResolver.Resolve(stored, monitors, out var resolution);
        Assert.AreEqual(LastSelectionResolution.ClampedToDesktop, resolution);
        Assert.AreEqual(new Int32Rect(1600, 100, 320, 450), rect);
    }

    [TestMethod]
    public void ResolveUnavailableWithoutSelectionOrMonitors()
    {
        var monitors = new[] { Monitor(@"\\.\DISPLAY1", 0, 0, 1920, 1080, primary: true) };
        Assert.IsNull(LastSelectionResolver.Resolve(null, monitors, out var resolution));
        Assert.AreEqual(LastSelectionResolution.Unavailable, resolution);
        Assert.IsNull(LastSelectionResolver.Resolve(Stored(), [], out resolution));
        Assert.AreEqual(LastSelectionResolution.Unavailable, resolution);
    }
}
