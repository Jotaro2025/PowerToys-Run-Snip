// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

using Community.PowerToys.Run.Plugin.Snip.Core;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class ScrollCaptureControllerTests
{
    [TestMethod]
    public void IsPointInside_HalfOpenEdges()
    {
        var rect = new Int32Rect(100, 50, 20, 10);
        Assert.IsTrue(ScrollCaptureController.IsPointInside(rect, 100, 50));
        Assert.IsTrue(ScrollCaptureController.IsPointInside(rect, 119, 59));
        Assert.IsFalse(ScrollCaptureController.IsPointInside(rect, 120, 55));
        Assert.IsFalse(ScrollCaptureController.IsPointInside(rect, 110, 60));
        Assert.IsFalse(ScrollCaptureController.IsPointInside(rect, 99, 55));
    }

    [TestMethod]
    public void IsPointInside_EmptyRectIsNeverInside()
    {
        Assert.IsFalse(ScrollCaptureController.IsPointInside(new Int32Rect(0, 0, 0, 10), 0, 0));
    }

    [TestMethod]
    public void OrderTilesForStitch_DownKeepsOrder()
    {
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, ScrollCaptureController.OrderTilesForStitch(new[] { 1, 2, 3 }, scrollUp: false));
    }

    [TestMethod]
    public void OrderTilesForStitch_UpReverses()
    {
        CollectionAssert.AreEqual(new[] { 3, 2, 1 }, ScrollCaptureController.OrderTilesForStitch(new[] { 1, 2, 3 }, scrollUp: true));
    }

    [TestMethod]
    public void ShouldCountDuplicateTowardAutoStop_RequiresSuccessfulWheel()
    {
        Assert.IsFalse(ScrollCaptureController.ShouldCountDuplicateTowardAutoStop(lastWheelSucceeded: false, successfulWheelCount: 0));
        Assert.IsFalse(ScrollCaptureController.ShouldCountDuplicateTowardAutoStop(lastWheelSucceeded: false, successfulWheelCount: 3));
        Assert.IsFalse(ScrollCaptureController.ShouldCountDuplicateTowardAutoStop(lastWheelSucceeded: true, successfulWheelCount: 0));
        Assert.IsFalse(ScrollCaptureController.ShouldCountDuplicateTowardAutoStop(lastWheelSucceeded: true, successfulWheelCount: 1));
        Assert.IsFalse(ScrollCaptureController.ShouldCountDuplicateTowardAutoStop(
            lastWheelSucceeded: true,
            successfulWheelCount: ScrollCaptureController.MinSuccessfulWheelsBeforeDuplicateStop - 1));
        Assert.IsTrue(ScrollCaptureController.ShouldCountDuplicateTowardAutoStop(
            lastWheelSucceeded: true,
            successfulWheelCount: ScrollCaptureController.MinSuccessfulWheelsBeforeDuplicateStop));
    }

    [TestMethod]
    public void DuplicateStopThresholds_AreSoftenedForChromiumSettle()
    {
#pragma warning disable MSTEST0032
        Assert.IsTrue(ScrollCaptureController.ConsecutiveDuplicateStopThreshold >= 4);
        Assert.IsTrue(ScrollCaptureController.MinSuccessfulWheelsBeforeDuplicateStop >= 5);
        Assert.IsTrue(ScrollCaptureController.EarlyTileExtraSettleMs >= 250);
        Assert.IsTrue(Win32CaptureService.ScrollPointerSettleMs >= 80);
#pragma warning restore MSTEST0032
    }

    [TestMethod]
    public void SendInputStructSize_MatchesWin32Layout()
    {
        Assert.AreEqual(Win32CaptureService.ExpectedSendInputStructSize, Win32.InputSize);
        Assert.AreEqual(Win32.InputSize, System.Runtime.InteropServices.Marshal.SizeOf<Win32.INPUT>());
    }

    [TestMethod]
    public void CreateMouseInput_PacksWheelAndClickFlags()
    {
        var wheel = Win32CaptureService.CreateMouseInput(Win32.MouseEventFWheel, Win32CaptureService.PackSendInputWheelData(-120));
        Assert.AreEqual(Win32.InputMouse, wheel.Type);
        Assert.AreEqual(Win32.MouseEventFWheel, wheel.U.Mi.DwFlags);
        Assert.AreEqual(unchecked((uint)(-120)), wheel.U.Mi.MouseData);

        var down = Win32CaptureService.CreateMouseInput(Win32.MouseEventFLeftDown);
        Assert.AreEqual(Win32.MouseEventFLeftDown, down.U.Mi.DwFlags);
        Assert.AreEqual(0u, down.U.Mi.MouseData);
    }

    [TestMethod]
    public void IsOwnedByOverlay_ZeroHandlesAreNotOwned()
    {
        Assert.IsFalse(Win32CaptureService.IsOwnedByOverlay(IntPtr.Zero, IntPtr.Zero));
        Assert.IsFalse(Win32CaptureService.IsOwnedByOverlay(new IntPtr(1), IntPtr.Zero));
        Assert.IsFalse(Win32CaptureService.IsOwnedByOverlay(IntPtr.Zero, new IntPtr(1)));
    }

    [TestMethod]
    public void IsOwnedByOverlay_SameHandleIsOwned()
    {
        var hwnd = new IntPtr(0x1234);
        Assert.IsTrue(Win32CaptureService.IsOwnedByOverlay(hwnd, hwnd));
    }

    [TestMethod]
    public void PackWheelWParam_PlacesDeltaInHighWord()
    {
        Assert.AreEqual(unchecked((IntPtr)(((-120) << 16) & 0xFFFFFFFF)), Win32CaptureService.PackWheelWParam(-120));
        Assert.AreEqual(unchecked((IntPtr)((120 << 16) & 0xFFFFFFFF)), Win32CaptureService.PackWheelWParam(120));
        Assert.AreEqual(unchecked((IntPtr)(((-240) << 16) & 0xFFFFFFFF)), Win32CaptureService.PackWheelWParam(-240));
    }

    [TestMethod]
    public void PackWheelLParam_PacksScreenCoords()
    {
        // x=100, y=200 → low word 100, high word 200
        Assert.AreEqual(unchecked((IntPtr)((uint)((200 << 16) | 100))), Win32CaptureService.PackWheelLParam(100, 200));
        Assert.AreEqual(unchecked((IntPtr)0u), Win32CaptureService.PackWheelLParam(0, 0));
    }

    [TestMethod]
    public void PackSendInputWheelData_PreservesSignedDeltaAsUInt()
    {
        Assert.AreEqual(unchecked((uint)(-120)), Win32CaptureService.PackSendInputWheelData(-120));
        Assert.AreEqual(120u, Win32CaptureService.PackSendInputWheelData(120));
        Assert.AreEqual(0u, Win32CaptureService.PackSendInputWheelData(0));
    }

    [TestMethod]
    public void TrySendWheelAt_ZeroDeltaReturnsFalse()
    {
        Assert.IsFalse(Win32CaptureService.TrySendWheelAt(0, 0, 0));
    }

    [TestMethod]
    public void IsOverlayCoveringPoint_ZeroOverlayNeverCovers()
    {
        var pt = new Win32.POINT { X = 0, Y = 0 };
        Assert.IsFalse(Win32CaptureService.IsOverlayCoveringPoint(pt, IntPtr.Zero));
    }

    [TestMethod]
    public void TryActivateScrollTarget_ZeroHandleReturnsFalse()
    {
        Assert.IsFalse(Win32CaptureService.TryActivateScrollTarget(IntPtr.Zero));
    }

    [TestMethod]
    public void TemporaryHideOverlayWindow_ZeroHandleIsNoOp()
    {
        using var scope = Win32CaptureService.TemporaryHideOverlayWindow(IntPtr.Zero);
        Assert.IsNotNull(scope);
    }

    [TestMethod]
    public void PostWheelNudge_ZeroTargetIsNoOp()
    {
        Win32CaptureService.PostWheelNudge(IntPtr.Zero, 10, 20, -120);
    }

    [TestMethod]
    public void ShowWindowConstants_MatchUser32()
    {
        Assert.AreEqual(0, Win32.SwHide);
        Assert.AreEqual(4, Win32.SwShowNoActivate);
        Assert.AreEqual(1u, Win32.GaParent);
        Assert.AreEqual(2u, Win32.GaRoot);
        Assert.AreEqual(unchecked((IntPtr)(-1)), Win32.HwndTopmost);
    }

    [TestMethod]
    public void StopGuard_IsKeyDown_DoesNotThrowForEscape()
    {
        // Smoke: P/Invoke shape; on Linux the call may return 0.
        _ = ScrollCaptureStopGuard.IsKeyDown(Win32.VkEscape);
        _ = ScrollCaptureStopGuard.IsKeyDown(Win32.VkSpace);
        Assert.AreEqual(0x1B, Win32.VkEscape);
        Assert.AreEqual(0x20, Win32.VkSpace);
        Assert.AreEqual(0x0312, Win32.WmHotkey);
    }

    [TestMethod]
    public void SessionOverlayHide_ApisExistOnCaptureService()
    {
        Win32CaptureService.BeginScrollSessionOverlayHide(IntPtr.Zero);
        Win32CaptureService.EndScrollSessionOverlayHide(IntPtr.Zero);
        using var scope = Win32CaptureService.TemporaryHideOverlayWindow(IntPtr.Zero);
        Assert.IsNotNull(scope);
    }

    [TestMethod]
    public void ShouldKeepFrozenScrollPreview_OnlyWhenWindowCapturePreferred()
    {
        // #100 keeps overlay visible; blanking the frozen preview leaves a white/blank hole.
        Assert.IsTrue(ScrollCaptureController.ShouldKeepFrozenScrollPreview(preferWindowCapture: true));
        Assert.IsFalse(ScrollCaptureController.ShouldKeepFrozenScrollPreview(preferWindowCapture: false));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task StopAndCancelAwaitInFlightCapture(bool discard)
    {
        await RunOnDispatcherAsync(async () =>
        {
            var capture = new GatedCapture();
            var controller = new ScrollCaptureController(capture, new Canvas(), new Int32Rect(0, 0, 3, 3), maxTiles: 1);
            int stopped = 0;
            int cancelled = 0;
            controller.CapturingStopped += _ => stopped++;
            controller.Cancelled += () => cancelled++;
            controller.Begin();
            await capture.Started.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Task stopping = discard ? controller.CancelAsync() : controller.StopCapturingAsync();
            try
            {
                Assert.IsFalse(stopping.IsCompleted, "the outstanding capture still owns its buffer");
            }
            finally
            {
                capture.Release.TrySetResult();
            }

            await stopping.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.IsFalse(controller.IsActive);
            Assert.AreEqual(0, controller.TileCount);
            Assert.AreEqual(0L, controller.RetainedBytes);
            Assert.AreEqual(discard ? 0 : 1, stopped);
            Assert.AreEqual(discard ? 1 : 0, cancelled);
            Assert.ThrowsExactly<ObjectDisposedException>(() => capture.Frame.ToOwnedPixels());
        });
    }

    [TestMethod]
    [DataRow(36L, true)]
    [DataRow(128L, false)]
    public async Task BudgetCountsActualPooledBufferAndNotifiesOnFirstTile(long budget, bool capped)
    {
        await RunOnDispatcherAsync(async () =>
        {
            var capture = new GatedCapture();
            capture.Release.TrySetResult();
            var controller = new ScrollCaptureController(capture, new Canvas(), new Int32Rect(0, 0, 3, 3), maxTiles: 1, captureBudgetBytes: budget);
            var stopped = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.CapturingStopped += count => stopped.TrySetResult(count);
            controller.Begin();
            int tiles = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(capped, controller.MemoryCapReached);
            Assert.AreEqual(capped ? 0 : 1, tiles);
            if (!capped)
            {
                Assert.IsTrue(controller.RetainedBytes > 36, "ArrayPool capacity must be included in the budget");
                Assert.IsTrue(controller.RetainedBytes <= budget);
            }

            await controller.CancelAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(0L, controller.RetainedBytes);
        });
    }

    [TestMethod]
    public async Task CancelDuringStitchDoesNotApplyAResultOrRetainTiles()
    {
        await RunOnDispatcherAsync(async () =>
        {
            var capture = new GatedCapture();
            capture.Release.TrySetResult();
            var controller = new ScrollCaptureController(capture, new Canvas(), new Int32Rect(0, 0, 3, 3), maxTiles: 1);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.CapturingStopped += _ => stopped.TrySetResult();
            controller.Begin();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Task<WriteableBitmap> stitch = controller.StitchAsync();
            Task discard = controller.CancelAsync();
            Assert.IsNull(await stitch.WaitAsync(TimeSpan.FromSeconds(15)));
            await discard.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(0L, controller.RetainedBytes);
            Assert.IsFalse(controller.HasTiles);
        });
    }

    private static Task RunOnDispatcherAsync(Func<Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    await action();
                    completion.TrySetResult();
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        // Outer ceiling must exceed the inner 15s waits, or it fires
        // first and masks which step actually hung.
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class GatedCapture : ICaptureService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CapturedFrame Frame { get; } = new(new byte[36], 3, 3, 12);

        public IReadOnlyList<ScreenInfo> GetScreens() => [];

        public WriteableBitmap CaptureScreen(ScreenInfo screen) => throw new NotSupportedException();

        public CapturedFrame CaptureScreenPixels(ScreenInfo screen) => throw new NotSupportedException();

        public CapturedFrame CaptureScreenRectPixels(int physicalX, int physicalY, int width, int height)
        {
            Started.TrySetResult();
            Release.Task.Wait(TimeSpan.FromSeconds(15));
            return Frame;
        }
    }
}

