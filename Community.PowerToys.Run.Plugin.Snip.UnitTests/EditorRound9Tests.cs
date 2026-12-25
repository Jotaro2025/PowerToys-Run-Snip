// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Threading;
using System.Windows;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.UI;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Daily auto-optimization 2026-12-25: packaging self-check regression
/// (Microsoft.ML.OnnxRuntime is a native-only meta package, so the
/// deps.json check must not demand a managed runtime asset from it, and
/// link-time *.lib files must never ship), plus Fluent 2 settings /
/// toolbar regressions from the 2026-12-24 UI refactor.
/// </summary>
[TestClass]
public class EditorRound9Tests
{
    private static void RunOnSta(Action action)
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(30)), "test thread did not finish within 30s");
        if (failure != null)
        {
            throw failure;
        }
    }

    [TestMethod]
    public void TemplatePlaceholderReplacesSelectionNotFollowingText()
    {
        RunOnSta(() =>
        {
            var window = new SnipSettingsWindow(new SnipSettings());
            try
            {
                // Left-to-right selection of "CD": caret sits after D.
                // The chip must replace CD, not delete the following EF.
                window.SetFileNameTemplateForTest("ABCDEF", selectionStart: 2, selectionLength: 2);
                window.InsertTemplatePlaceholder("{date}");
                Assert.AreEqual("AB{date}EF", window.FileNameTemplateText);

                // Ctrl+A + chip replaces everything instead of appending.
                window.SetFileNameTemplateForTest("ABCDEF", selectionStart: 0, selectionLength: 6);
                window.InsertTemplatePlaceholder("{seq}");
                Assert.AreEqual("{seq}", window.FileNameTemplateText);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public void SettingsSearchDoesNotHideHotkeyStatus()
    {
        RunOnSta(() =>
        {
            var window = new SnipSettingsWindow(new SnipSettings());
            try
            {
                window.ApplySettingsSearchForTest("hotkey");
                window.ApplySettingsSearchForTest(string.Empty);
                Assert.AreEqual(Visibility.Visible, window.HotkeyStatusVisibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public void GifStateCollapsesAndRestoresSecondaryBar()
    {
        RunOnSta(() =>
        {
            var toolbar = new SnipToolbar(new EditRequest { InitialTool = ToolIds.Rect });
            Assert.AreEqual(Visibility.Visible, toolbar.SecondaryBarVisibility);

            toolbar.SetGifState(recording: true, saving: false);
            Assert.AreEqual(Visibility.Collapsed, toolbar.SecondaryBarVisibility);

            toolbar.SetGifState(recording: false, saving: true);
            Assert.AreEqual(Visibility.Collapsed, toolbar.SecondaryBarVisibility);

            toolbar.SetGifState(recording: false, saving: false);
            Assert.AreEqual(Visibility.Visible, toolbar.SecondaryBarVisibility);
        });
    }

    [TestMethod]
    public void PackagingScriptsAcceptNativeOnlyMetaPackageAndStripLibFiles()
    {
        string root = FindRepoRoot();
        if (root == null)
        {
            Assert.Inconclusive("repository root not found from test output directory");
        }

        foreach (string relative in new[]
        {
            "scripts/pack-release.ps1",
            "scripts/pack-release.sh",
            "build/build-installer.ps1",
        })
        {
            string script = File.ReadAllText(Path.Combine(root, relative));

            // The deps.json self-check must consider native assets, or
            // Microsoft.ML.OnnxRuntime (native-only meta package) fails
            // every pack/installer run deterministically.
            StringAssert.Contains(script, "native", relative);
            Assert.IsTrue(
                script.Contains("runtimeTargets", StringComparison.Ordinal),
                relative + " must accept runtimeTargets-only libraries");

            // Link-time import libraries from the ONNX package must be
            // stripped, never shipped or whitelist-rejected.
            StringAssert.Contains(script, ".lib", relative);

            // Packaging builds restore from the committed lock file.
            StringAssert.Contains(script, "RestoreLockedMode", relative);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 10 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "scripts", "pack-release.ps1")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }
}
