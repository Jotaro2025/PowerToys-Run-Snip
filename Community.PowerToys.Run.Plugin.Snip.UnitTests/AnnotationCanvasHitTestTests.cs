// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading;
using System.Windows;
using System.Windows.Media;

using Community.PowerToys.Run.Plugin.Snip.UI;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class AnnotationCanvasHitTestTests
{
    [TestMethod]
    public void EmptyCanvasCoversItsWholeSurfaceForHitTesting()
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var canvas = new AnnotationCanvas
                {
                    Width = 400,
                    Height = 300,
                    IsHitTestVisible = true,
                    Visibility = Visibility.Visible,
                };

                canvas.Measure(new Size(400, 300));
                canvas.Arrange(new Rect(0, 0, 400, 300));

                // A custom FrameworkElement is only hit-testable where it draws.
                // Without the transparent full-surface rectangle the first press
                // inside the selection fell through to the input catcher and no
                // rectangle/ellipse/pen annotation could ever start.
                var hit = VisualTreeHelper.HitTest(canvas, new Point(200, 150));
                Assert.IsNotNull(hit, "empty annotation canvas must be hit-testable");
                Assert.AreSame(canvas, hit.VisualHit);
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

    [TestMethod]
    public void InlineTextBoxUsesThreadLocalStyleWithOverridesDefaultStyle()
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var parent = new System.Windows.Controls.Canvas { Width = 400, Height = 300 };
                var canvas = new AnnotationCanvas
                {
                    Width = 400,
                    Height = 300,
                };
                parent.Children.Add(canvas);
                parent.Measure(new Size(400, 300));
                parent.Arrange(new Rect(0, 0, 400, 300));

                // Pin the exact signature: BeginInlineText gained the
                // existingIndex parameter in round 6, and invoking the
                // by-name lookup with the old 2-argument list threw
                // TargetParameterCountException (a deterministic CI red
                // that compilation cannot catch through reflection).
                var method = typeof(AnnotationCanvas).GetMethod(
                    "BeginInlineText",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                    binder: null,
                    types: [typeof(Point), typeof(string), typeof(int)],
                    modifiers: null);
                Assert.IsNotNull(method);
                method.Invoke(canvas, [new Point(40, 40), null, -1]);

                Assert.AreEqual(2, parent.Children.Count);
                var tb = parent.Children[1] as System.Windows.Controls.TextBox;
                Assert.IsNotNull(tb);
                Assert.IsTrue(tb.OverridesDefaultStyle);
                Assert.IsNotNull(tb.Style);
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
