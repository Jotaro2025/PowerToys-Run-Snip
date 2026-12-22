// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Windows;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public sealed class SelectionGeometryTests
{
    private static readonly Rect Bounds = new Rect(0, 0, 1920, 1080);

    private static void AssertRect(Rect expected, Rect actual, double delta = 0.001)
    {
        Assert.AreEqual(expected.X, actual.X, delta, "X");
        Assert.AreEqual(expected.Y, actual.Y, delta, "Y");
        Assert.AreEqual(expected.Width, actual.Width, delta, "Width");
        Assert.AreEqual(expected.Height, actual.Height, delta, "Height");
    }

    [TestMethod]
    public void CycleOrderIsFree1694311()
    {
        Assert.AreEqual(AspectRatioMode.SixteenNine, SelectionGeometry.Next(AspectRatioMode.Free));
        Assert.AreEqual(AspectRatioMode.FourThree, SelectionGeometry.Next(AspectRatioMode.SixteenNine));
        Assert.AreEqual(AspectRatioMode.Square, SelectionGeometry.Next(AspectRatioMode.FourThree));
        Assert.AreEqual(AspectRatioMode.Free, SelectionGeometry.Next(AspectRatioMode.Square));
    }

    [TestMethod]
    public void FreeDragMatchesHistoricalNormalize()
    {
        // Reverse drag, unclamped even outside bounds (historical behavior).
        AssertRect(
            new Rect(-50, 20, 150, 80),
            SelectionGeometry.ConstrainDrag(new Point(100, 100), new Point(-50, 20), AspectRatioMode.Free, Bounds));
    }

    [TestMethod]
    public void LockedDragFitsInsideDragBox()
    {
        // 320x320 drag box at 16:9 -> 320x180 anchored at the start corner.
        AssertRect(
            new Rect(100, 100, 320, 180),
            SelectionGeometry.ConstrainDrag(
                new Point(100, 100), new Point(420, 420), AspectRatioMode.SixteenNine, Bounds));

        // Height-limited: 160 wide box, 90 tall drag -> 160x90.
        AssertRect(
            new Rect(100, 100, 160, 90),
            SelectionGeometry.ConstrainDrag(
                new Point(100, 100), new Point(260, 190), AspectRatioMode.SixteenNine, Bounds));
    }

    [TestMethod]
    public void LockedDragSupportsAllQuadrants()
    {
        var anchor = new Point(500, 500);
        AssertRect(
            new Rect(500, 500, 200, 200),
            SelectionGeometry.ConstrainDrag(anchor, new Point(700, 900), AspectRatioMode.Square, Bounds));
        AssertRect(
            new Rect(300, 500, 200, 200),
            SelectionGeometry.ConstrainDrag(anchor, new Point(100, 900), AspectRatioMode.Square, Bounds));
        AssertRect(
            new Rect(500, 300, 200, 200),
            SelectionGeometry.ConstrainDrag(anchor, new Point(900, 300), AspectRatioMode.Square, Bounds));
        AssertRect(
            new Rect(300, 300, 200, 200),
            SelectionGeometry.ConstrainDrag(anchor, new Point(300, 100), AspectRatioMode.Square, Bounds));
    }

    [TestMethod]
    public void LockedDragClampsToBounds()
    {
        // Anchor near the right edge: width capped by remaining space.
        AssertRect(
            new Rect(1800, 100, 120, 90),
            SelectionGeometry.ConstrainDrag(
                new Point(1800, 100), new Point(2400, 700), AspectRatioMode.FourThree, Bounds));

        // Anchor outside bounds (image-edit clamp) is pulled inside first.
        var image = new Rect(100, 100, 400, 300);
        var rect = SelectionGeometry.ConstrainDrag(
            new Point(0, 0), new Point(500, 400), AspectRatioMode.Square, image);
        Assert.IsTrue(image.Contains(rect.TopLeft) && image.Contains(rect.BottomRight));
        Assert.AreEqual(rect.Width, rect.Height, 0.001);
    }

    [TestMethod]
    public void LockedCornerResizeAnchorsOppositeCorner()
    {
        var start = new Rect(100, 100, 320, 180);
        AssertRect(
            new Rect(100, 100, 160, 90),
            SelectionGeometry.Resize(
                start, SelectionResizeHandle.BottomRight, -160, -400, AspectRatioMode.SixteenNine, Bounds));

        // Dragging the corner across the anchor flips, like free mode.
        AssertRect(
            new Rect(20, 55, 80, 45),
            SelectionGeometry.Resize(
                start, SelectionResizeHandle.BottomRight, -480, -270, AspectRatioMode.SixteenNine, Bounds));
    }

    [TestMethod]
    public void LockedEdgeResizeKeepsPerpendicularCenter()
    {
        var start = new Rect(100, 100, 320, 180);

        // Right edge +160 -> 480x270, left edge fixed, vertical center kept.
        AssertRect(
            new Rect(100, 55, 480, 270),
            SelectionGeometry.Resize(
                start, SelectionResizeHandle.Right, 160, 0, AspectRatioMode.SixteenNine, Bounds));

        // Bottom edge to height 90 -> 160 wide, horizontal center kept.
        AssertRect(
            new Rect(180, 100, 160, 90),
            SelectionGeometry.Resize(
                start, SelectionResizeHandle.Bottom, 0, -90, AspectRatioMode.SixteenNine, Bounds));
    }

    [TestMethod]
    public void LockedEdgeResizeFitsBounds()
    {
        var start = new Rect(1600, 900, 320, 180);
        var rect = SelectionGeometry.Resize(
            start, SelectionResizeHandle.Right, 800, 0, AspectRatioMode.SixteenNine, Bounds);
        Assert.IsTrue(rect.Right <= Bounds.Right + 0.001);
        Assert.IsTrue(rect.Bottom <= Bounds.Bottom + 0.001);
        Assert.AreEqual(16.0 / 9.0, rect.Width / rect.Height, 0.001);
    }

    [TestMethod]
    public void FreeResizeMatchesHistoricalApplyHandle()
    {
        var start = new Rect(100, 100, 200, 100);
        AssertRect(
            new Rect(90, 80, 210, 120),
            SelectionGeometry.Resize(
                start, SelectionResizeHandle.TopLeft, -10, -20, AspectRatioMode.Free, Bounds));

        // Flip across the opposite edge, minimum 1px.
        AssertRect(
            new Rect(300, 100, 50, 100),
            SelectionGeometry.Resize(
                start, SelectionResizeHandle.Left, 250, 0, AspectRatioMode.Free, Bounds));
    }

    [TestMethod]
    public void AdjustExistingShrinksAroundCenter()
    {
        AssertRect(
            new Rect(100, 110, 320, 180),
            SelectionGeometry.AdjustExisting(new Rect(100, 100, 320, 200), AspectRatioMode.SixteenNine, Bounds));
        AssertRect(
            new Rect(150, 100, 200, 200),
            SelectionGeometry.AdjustExisting(new Rect(100, 100, 300, 200), AspectRatioMode.Square, Bounds));

        var free = new Rect(100, 100, 300, 200);
        AssertRect(free, SelectionGeometry.AdjustExisting(free, AspectRatioMode.Free, Bounds));
    }
}
