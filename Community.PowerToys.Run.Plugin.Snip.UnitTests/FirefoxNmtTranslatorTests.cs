// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Threading.Tasks;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using FirefoxNmt.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class FirefoxNmtTranslatorTests
{
    [TestMethod]
    public void DefaultSnipSettingsUsesFirefoxNmt()
    {
        var settings = new SnipSettings();
        Assert.AreEqual(TranslatorProvider.FirefoxNmt, settings.TranslatorProvider);
        Assert.AreEqual("auto", settings.FirefoxNmtSourceLanguage);
        Assert.IsFalse(settings.FirefoxNmtOfflineMode);
        Assert.AreEqual(10, settings.FirefoxNmtIdleUnloadMinutes);
    }

    [TestMethod]
    public void SnipSettingsCloneAndCopyPreserveFirefoxNmtFields()
    {
        var original = new SnipSettings
        {
            TranslatorProvider = TranslatorProvider.FirefoxNmt,
            FirefoxNmtModelDir = @"C:\Models\FirefoxNmt",
            FirefoxNmtSourceLanguage = "ja",
            FirefoxNmtOfflineMode = true,
            FirefoxNmtIdleUnloadMinutes = 30,
        };

        var cloned = original.Clone();
        Assert.AreEqual(original.FirefoxNmtModelDir, cloned.FirefoxNmtModelDir);
        Assert.AreEqual(original.FirefoxNmtSourceLanguage, cloned.FirefoxNmtSourceLanguage);
        Assert.AreEqual(original.FirefoxNmtOfflineMode, cloned.FirefoxNmtOfflineMode);
        Assert.AreEqual(original.FirefoxNmtIdleUnloadMinutes, cloned.FirefoxNmtIdleUnloadMinutes);

        var target = new SnipSettings();
        target.CopyFrom(original);
        Assert.AreEqual(original.FirefoxNmtModelDir, target.FirefoxNmtModelDir);
        Assert.AreEqual(original.FirefoxNmtSourceLanguage, target.FirefoxNmtSourceLanguage);
        Assert.AreEqual(original.FirefoxNmtOfflineMode, target.FirefoxNmtOfflineMode);
        Assert.AreEqual(original.FirefoxNmtIdleUnloadMinutes, target.FirefoxNmtIdleUnloadMinutes);
    }

    [TestMethod]
    public void ValidateAndCreateFirefoxNmtWithDefaultSettings()
    {
        var settings = new SnipSettings();
        Assert.IsNull(TranslatorFactory.Validate(settings));

        var translator = TranslatorFactory.Create(settings);
        Assert.IsInstanceOfType<FirefoxNmtTranslator>(translator);
        FirefoxNmtTranslatorCache.Unload();
    }

    [TestMethod]
    public void ValidateRejectsInvalidLanguageForFirefoxNmt()
    {
        var badTarget = new SnipSettings
        {
            TranslatorProvider = TranslatorProvider.FirefoxNmt,
            TargetLanguage = "not a valid language !!!",
        };
        Assert.IsFalse(string.IsNullOrWhiteSpace(TranslatorFactory.Validate(badTarget)));

        var badSource = new SnipSettings
        {
            TranslatorProvider = TranslatorProvider.FirefoxNmt,
            TargetLanguage = "简体中文",
            FirefoxNmtSourceLanguage = "invalid ???",
        };
        Assert.IsFalse(string.IsNullOrWhiteSpace(TranslatorFactory.Validate(badSource)));
    }

    [TestMethod]
    public void ResolveLanguageCodeMapsCommonNamesAndCodes()
    {
        Assert.AreEqual("zh-Hans", FirefoxNmtTranslator.ResolveLanguageCode("简体中文"));
        Assert.AreEqual("zh-Hans", FirefoxNmtTranslator.ResolveLanguageCode("zh-CN"));
        Assert.AreEqual("zh-Hant", FirefoxNmtTranslator.ResolveLanguageCode("繁体中文"));
        Assert.AreEqual("zh-Hant", FirefoxNmtTranslator.ResolveLanguageCode("zh-TW"));
        Assert.AreEqual("en", FirefoxNmtTranslator.ResolveLanguageCode("English"));
        Assert.AreEqual("en", FirefoxNmtTranslator.ResolveLanguageCode("英语"));
        Assert.AreEqual("ja", FirefoxNmtTranslator.ResolveLanguageCode("日本語"));
        Assert.AreEqual("ko", FirefoxNmtTranslator.ResolveLanguageCode("한국어"));
        Assert.AreEqual("fr", FirefoxNmtTranslator.ResolveLanguageCode("fr"));
        Assert.AreEqual("de", FirefoxNmtTranslator.ResolveLanguageCode("德语"));
    }

    [TestMethod]
    public void DetectSourceLanguageDetectsScriptsAccurately()
    {
        Assert.AreEqual("en", FirefoxNmtTranslator.DetectSourceLanguage("Hello world!", "zh-Hans"));
        Assert.AreEqual("zh-Hans", FirefoxNmtTranslator.DetectSourceLanguage("你好世界", "en"));
        Assert.AreEqual("ja", FirefoxNmtTranslator.DetectSourceLanguage("こんにちは世界", "zh-Hans"));
        Assert.AreEqual("ko", FirefoxNmtTranslator.DetectSourceLanguage("안녕하세요", "en"));
        Assert.AreEqual("ru", FirefoxNmtTranslator.DetectSourceLanguage("Привет мир", "en"));
        Assert.AreEqual("de", FirefoxNmtTranslator.DetectSourceLanguage("Straße über", "en"));
        Assert.AreEqual("fr", FirefoxNmtTranslator.DetectSourceLanguage("Bonjour à tous, ça va", "en"));
    }

    [TestMethod]
    public void TranslationMemoryKeyDistinguishesFirefoxNmtSourceLanguage()
    {
        var autoSettings = new SnipSettings { TranslatorProvider = TranslatorProvider.FirefoxNmt, FirefoxNmtSourceLanguage = "auto" };
        var jaSettings = new SnipSettings { TranslatorProvider = TranslatorProvider.FirefoxNmt, FirefoxNmtSourceLanguage = "ja" };

        string k1 = TranslationMemory.BuildProviderKey(autoSettings);
        string k2 = TranslationMemory.BuildProviderKey(jaSettings);
        Assert.IsTrue(k1.StartsWith("v2:firefoxnmt:", StringComparison.Ordinal));
        Assert.AreNotEqual(k1, k2);
    }

    [TestMethod]
    public async Task FirefoxNmtCacheReusesInstanceAndUnloadsCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "fnmt-cache-test-" + Path.GetRandomFileName());
        try
        {
            var t1 = FirefoxNmtTranslatorCache.GetOrCreate(tempDir, "auto", offline: true);
            var t2 = FirefoxNmtTranslatorCache.GetOrCreate(tempDir, "auto", offline: true);
            Assert.AreSame(t1, t2);

            var t3 = FirefoxNmtTranslatorCache.GetOrCreate(tempDir, "en", offline: true);
            Assert.AreNotSame(t1, t3);

            await FirefoxNmtTranslatorCache.UnloadAsync().ConfigureAwait(false);
        }
        finally
        {
            FirefoxNmtTranslatorCache.Unload();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [TestMethod]
    public void MozillaModelManagerEnumeratesAndRemovesInstalledPacks()
    {
        string root = Path.Combine(Path.GetTempPath(), "fnmt-packs-test-" + Path.GetRandomFileName());
        string modelDir = Path.Combine(root, "models");
        string configDir = Path.Combine(root, "config");
        try
        {
            string pairDir = Path.Combine(modelDir, "en_zh-Hans");
            Directory.CreateDirectory(pairDir);
            File.WriteAllBytes(Path.Combine(pairDir, "model.onnx"), [1, 2, 3, 4]);

            using var mgr = new MozillaModelManager(modelDir, configDir, offline: true);
            Assert.IsTrue(mgr.IsLanguagePairInstalled("en", "zh-Hans"));

            var packs = mgr.GetInstalledLanguagePacks();
            Assert.AreEqual(1, packs.Count);
            Assert.AreEqual("en", packs[0].FromLang);
            Assert.AreEqual("zh-Hans", packs[0].ToLang);
            Assert.IsTrue(packs[0].IsOnnxReady);
            Assert.AreEqual(4, packs[0].SizeBytes);

            Assert.IsTrue(mgr.RemoveLanguagePair("en", "zh-Hans"));
            Assert.IsFalse(mgr.IsLanguagePairInstalled("en", "zh-Hans"));
            Assert.AreEqual(0, mgr.GetInstalledLanguagePacks().Count);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
