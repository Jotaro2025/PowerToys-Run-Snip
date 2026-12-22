// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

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

    [TestInitialize]
    public void Setup()
    {
        // Resource lookups follow CurrentUICulture; pin it so the assertions
        // see the same (English) strings on any machine locale.
        originalCulture = CultureInfo.CurrentCulture;
        originalUiCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = new CultureInfo("en-us", false);
        CultureInfo.CurrentUICulture = new CultureInfo("en-us", false);
    }

    [TestCleanup]
    public void Cleanup()
    {
        CultureInfo.CurrentCulture = originalCulture;
        CultureInfo.CurrentUICulture = originalUiCulture;
    }

    private static Main CreateMain()
    {
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetCurrentTheme()).Returns(Theme.Dark);

        var main = new Main();
        main.Init(new PluginInitContext { API = api.Object });
        return main;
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

        Assert.HasCount(1, results);
        Assert.AreEqual(Properties.Resources.cmd_region_title, results[0].Title);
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

        // Keep in sync with the option list in Main.AdditionalOptions
        // (+1 CheckForUpdates #79, +1 VerboseScrollLogging #82 since the original 21,
        //  +OcrBackend, +TranslationCacheEnabled, +PrewarmOcrOnCapture,
        //  +PrewarmTranslatorOnTranslate, +LocalApiEnabled/Port/Token/Origins,
        //  +5 FirefoxNmt options; HyMT/HTTP/Bilibili removed; +HistoryEnabled;
        //  +5 per-action global hotkeys beside the legacy GlobalHotkey).
        Assert.HasCount(34, main.AdditionalOptions.ToList());
    }

    [TestMethod]
    public void TranslatedTitleAndDescriptionComeFromResources()
    {
        var main = CreateMain();

        Assert.AreEqual(Properties.Resources.plugin_name, main.GetTranslatedPluginTitle());
        Assert.AreEqual(Properties.Resources.plugin_description, main.GetTranslatedPluginDescription());
    }
}
