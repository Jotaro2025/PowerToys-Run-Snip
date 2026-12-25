// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;

using Community.PowerToys.Run.Plugin.Snip;
using ManagedCommon;
using Microsoft.PowerToys.Settings.UI.Library;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Wox.Plugin;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class MainTests
{
    private CultureInfo originalCulture;
    private CultureInfo originalUiCulture;
    private Main createdMain;

    [TestInitialize]
    public void Setup()
    {
        // Resource lookups follow CurrentUICulture; pin it so the assertions
        // see the same (English) strings on any machine locale.
        originalCulture = CultureInfo.CurrentCulture;
        originalUiCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = new CultureInfo("en-us", false);
        CultureInfo.CurrentUICulture = new CultureInfo("en-us", false);

        // Never read or write the real PowerToys settings.json from tests:
        // point the history migration at a nonexistent temp file (fresh
        // install semantics, in-memory value trusted).
        // Never register real global hotkeys from tests (UpdateSettings
        // below binds Ctrl+Shift+S / Ctrl+Alt+H on purpose).
        Main.DisableHotkeyRegistrationForTests = true;
        Main.HistorySettingsPathOverrideForTests = Path.Combine(
            Path.GetTempPath(),
            "snip-main-tests-" + Guid.NewGuid().ToString("N") + ".json");
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            // Dispose the instance CreateMain built so its hotkey/lifetime
            // registrations do not leak into the next test.
            createdMain?.Dispose();
        }
        finally
        {
            // Static/culture restore must survive a Dispose failure,
            // or every later class inherits the test overrides.
            createdMain = null;
            if (originalCulture != null)
            {
                CultureInfo.CurrentCulture = originalCulture;
            }

            if (originalUiCulture != null)
            {
                CultureInfo.CurrentUICulture = originalUiCulture;
            }

            if (Main.HistorySettingsPathOverrideForTests is string path && File.Exists(path))
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A background settings flush may still hold the file on a
                    // loaded runner; a leftover temp file must not fail cleanup
                    // (and with it the test that just passed).
                }
            }

            Main.HistorySettingsPathOverrideForTests = null;
            Main.DisableHotkeyRegistrationForTests = false;
        }
    }

    private Main CreateMain()
    {
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetCurrentTheme()).Returns(Theme.Dark);

        createdMain?.Dispose();
        createdMain = new Main();
        createdMain.Init(new PluginInitContext { API = api.Object });
        return createdMain;
    }

    [TestMethod]
    public void QueryWithoutSearchReturnsAllCommands()
    {
        var main = CreateMain();

        var results = main.Query(new Query(string.Empty));

        Assert.HasCount(9, results);
        Assert.AreEqual(Properties.Resources.cmd_region_title, results[0].Title);
        Assert.AreEqual(Properties.Resources.cmd_window_title, results[1].Title);
        Assert.AreEqual(Properties.Resources.cmd_fullscreen_title, results[2].Title);
        Assert.AreEqual(Properties.Resources.cmd_repeat_title, results[3].Title);
        Assert.AreEqual(Properties.Resources.cmd_text_translate_title, results[4].Title);
        Assert.AreEqual(Properties.Resources.cmd_history_title, results[5].Title);
        Assert.AreEqual(Properties.Resources.cmd_clipboard_title, results[6].Title);
        Assert.AreEqual(Properties.Resources.cmd_open_file_title, results[7].Title);
        Assert.AreEqual(Properties.Resources.cmd_settings_title, results[8].Title);
        Assert.IsNotNull(results[0].Action);
        Assert.IsNotNull(results[8].Action);
    }

    [TestMethod]
    public void QueryHistoryKeywordReturnsHistoryCommand()
    {
        var main = CreateMain();

        var results = main.Query(new Query("history"));

        Assert.HasCount(1, results);
        Assert.AreEqual(Properties.Resources.cmd_history_title, results[0].Title);
    }

    [TestMethod]
    public void QueryRepeatKeywordReturnsRepeatCommand()
    {
        var main = CreateMain();

        var results = main.Query(new Query("repeat"));

        Assert.HasCount(1, results);
        Assert.AreEqual(Properties.Resources.cmd_repeat_title, results[0].Title);
    }

    [TestMethod]
    public void QueryPasteKeywordReturnsClipboardEditCommand()
    {
        var main = CreateMain();

        var results = main.Query(new Query("paste"));

        Assert.HasCount(1, results);
        Assert.AreEqual(Properties.Resources.cmd_clipboard_title, results[0].Title);
    }

    [TestMethod]
    public void QueryOpenPathReturnsOpenFileCommandForThatPath()
    {
        var main = CreateMain();

        var results = main.Query(new Query("open \"C:\\shots\\a b.png\""));

        Assert.HasCount(1, results);
        StringAssert.Contains(results[0].Title, @"C:\shots\a b.png");
    }

    [TestMethod]
    public void QueryMatchesHiddenKeywordsInEitherLanguage()
    {
        var main = CreateMain();

        // English UI in this test: the Chinese keyword still finds the command.
        var results = main.Query(new Query("剪贴板"));

        Assert.HasCount(1, results);
        Assert.AreEqual(Properties.Resources.cmd_clipboard_title, results[0].Title);
    }

    [TestMethod]
    public void QueryWithInlineTranslatePrefixReturnsTextTranslateCommand()
    {
        var main = CreateMain();

        var results = main.Query(new Query("t hello world"));

        Assert.HasCount(1, results);
        StringAssert.Contains(results[0].Title, "hello world");
    }

    [TestMethod]
    public void QueryFiltersByTitle()
    {
        var main = CreateMain();

        var results = main.Query(new Query("region"));

        // "region" also matches the repeat command's English subtitle
        // ("Capture the same region as last time").
        Assert.HasCount(2, results);
        Assert.AreEqual(Properties.Resources.cmd_region_title, results[0].Title);
        Assert.AreEqual(Properties.Resources.cmd_repeat_title, results[1].Title);
    }

    [TestMethod]
    public void QueryReturnsEmptyForUnknownSearch()
    {
        var main = CreateMain();

        var results = main.Query(new Query("nonexistent-command"));

        Assert.HasCount(0, results);
    }

    [TestMethod]
    public void UpdateSettingsReadsAllOptions()
    {
        var main = CreateMain();
        var settings = new PowerLauncherPluginSettings
        {
            AdditionalOptions = new List<PluginAdditionalOption>
            {
                new PluginAdditionalOption { Key = "SaveDirectory", TextValue = @"D:\shots" },
                new PluginAdditionalOption { Key = "CopyAfterCapture", Value = false },
                new PluginAdditionalOption { Key = "AutoSaveAfterCapture", Value = true },
                new PluginAdditionalOption { Key = "CaptureDelayMs", NumberValue = 300 },
                new PluginAdditionalOption { Key = "GlobalHotkey", TextValue = "Ctrl+Shift+S" },
                new PluginAdditionalOption { Key = "HistoryHotkey", TextValue = "control+alt+h" },
            },
        };

        main.UpdateSettings(settings);

        var current = main.AdditionalOptions.ToDictionary(x => x.Key);
        Assert.AreEqual(@"D:\shots", current["SaveDirectory"].TextValue);
        Assert.IsFalse(current["CopyAfterCapture"].Value);
        Assert.IsTrue(current["AutoSaveAfterCapture"].Value);
        Assert.AreEqual(300, current["CaptureDelayMs"].NumberValue);
        Assert.AreEqual("Ctrl+Shift+S", current["GlobalHotkey"].TextValue);
        Assert.AreEqual("Ctrl+Alt+H", current["HistoryHotkey"].TextValue);
        Assert.AreEqual(string.Empty, current["FullScreenHotkey"].TextValue);
    }

    [TestMethod]
    public void QueryFiltersSettingsCommand()
    {
        var main = CreateMain();

        var results = main.Query(new Query("set"));

        Assert.HasCount(1, results);
        Assert.AreEqual(Properties.Resources.cmd_settings_title, results[0].Title);
    }

    [TestMethod]
    public void UpdateSettingsKeepsDefaultsForMissingOptions()
    {
        var main = CreateMain();

        main.UpdateSettings(new PowerLauncherPluginSettings { AdditionalOptions = new List<PluginAdditionalOption>() });

        var current = main.AdditionalOptions.ToDictionary(x => x.Key);
        Assert.IsTrue(current["CopyAfterCapture"].Value, "copy after capture is on by default");
        Assert.IsFalse(current["AutoSaveAfterCapture"].Value);
        Assert.IsFalse(current["HistoryEnabled"].Value, "screenshot history is opt-in: off by default, never silently persisted to disk");
        Assert.AreEqual(150, current["CaptureDelayMs"].NumberValue);
    }

    [TestMethod]
    public void UpdateSettingsKeepsExplicitHistoryChoice()
    {
        var main = CreateMain();

        main.UpdateSettings(new PowerLauncherPluginSettings
        {
            AdditionalOptions = new List<PluginAdditionalOption>
            {
                new PluginAdditionalOption { Key = "HistoryEnabled", Value = true },
            },
        });
        Assert.IsTrue(main.AdditionalOptions.ToDictionary(x => x.Key)["HistoryEnabled"].Value);

        main.UpdateSettings(new PowerLauncherPluginSettings
        {
            AdditionalOptions = new List<PluginAdditionalOption>
            {
                new PluginAdditionalOption { Key = "HistoryEnabled", Value = false },
            },
        });
        Assert.IsFalse(main.AdditionalOptions.ToDictionary(x => x.Key)["HistoryEnabled"].Value);
    }

    [TestMethod]
    public void UpdateSettingsToleratesNullSettings()
    {
        var main = CreateMain();

        main.UpdateSettings(null);

        // Keep in sync with the option list in Main.AdditionalOptions:
        // 27 general/save/editor/history/scroll/UI options + 6 per-action global hotkeys
        // + 17 OCR/translation/API/diagnostics options.
        Assert.HasCount(50, main.AdditionalOptions.ToList());
    }

    [TestMethod]
    public void TranslatedTitleAndDescriptionComeFromResources()
    {
        var main = CreateMain();

        Assert.AreEqual(Properties.Resources.plugin_name, main.GetTranslatedPluginTitle());
        Assert.AreEqual(Properties.Resources.plugin_description, main.GetTranslatedPluginDescription());
    }

    [TestMethod]
    public void PluginIdStaticPropertyMatchesManifest()
    {
        var manifestPath = Path.Combine(AppContext.BaseDirectory, "plugin.json");
        Assert.IsTrue(File.Exists(manifestPath), $"plugin.json not found at {manifestPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var manifestId = doc.RootElement.GetProperty("ID").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(manifestId), "plugin.json ID must not be empty");

        // Wox.Plugin.PluginPair reflects Main.PluginID and refuses to load the
        // plugin when the public static string property is missing or mismatched.
        var prop = typeof(Main).GetProperty(
            "PluginID",
            BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Assert.IsNotNull(prop, "Main must declare a public static PluginID property");
        Assert.AreEqual(typeof(string), prop.PropertyType);
        Assert.IsNotNull(prop.GetMethod);
        Assert.IsTrue(prop.GetMethod.IsPublic);
        Assert.AreEqual(manifestId, prop.GetValue(null) as string);
    }

    [TestMethod]
    public void PluginManifestMatchesHostLoadContract()
    {
        var manifestPath = Path.Combine(AppContext.BaseDirectory, "plugin.json");
        Assert.IsTrue(File.Exists(manifestPath), $"plugin.json not found at {manifestPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        Assert.AreEqual(
            typeof(Main).Assembly.ManifestModule.Name,
            doc.RootElement.GetProperty("ExecuteFileName").GetString());
        Assert.IsTrue(doc.RootElement.GetProperty("DynamicLoading").GetBoolean());
        Assert.IsTrue(typeof(Main).IsPublic);
        Assert.IsFalse(typeof(Main).IsAbstract);
        Assert.IsTrue(typeof(IPlugin).IsAssignableFrom(typeof(Main)));
        Assert.IsNotNull(typeof(Main).GetConstructor(Type.EmptyTypes));
    }
}
