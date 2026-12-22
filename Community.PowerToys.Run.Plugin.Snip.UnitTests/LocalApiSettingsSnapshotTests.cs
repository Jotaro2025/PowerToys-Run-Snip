// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public sealed class LocalApiSettingsSnapshotTests
{
    [TestMethod]
    public void SnapshotIsIsolatedFromLaterMutation()
    {
        var settings = new SnipSettings
        {
            TranslatorProvider = TranslatorProvider.FirefoxNmt,
            FirefoxNmtModelDir = @"C:\models",
            FirefoxNmtSourceLanguage = "en",
            FirefoxNmtOfflineMode = true,
            TargetLanguage = "简体中文",
        };

        var snapshot = LocalApiSettingsSnapshot.From(settings);

        // UpdateSettings mutates the live object field-by-field afterwards;
        // an in-flight translation must keep the consistent old view.
        settings.TranslatorProvider = TranslatorProvider.Off;
        settings.FirefoxNmtModelDir = @"D:\other";
        settings.FirefoxNmtSourceLanguage = "ja";
        settings.FirefoxNmtOfflineMode = false;
        settings.TargetLanguage = "English";

        Assert.AreEqual(TranslatorProvider.FirefoxNmt, snapshot.Provider);
        Assert.AreEqual(@"C:\models", snapshot.FirefoxNmtModelDir);
        Assert.AreEqual("en", snapshot.FirefoxNmtSourceLanguage);
        Assert.IsTrue(snapshot.FirefoxNmtOfflineMode);
        Assert.AreEqual("简体中文", snapshot.TargetLanguage);
    }

    [TestMethod]
    public void TryApplyUnlessStoppedRefusesAfterTeardown()
    {
        var settings = new SnipSettings
        {
            LocalApiEnabled = false,
            TranslatorProvider = TranslatorProvider.FirefoxNmt,
            TargetLanguage = "日本語",
        };

        LocalTranslationApi.Apply(settings);
        try
        {
            // Plugin teardown: a settings window that outlived Dispose
            // (or a queued UpdateSettings) must not resurrect the API.
            LocalTranslationApi.Stop();
            var stale = new SnipSettings
            {
                LocalApiEnabled = false,
                TranslatorProvider = TranslatorProvider.FirefoxNmt,
                TargetLanguage = "English",
            };
            Assert.IsFalse(LocalTranslationApi.TryApplyUnlessStopped(stale));
            Assert.AreEqual(
                "日本語",
                LocalTranslationApi.CurrentSnapshot?.TargetLanguage,
                "refused apply must not swap the snapshot");

            // Mutating the live settings after Apply must not tear the
            // snapshot: Apply derived it from a clone.
            settings.TargetLanguage = "Français";
            Assert.AreEqual("日本語", LocalTranslationApi.CurrentSnapshot?.TargetLanguage);

            // The authoritative Apply (Init) re-enables guarded applies.
            LocalTranslationApi.Apply(stale);
            Assert.AreEqual("English", LocalTranslationApi.CurrentSnapshot?.TargetLanguage);
            Assert.IsTrue(LocalTranslationApi.TryApplyUnlessStopped(settings));
            Assert.AreEqual("Français", LocalTranslationApi.CurrentSnapshot?.TargetLanguage);
        }
        finally
        {
            LocalTranslationApi.Apply(new SnipSettings { LocalApiEnabled = false });
        }
    }

    [TestMethod]
    public void ApplyDisabledKeepsSnapshotForInFlightRequests()
    {
        var settings = new SnipSettings
        {
            LocalApiEnabled = false,
            TranslatorProvider = TranslatorProvider.FirefoxNmt,
            TargetLanguage = "日本語",
        };

        LocalTranslationApi.Apply(settings);
        try
        {
            var snapshot = LocalTranslationApi.CurrentSnapshot;
            Assert.IsNotNull(snapshot);
            Assert.AreEqual("日本語", snapshot.TargetLanguage);
        }
        finally
        {
            LocalTranslationApi.Apply(new SnipSettings { LocalApiEnabled = false });
        }
    }
}
