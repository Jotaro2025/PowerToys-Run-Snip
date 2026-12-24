// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.PowerToys.Settings.UI.Library;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Wox.Plugin;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Round-6 settings/experience: reserved hotkey, immutable settings
/// snapshot, default save format / open-folder / GIF parameters, corrupt
/// settings + history recovery, Run ocr/gif search, update-check retry.
/// </summary>
[TestClass]
public sealed class Round6SettingsTests
{
    private Main _main;
    private CultureInfo _originalCulture;
    private CultureInfo _originalUiCulture;

    [TestInitialize]
    public void Setup()
    {
        // Same isolation as MainTests: without the hotkey opt-out, Init /
        // UpdateSettings dispatch onto SnipController's real STA (spawning
        // a WPF Application + GlobalHotkeyService in the test host, then
        // shutting it down on Dispose) even for empty bindings. Pin the
        // culture too: Init applies the settings UI language process-wide
        // via Properties.Resources.Culture, which must not leak into
        // whichever test class runs next on this thread.
        Main.DisableHotkeyRegistrationForTests = true;
        _originalCulture = CultureInfo.CurrentCulture;
        _originalUiCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = new CultureInfo("en-us", false);
        CultureInfo.CurrentUICulture = new CultureInfo("en-us", false);
        Main.HistorySettingsPathOverrideForTests = Path.Combine(
            Path.GetTempPath(),
            "snip-round6-tests-" + Guid.NewGuid().ToString("N") + ".json");
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            _main?.Dispose();
        }
        finally
        {
            // Static/culture restore must survive a Dispose failure,
            // or every later class inherits the test overrides.
            _main = null;
            Main.HistorySettingsPathOverrideForTests = null;
            Main.DisableHotkeyRegistrationForTests = false;
            if (_originalCulture != null)
            {
                CultureInfo.CurrentCulture = _originalCulture;
            }

            if (_originalUiCulture != null)
            {
                CultureInfo.CurrentUICulture = _originalUiCulture;
            }
        }
    }

    private Main CreateMain()
    {
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetCurrentTheme()).Returns(ManagedCommon.Theme.Dark);
        _main?.Dispose();
        _main = new Main();
        _main.Init(new PluginInitContext { API = api.Object });
        return _main;
    }

    private static SnipSettings SnapshotOf(Main main)
        => (SnipSettings)typeof(Main)
            .GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance)
            .GetValue(main);

    [TestMethod]
    public void ValidateRejectsReservedSettingsHotkeyAndAliases()
    {
        foreach (string text in new[] { "Ctrl+Shift+S", "Shift+Ctrl+S", "Control+Shift+s" })
        {
            var errors = HotkeyBindings.Validate(new Dictionary<HotkeyAction, string>
            {
                [HotkeyAction.Region] = text,
            });
            Assert.HasCount(1, errors, text);
            Assert.AreEqual(HotkeyBindingErrorKind.Reserved, errors[0].Kind, text);
            StringAssert.Contains(HotkeyBindings.Describe(errors[0]), "Ctrl+Shift+S");
        }

        var ok = HotkeyBindings.Validate(new Dictionary<HotkeyAction, string>
        {
            [HotkeyAction.Region] = "Ctrl+Alt+A",
            [HotkeyAction.History] = "Ctrl+Shift+H",
        });
        Assert.HasCount(0, ok);
    }

    [TestMethod]
    public void NewSettingsDefaultToOldBehavior()
    {
        var settings = new SnipSettings();
        Assert.AreEqual(ImageFileFormat.Png, settings.DefaultSaveFormat);
        Assert.IsFalse(settings.OpenFolderAfterSave);
        Assert.AreEqual(80, settings.GifFrameIntervalMs);
        Assert.AreEqual(960, settings.GifMaxDimension);
        Assert.AreEqual(300, settings.GifMaxFrames);

        var patches = SnipSettingsPersister.BuildPatchesFromSettings(settings);
        Assert.IsTrue(patches.Any(p => p.Key == "DefaultSaveFormat" && p.ComboBoxValue == 0));
        Assert.IsTrue(patches.Any(p => p.Key == "OpenFolderAfterSave" && p.BoolValue == false));
        Assert.IsTrue(patches.Any(p => p.Key == "GifFrameIntervalMs" && p.NumberValue == 80));
        Assert.IsTrue(patches.Any(p => p.Key == "GifMaxDimension" && p.NumberValue == 960));
        Assert.IsTrue(patches.Any(p => p.Key == "GifMaxFrames" && p.NumberValue == 300));
    }

    [TestMethod]
    public void UpdateSettingsPublishesNewSnapshotAndKeepsOldUntouched()
    {
        var main = CreateMain();
        var before = SnapshotOf(main);

        main.UpdateSettings(new PowerLauncherPluginSettings
        {
            AdditionalOptions = new List<PluginAdditionalOption>
            {
                new PluginAdditionalOption { Key = "SaveDirectory", TextValue = @"D:\shots" },
                new PluginAdditionalOption { Key = "DefaultSaveFormat", ComboBoxValue = (int)ImageFileFormat.WebP },
                new PluginAdditionalOption { Key = "OpenFolderAfterSave", Value = true },
                new PluginAdditionalOption { Key = "GifFrameIntervalMs", NumberValue = 5 },
                new PluginAdditionalOption { Key = "GifMaxDimension", NumberValue = 99999 },
                new PluginAdditionalOption { Key = "GifMaxFrames", NumberValue = 120 },
            },
        });

        var after = SnapshotOf(main);
        Assert.AreNotSame(before, after);
        Assert.AreEqual(string.Empty, before.SaveDirectory, "published snapshot must never be mutated");
        Assert.AreEqual(ImageFileFormat.Png, before.DefaultSaveFormat);
        Assert.AreEqual(@"D:\shots", after.SaveDirectory);
        Assert.AreEqual(ImageFileFormat.WebP, after.DefaultSaveFormat);
        Assert.IsTrue(after.OpenFolderAfterSave);
        Assert.AreEqual(20, after.GifFrameIntervalMs, "clamped to range");
        Assert.AreEqual(2560, after.GifMaxDimension, "clamped to range");
        Assert.AreEqual(120, after.GifMaxFrames);

        // Old settings file without the new keys keeps current values.
        main.UpdateSettings(new PowerLauncherPluginSettings
        {
            AdditionalOptions = new List<PluginAdditionalOption>(),
        });
        Assert.AreEqual(ImageFileFormat.WebP, SnapshotOf(main).DefaultSaveFormat);
        Assert.AreEqual(120, SnapshotOf(main).GifMaxFrames);

        var options = main.AdditionalOptions.ToDictionary(x => x.Key);
        Assert.AreEqual((int)ImageFileFormat.WebP, options["DefaultSaveFormat"].ComboBoxValue);
        Assert.IsTrue(options["OpenFolderAfterSave"].Value);
        Assert.AreEqual(120, options["GifMaxFrames"].NumberValue);
    }

    [TestMethod]
    public void QueryFindsOcrAndGif()
    {
        var main = CreateMain();
        var ocr = main.Query(new Query("ocr"));
        Assert.IsTrue(ocr.Any(r => r.Title == Properties.Resources.cmd_region_title));
        var gif = main.Query(new Query("gif"));
        Assert.IsTrue(gif.Any(r => r.Title == Properties.Resources.cmd_region_title));
    }

    [TestMethod]
    public void GifSessionClampsParameters()
    {
        using var session = new GifRecordingSession(
            new Int32Rect(0, 0, 4000, 1000),
            new FakeCapture(),
            maxFrames: 99999,
            intervalMs: 1,
            maxDimension: 99999);
        Assert.AreEqual(600, session.MaxFrames);
        Assert.AreEqual(20, session.IntervalMs);
        Assert.AreEqual(2560, session.OutputWidth);
    }

    [TestMethod]
    public async Task SaveAsyncWritesChosenExtension()
    {
        string dir = Path.Combine(Path.GetTempPath(), "snip-round6-save-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (ok, path, error) = await ScreenshotFileSaver.SaveAsync(
                [1, 2, 3], dir, dir, null, 10, 10, ".jpg");
            Assert.IsTrue(ok, error);
            StringAssert.EndsWith(path, ".jpg");
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
            Assert.IsFalse(ScreenshotFileSaver.OpenFolderForFile(null));
            Assert.IsFalse(ScreenshotFileSaver.OpenFolderForFile(string.Empty));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [TestMethod]
    public void CorruptSettingsRecoverWithQuarantineAndDefaults()
    {
        string dir = Path.Combine(Path.GetTempPath(), "snip-round6-corrupt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            File.WriteAllText(path, "{ not json !!!");
            Assert.IsTrue(SnipSettingsPersister.TryPatchPowerToysRunSettings(
                [SnipSettingsPersister.OptionPatch.Text("SaveDirectory", @"D:\shots")],
                path));
            var root = JsonNode.Parse(File.ReadAllText(path)).AsObject();
            var options = root["plugins"][0]["AdditionalOptions"].AsArray();
            Assert.AreEqual(
                @"D:\shots",
                options.First(o => o["Key"].GetValue<string>() == "SaveDirectory")["TextValue"].GetValue<string>());
            var quarantined = Directory.GetFiles(dir, "settings.json.corrupt-*.bak");
            Assert.HasCount(1, quarantined);
            Assert.AreEqual("{ not json !!!", File.ReadAllText(quarantined[0]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void CorruptSettingsRecoverFromLastGoodBackup()
    {
        string dir = Path.Combine(Path.GetTempPath(), "snip-round6-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            File.WriteAllText(
                path,
                """{"hostField":42,"plugins":[{"Id":"7667E8C5E74948F7B2D6B5E7CED60783","AdditionalOptions":[]}]}""");
            Assert.IsTrue(SnipSettingsPersister.TryPatchPowerToysRunSettings(
                [SnipSettingsPersister.OptionPatch.Number("Width", 1)], path));
            Assert.IsTrue(File.Exists(SnipSettingsPersister.BackupPath(path)));

            File.WriteAllText(path, "garbage");
            Assert.IsTrue(SnipSettingsPersister.TryPatchPowerToysRunSettings(
                [SnipSettingsPersister.OptionPatch.Number("Width", 2)], path));
            var root = JsonNode.Parse(File.ReadAllText(path)).AsObject();
            Assert.AreEqual(42, root["hostField"].GetValue<int>(), "backup host fields survive recovery");
            var options = root["plugins"][0]["AdditionalOptions"].AsArray();
            Assert.AreEqual(
                2d,
                options.First(o => o["Key"].GetValue<string>() == "Width")["NumberValue"].GetValue<double>());
            Assert.HasCount(1, Directory.GetFiles(dir, "settings.json.corrupt-*.bak"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void CorruptHistoryIndexRebuildsFromFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "snip-round6-history-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ScreenshotHistoryStore(dir);
            byte[] png = TinyPng();
            var entry = store.Add(png, png, 1, 1, ImageEditOrigin.Capture);
            Assert.IsNotNull(entry);

            File.WriteAllText(Path.Combine(dir, "index.json"), "{ corrupt");
            var listed = store.List();
            Assert.HasCount(1, listed);
            Assert.AreEqual(entry.Id, listed[0].Id);
            Assert.AreEqual(1, listed[0].PixelWidth);
            Assert.IsTrue(File.Exists(Path.Combine(dir, entry.Id + ".img")), "image must not be swept");
            Assert.HasCount(1, Directory.GetFiles(dir, "index.corrupt-*.json"));
            CollectionAssert.AreEqual(png, store.GetImagePng(entry.Id));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [TestMethod]
    public void UnrebuildableHistoryFilesAreQuarantinedNotDeleted()
    {
        string dir = Path.Combine(Path.GetTempPath(), "snip-round6-history2-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ScreenshotHistoryStore(dir);
            byte[] png = TinyPng();
            var entry = store.Add(png, png, 1, 1, ImageEditOrigin.Capture);
            Assert.IsNotNull(entry);
            File.Delete(Path.Combine(dir, entry.Id + ".thumb"));

            File.WriteAllText(Path.Combine(dir, "index.json"), "nope");
            Assert.HasCount(0, store.List());
            string quarantined = Path.Combine(
                dir, ScreenshotHistoryStore.QuarantineDirectoryName, entry.Id + ".img");
            Assert.IsTrue(File.Exists(quarantined), "ciphertext preserved for manual recovery");
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task UpdateCheckRetriesWithBackoffThenSucceeds()
    {
        int fetches = 0;
        var delays = new List<TimeSpan>();
        string notified = null;
        bool ok = await UpdateChecker.CheckWithRetriesAsync(
            () =>
            {
                fetches++;
                return Task.FromResult(fetches < 3 ? null : "v999.0.0");
            },
            delay =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            },
            (title, _) => notified = title);
        Assert.IsTrue(ok);
        Assert.AreEqual(3, fetches);
        CollectionAssert.AreEqual(
            new[] { TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2) }, delays);
        StringAssert.Contains(notified, "999.0.0");
    }

    [TestMethod]
    public async Task UpdateCheckExhaustsRetriesWithoutLatching()
    {
        int fetches = 0;
        bool ok = await UpdateChecker.CheckWithRetriesAsync(
            () =>
            {
                fetches++;
                return Task.FromResult<string>(null);
            },
            _ => Task.CompletedTask,
            (_, _) => Assert.Fail("must not notify on failure"));
        Assert.IsFalse(ok);
        Assert.AreEqual(4, fetches);
        Assert.AreEqual(TimeSpan.FromMinutes(10), UpdateChecker.BackoffDelay(3));
    }

    private static byte[] TinyPng()
    {
        // 1x1 transparent PNG.
        return Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII=");
    }

    private sealed class FakeCapture : Core.ICaptureService
    {
        public IReadOnlyList<Core.ScreenInfo> GetScreens() => [];

        public Core.CapturedFrame CaptureScreenPixels(Core.ScreenInfo screen) => null;

        public System.Windows.Media.Imaging.WriteableBitmap CaptureScreen(Core.ScreenInfo screen) => null;

        public Core.CapturedFrame CaptureScreenRectPixels(int physicalX, int physicalY, int width, int height) => null;
    }
}
