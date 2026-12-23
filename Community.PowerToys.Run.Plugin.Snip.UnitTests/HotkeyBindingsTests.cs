// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Generic;
using System.Linq;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public sealed class HotkeyBindingsTests
{
    private static Dictionary<HotkeyAction, string> Bindings(
        params (HotkeyAction Action, string Hotkey)[] entries)
    {
        var map = new Dictionary<HotkeyAction, string>();
        foreach (var action in HotkeyBindings.All)
        {
            map[action] = string.Empty;
        }

        foreach (var (action, hotkey) in entries)
        {
            map[action] = hotkey;
        }

        return map;
    }

    [TestMethod]
    public void AllEmptyIsValid()
    {
        Assert.AreEqual(0, HotkeyBindings.Validate(Bindings()).Count);
    }

    [TestMethod]
    public void DistinctBindingsAreValid()
    {
        var errors = HotkeyBindings.Validate(Bindings(
            (HotkeyAction.Region, "Ctrl+Shift+S"),
            (HotkeyAction.FullScreen, "Ctrl+Shift+F"),
            (HotkeyAction.ActiveWindow, "Alt+W"),
            (HotkeyAction.History, "Ctrl+Alt+H"),
            (HotkeyAction.ClipboardEdit, "Ctrl+Alt+V"),
            (HotkeyAction.RepeatLastSelection, "Ctrl+Shift+R")));
        Assert.AreEqual(0, errors.Count);
    }

    [TestMethod]
    public void DuplicateAcrossActionsIsReportedOnce()
    {
        var errors = HotkeyBindings.Validate(Bindings(
            (HotkeyAction.Region, "Ctrl+Shift+S"),
            (HotkeyAction.History, "Ctrl+Shift+S")));
        Assert.AreEqual(1, errors.Count);
        Assert.AreEqual(HotkeyBindingErrorKind.Duplicate, errors[0].Kind);
        Assert.AreEqual(HotkeyAction.History, errors[0].Action);
        Assert.AreEqual(HotkeyAction.Region, errors[0].OtherAction);
        Assert.AreEqual("Ctrl+Shift+S", errors[0].Hotkey);
    }

    [TestMethod]
    public void DuplicateDetectionIgnoresAliasesAndModifierOrder()
    {
        var errors = HotkeyBindings.Validate(Bindings(
            (HotkeyAction.Region, "Control+Shift+S"),
            (HotkeyAction.ClipboardEdit, "shift+ctrl+s")));
        Assert.AreEqual(1, errors.Count);
        Assert.AreEqual(HotkeyBindingErrorKind.Duplicate, errors[0].Kind);
    }

    [TestMethod]
    public void InvalidFormatIsReportedPerAction()
    {
        var errors = HotkeyBindings.Validate(Bindings(
            (HotkeyAction.Region, "S"),
            (HotkeyAction.FullScreen, "Ctrl+Shift"),
            (HotkeyAction.History, "Ctrl+NoSuchKey"),
            (HotkeyAction.ClipboardEdit, "Ctrl+Alt+V")));
        Assert.AreEqual(3, errors.Count);
        Assert.IsTrue(errors.All(e => e.Kind == HotkeyBindingErrorKind.InvalidFormat));
        CollectionAssert.AreEqual(
            new[] { HotkeyAction.Region, HotkeyAction.FullScreen, HotkeyAction.History },
            errors.Select(e => e.Action).ToArray());
    }

    [TestMethod]
    public void RegionKeepsLegacyOptionKey()
    {
        Assert.AreEqual("GlobalHotkey", HotkeyBindings.OptionKey(HotkeyAction.Region));
        var keys = HotkeyBindings.All.Select(HotkeyBindings.OptionKey).ToList();
        Assert.AreEqual(keys.Count, keys.Distinct().Count());
    }

    [TestMethod]
    public void GetSetRoundTripThroughSettingsClone()
    {
        var settings = new SnipSettings { GlobalHotkey = "Ctrl+Shift+S" };
        HotkeyBindings.Set(settings, HotkeyAction.History, "Ctrl+Alt+H");
        HotkeyBindings.Set(settings, HotkeyAction.RepeatLastSelection, "Ctrl+Shift+R");

        var clone = settings.Clone();
        Assert.AreEqual("Ctrl+Shift+S", HotkeyBindings.Get(clone, HotkeyAction.Region));
        Assert.AreEqual("Ctrl+Alt+H", HotkeyBindings.Get(clone, HotkeyAction.History));
        Assert.AreEqual("Ctrl+Shift+R", HotkeyBindings.Get(clone, HotkeyAction.RepeatLastSelection));
        Assert.AreEqual(string.Empty, HotkeyBindings.Get(clone, HotkeyAction.FullScreen));

        var copy = new SnipSettings();
        copy.CopyFrom(clone);
        Assert.AreEqual(
            HotkeyBindings.FromSettings(clone).Count,
            HotkeyBindings.FromSettings(copy).Count);
        foreach (var action in HotkeyBindings.All)
        {
            Assert.AreEqual(HotkeyBindings.Get(clone, action), HotkeyBindings.Get(copy, action));
        }
    }

    [TestMethod]
    public void AreEqualSameBindings()
    {
        Assert.IsTrue(HotkeyBindings.AreEqual(
            Bindings((HotkeyAction.Region, "Ctrl+Shift+S")),
            Bindings((HotkeyAction.Region, "Ctrl+Shift+S"))));
    }

    [TestMethod]
    public void AreEqualAliasesAndModifierOrder()
    {
        Assert.IsTrue(HotkeyBindings.AreEqual(
            Bindings((HotkeyAction.Region, "Control+Shift+S")),
            Bindings((HotkeyAction.Region, "Shift+Ctrl+S"))));
    }

    [TestMethod]
    public void AreEqualMissingCountsAsEmpty()
    {
        var sparse = new Dictionary<HotkeyAction, string>
        {
            [HotkeyAction.Region] = "Ctrl+Shift+S",
        };
        Assert.IsTrue(HotkeyBindings.AreEqual(
            sparse,
            Bindings((HotkeyAction.Region, "Ctrl+Shift+S"))));
    }

    [TestMethod]
    public void AreEqualAnyActionChangeDiffers()
    {
        Assert.IsFalse(HotkeyBindings.AreEqual(
            Bindings((HotkeyAction.History, "Ctrl+Alt+H")),
            Bindings((HotkeyAction.History, "Ctrl+Alt+G"))));
        Assert.IsFalse(HotkeyBindings.AreEqual(
            Bindings(),
            Bindings((HotkeyAction.History, "Ctrl+Alt+H"))));
    }

    [TestMethod]
    public void AreEqualNullCacheAlwaysDiffers()
    {
        Assert.IsFalse(HotkeyBindings.AreEqual(null, Bindings()));
        Assert.IsFalse(HotkeyBindings.AreEqual(Bindings(), null));
        Assert.IsTrue(HotkeyBindings.AreEqual(null, null));
    }
}
