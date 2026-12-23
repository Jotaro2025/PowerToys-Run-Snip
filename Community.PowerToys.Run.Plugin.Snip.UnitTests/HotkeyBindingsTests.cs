// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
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

    [TestMethod]
    public void ValidateNullThrows()
    {
        _ = Assert.ThrowsExactly<ArgumentNullException>(() => HotkeyBindings.Validate(null));
    }

    [TestMethod]
    public void ValidateSparseWhitespaceAndNullValuesAreDisabled()
    {
        // Missing entries, whitespace-only and null values all mean
        // "disabled" and never produce errors or duplicates.
        var sparse = new Dictionary<HotkeyAction, string>
        {
            [HotkeyAction.Region] = "   ",
            [HotkeyAction.History] = null,
            [HotkeyAction.ClipboardEdit] = "  ",
        };
        Assert.AreEqual(0, HotkeyBindings.Validate(sparse).Count);
        Assert.AreEqual(0, HotkeyBindings.Validate(new Dictionary<HotkeyAction, string>()).Count);
    }

    [TestMethod]
    public void ValidateTripleDuplicateReportsEachLaterActionAgainstFirst()
    {
        var errors = HotkeyBindings.Validate(Bindings(
            (HotkeyAction.Region, "Ctrl+Shift+S"),
            (HotkeyAction.History, "Ctrl+Shift+S"),
            (HotkeyAction.ClipboardEdit, "control+shift+s")));
        Assert.AreEqual(2, errors.Count);
        CollectionAssert.AreEqual(
            new[] { HotkeyAction.History, HotkeyAction.ClipboardEdit },
            errors.Select(e => e.Action).ToArray());
        Assert.IsTrue(errors.All(e =>
            e.Kind == HotkeyBindingErrorKind.Duplicate
            && e.OtherAction == HotkeyAction.Region
            && e.Hotkey == "Ctrl+Shift+S"));
    }

    [TestMethod]
    public void ValidateInvalidDoesNotClaimCombinationAndUnknownKeysIgnored()
    {
        // The invalid Region binding must not claim anything: History is
        // the first valid claimant, ClipboardEdit duplicates it.
        var bindings = Bindings(
            (HotkeyAction.Region, "Ctrl+NoSuchKey"),
            (HotkeyAction.History, "Ctrl+Alt+H"),
            (HotkeyAction.ClipboardEdit, "Ctrl+Alt+H"));
        bindings[(HotkeyAction)999] = "not a hotkey at all";
        var errors = HotkeyBindings.Validate(bindings);
        Assert.AreEqual(2, errors.Count);
        Assert.AreEqual(HotkeyAction.Region, errors[0].Action);
        Assert.AreEqual(HotkeyBindingErrorKind.InvalidFormat, errors[0].Kind);
        Assert.IsFalse(string.IsNullOrWhiteSpace(errors[0].Detail));
        Assert.AreEqual(HotkeyAction.ClipboardEdit, errors[1].Action);
        Assert.AreEqual(HotkeyBindingErrorKind.Duplicate, errors[1].Kind);
        Assert.AreEqual(HotkeyAction.History, errors[1].OtherAction);
    }

    [TestMethod]
    public void AreEqualWhitespaceNullInvalidAndUnknownKeys()
    {
        var sparse = new Dictionary<HotkeyAction, string>
        {
            [HotkeyAction.Region] = "   ",
            [HotkeyAction.History] = null,
        };
        Assert.IsTrue(HotkeyBindings.AreEqual(sparse, Bindings()));

        // Unknown action keys are outside the registered set and ignored.
        var withUnknown = Bindings();
        withUnknown[(HotkeyAction)999] = "Ctrl+Shift+S";
        Assert.IsTrue(HotkeyBindings.AreEqual(withUnknown, Bindings()));

        // Invalid bindings compare by trimmed literal text (Normalize
        // cannot canonicalize them), so padding is not a change but a
        // different invalid string is.
        Assert.IsTrue(HotkeyBindings.AreEqual(
            Bindings((HotkeyAction.Region, "garbage")),
            Bindings((HotkeyAction.Region, "  garbage  "))));
        Assert.IsFalse(HotkeyBindings.AreEqual(
            Bindings((HotkeyAction.Region, "garbage")),
            Bindings((HotkeyAction.Region, "other"))));
    }

    [TestMethod]
    public void GetSetUnknownActionFallsBackToRegionAndNullsAreEmpty()
    {
        var settings = new SnipSettings();
        HotkeyBindings.Set(settings, (HotkeyAction)999, "Ctrl+Shift+S");
        Assert.AreEqual("Ctrl+Shift+S", settings.GlobalHotkey);
        Assert.AreEqual("Ctrl+Shift+S", HotkeyBindings.Get(settings, (HotkeyAction)999));

        HotkeyBindings.Set(settings, HotkeyAction.Region, null);
        Assert.AreEqual(string.Empty, settings.GlobalHotkey);

        settings.HistoryHotkey = null;
        Assert.AreEqual(string.Empty, HotkeyBindings.Get(settings, HotkeyAction.History));

        _ = Assert.ThrowsExactly<ArgumentNullException>(
            () => HotkeyBindings.Get(null, HotkeyAction.Region));
        _ = Assert.ThrowsExactly<ArgumentNullException>(
            () => HotkeyBindings.Set(null, HotkeyAction.Region, "Ctrl+S"));
        _ = Assert.ThrowsExactly<ArgumentNullException>(
            () => HotkeyBindings.FromSettings(null));
    }

    [TestMethod]
    public void OptionKeysAndLabelsCoverEveryAction()
    {
        CollectionAssert.AreEqual(
            new[]
            {
                "GlobalHotkey",
                "FullScreenHotkey",
                "WindowHotkey",
                "HistoryHotkey",
                "ClipboardHotkey",
                "RepeatSelectionHotkey",
            },
            HotkeyBindings.All.Select(HotkeyBindings.OptionKey).ToArray());
        Assert.AreEqual("GlobalHotkey", HotkeyBindings.OptionKey((HotkeyAction)999));

        var labels = HotkeyBindings.All.Select(HotkeyBindings.Label).ToList();
        Assert.IsTrue(labels.All(l => !string.IsNullOrWhiteSpace(l)));
        Assert.AreEqual(labels.Count, labels.Distinct().Count());
        Assert.AreEqual(
            HotkeyBindings.Label(HotkeyAction.Region),
            HotkeyBindings.Label((HotkeyAction)999));

        var snapshot = HotkeyBindings.FromSettings(new SnipSettings());
        Assert.AreEqual(HotkeyBindings.All.Count, snapshot.Count);
        Assert.IsTrue(HotkeyBindings.All.All(snapshot.ContainsKey));
    }

    [TestMethod]
    public void DescribeFormatsDuplicateAndInvalidErrors()
    {
        string duplicate = HotkeyBindings.Describe(new HotkeyBindingError(
            HotkeyAction.History,
            HotkeyBindingErrorKind.Duplicate,
            OtherAction: HotkeyAction.Region,
            Hotkey: "Ctrl+Shift+S"));
        StringAssert.Contains(duplicate, HotkeyBindings.Label(HotkeyAction.History));
        StringAssert.Contains(duplicate, HotkeyBindings.Label(HotkeyAction.Region));
        StringAssert.Contains(duplicate, "Ctrl+Shift+S");
        Assert.IsFalse(duplicate.Contains("{0}"));

        // A duplicate without OtherAction describes the action against
        // itself rather than leaving a placeholder behind.
        string selfDuplicate = HotkeyBindings.Describe(new HotkeyBindingError(
            HotkeyAction.History,
            HotkeyBindingErrorKind.Duplicate,
            Hotkey: "Ctrl+Alt+H"));
        StringAssert.Contains(selfDuplicate, "Ctrl+Alt+H");
        Assert.IsFalse(selfDuplicate.Contains("{1}"));

        string invalid = HotkeyBindings.Describe(new HotkeyBindingError(
            HotkeyAction.Region,
            HotkeyBindingErrorKind.InvalidFormat,
            Detail: "boom"));
        StringAssert.Contains(invalid, HotkeyBindings.Label(HotkeyAction.Region));
        StringAssert.Contains(invalid, "boom");

        string invalidNoDetail = HotkeyBindings.Describe(new HotkeyBindingError(
            HotkeyAction.Region,
            HotkeyBindingErrorKind.InvalidFormat,
            Detail: "  "));
        StringAssert.Contains(invalidNoDetail, HotkeyBindings.Label(HotkeyAction.Region));
        Assert.IsFalse(invalidNoDetail.Contains("{1}"));

        _ = Assert.ThrowsExactly<ArgumentNullException>(() => HotkeyBindings.Describe(null));
    }
}
