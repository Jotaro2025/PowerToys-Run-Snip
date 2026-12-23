// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public sealed class HotkeyFailureNotifierTests
{
    private static HotkeyRegistrationFailure Failure(
        HotkeyAction action = HotkeyAction.Region,
        string hotkey = "Ctrl+Shift+S",
        string error = "already registered") =>
        new(action, hotkey, error);

    [TestMethod]
    public void SameFailureReportedOnce()
    {
        var notifier = new HotkeyFailureNotifier();
        Assert.AreEqual(1, notifier.FilterNew([Failure()]).Count);
        Assert.AreEqual(0, notifier.FilterNew([Failure()]).Count);
        Assert.AreEqual(0, notifier.FilterNew([Failure()]).Count);
    }

    [TestMethod]
    public void ChangedBindingOrErrorReReports()
    {
        var notifier = new HotkeyFailureNotifier();
        Assert.AreEqual(1, notifier.FilterNew([Failure()]).Count);
        Assert.AreEqual(1, notifier.FilterNew([Failure(hotkey: "Ctrl+Shift+A")]).Count);
        Assert.AreEqual(1, notifier.FilterNew([Failure(hotkey: "Ctrl+Shift+A", error: "invalid")]).Count);
    }

    [TestMethod]
    public void SuccessResetsSoLaterFailureReReports()
    {
        var notifier = new HotkeyFailureNotifier();
        Assert.AreEqual(1, notifier.FilterNew([Failure()]).Count);

        // A round with no failures for the action forgets it.
        Assert.AreEqual(0, notifier.FilterNew([]).Count);
        Assert.AreEqual(1, notifier.FilterNew([Failure()]).Count);
    }

    [TestMethod]
    public void OtherActionSuccessDoesNotReset()
    {
        var notifier = new HotkeyFailureNotifier();
        Assert.AreEqual(2, notifier.FilterNew(
            [Failure(), Failure(HotkeyAction.History, "Ctrl+Alt+H")]).Count);

        // History now succeeds; Region keeps failing with the same error.
        Assert.AreEqual(0, notifier.FilterNew([Failure()]).Count);

        // History failing again is fresh news.
        Assert.AreEqual(1, notifier.FilterNew(
            [Failure(), Failure(HotkeyAction.History, "Ctrl+Alt+H")]).Count);
    }

    [TestMethod]
    public void BatchErrorReportedOnceUntilSuccess()
    {
        var notifier = new HotkeyFailureNotifier();
        Assert.IsTrue(notifier.ShouldReportBatchError("boom"));
        Assert.IsFalse(notifier.ShouldReportBatchError("boom"));
        Assert.IsTrue(notifier.ShouldReportBatchError("different"));

        notifier.FilterNew([]);
        Assert.IsTrue(notifier.ShouldReportBatchError("different"));
    }

    [TestMethod]
    public void ResetClearsEverything()
    {
        var notifier = new HotkeyFailureNotifier();
        Assert.AreEqual(1, notifier.FilterNew([Failure()]).Count);
        notifier.Reset();
        Assert.AreEqual(1, notifier.FilterNew([Failure()]).Count);
    }
}
