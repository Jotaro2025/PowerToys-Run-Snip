// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Community.PowerToys.Run.Plugin.Snip;
using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class TranslationMemoryTests
{
    private string _path;
    private SnipSettings _settings;

    [TestInitialize]
    public void Setup()
    {
        _path = Path.Combine(Path.GetTempPath(), "snip-tm-" + Guid.NewGuid().ToString("N") + ".json");
        TranslationMemory.SetPathForTests(_path);
        TranslationMemory.Clear();

        _settings = new SnipSettings
        {
            TranslatorProvider = TranslatorProvider.FirefoxNmt,
            FirefoxNmtSourceLanguage = "auto",
            TargetLanguage = "简体中文",
        };
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            TranslationMemory.Clear();
        }
        finally
        {
            // The static override must reset even if Clear throws, or
            // the next class inherits this test's temp cache path.
            TranslationMemory.SetPathForTests(null);
        }

        try
        {
            if (_path != null && File.Exists(_path))
            {
                File.Delete(_path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leftover temp file must not fail a passed test.
        }
    }

    [TestMethod]
    public void StoreAndLookup_RoundTripsExactPairs()
    {
        string key = TranslationMemory.BuildProviderKey(_settings);

        TranslationMemory.Store(["hello", "world"], ["你好", "世界"], key, "简体中文");

        var found = TranslationMemory.Lookup(["hello", "world", "missing"], key, "简体中文");
        Assert.AreEqual("你好", found[0]);
        Assert.AreEqual("世界", found[1]);
        Assert.IsNull(found[2]);
        Assert.AreEqual(2, TranslationMemory.Count);
    }

    [TestMethod]
    public void Lookup_IsIsolatedByProviderModelAndTarget()
    {
        string key = TranslationMemory.BuildProviderKey(_settings);
        TranslationMemory.Store(["hello"], ["你好"], key, "简体中文");

        Assert.IsNull(TranslationMemory.Lookup(["hello"], key + "x", "简体中文")[0], "provider/model key must isolate");
        Assert.IsNull(TranslationMemory.Lookup(["hello"], key, "English")[0], "target language must isolate");

        var other = new SnipSettings { TranslatorProvider = TranslatorProvider.FirefoxNmt, FirefoxNmtSourceLanguage = "ja" };
        Assert.IsNull(TranslationMemory.Lookup(["hello"], TranslationMemory.BuildProviderKey(other), "简体中文")[0]);
    }

    [TestMethod]
    public void Store_SkipsEmptyAndUntranslatedFallbacks()
    {
        string key = TranslationMemory.BuildProviderKey(_settings);

        TranslationMemory.Store(["same", "blank", "ok"], ["same", string.Empty, "好"], key, "简体中文");

        Assert.AreEqual(1, TranslationMemory.Count);
        Assert.IsNull(TranslationMemory.Lookup(["same"], key, "简体中文")[0]);
        Assert.IsNull(TranslationMemory.Lookup(["blank"], key, "简体中文")[0]);
        Assert.AreEqual("好", TranslationMemory.Lookup(["ok"], key, "简体中文")[0]);
    }

    [TestMethod]
    public void Flush_PersistsAcrossReload()
    {
        string key = TranslationMemory.BuildProviderKey(_settings);
        TranslationMemory.Store(["persisted"], ["已保存"], key, "简体中文");
        TranslationMemory.Flush();
        Assert.IsTrue(File.Exists(_path));

        // Redirect to the same file to drop the in-memory dictionary.
        TranslationMemory.SetPathForTests(_path);

        Assert.AreEqual("已保存", TranslationMemory.Lookup(["persisted"], key, "简体中文")[0]);
    }

    [TestMethod]
    public void Clear_RemovesEntriesAndFile()
    {
        string key = TranslationMemory.BuildProviderKey(_settings);
        TranslationMemory.Store(["x"], ["叉"], key, "简体中文");
        TranslationMemory.Flush();
        Assert.IsTrue(File.Exists(_path));

        TranslationMemory.Clear();

        Assert.AreEqual(0, TranslationMemory.Count);
        Assert.IsFalse(File.Exists(_path));
    }

    [TestMethod]
    public void Store_TrimsToMaxEntries()
    {
        string key = TranslationMemory.BuildProviderKey(_settings);
        var sources = Enumerable.Range(0, TranslationMemory.MaxEntries + 25)
            .Select(i => "source-" + i)
            .ToList();
        var values = sources.Select(s => "T:" + s).ToList();

        TranslationMemory.Store(sources, values, key, "简体中文");

        Assert.AreEqual(TranslationMemory.MaxEntries, TranslationMemory.Count);
        Assert.AreEqual("T:source-0", TranslationMemory.Lookup(["source-0"], key, "简体中文")[0]);
    }

    [TestMethod]
    public void BuildProviderKey_ChangesWithSourceLanguage()
    {
        var auto = new SnipSettings { TranslatorProvider = TranslatorProvider.FirefoxNmt, FirefoxNmtSourceLanguage = "auto" };
        var ja = new SnipSettings { TranslatorProvider = TranslatorProvider.FirefoxNmt, FirefoxNmtSourceLanguage = "ja" };
        Assert.AreNotEqual(TranslationMemory.BuildProviderKey(auto), TranslationMemory.BuildProviderKey(ja));

        var off = new SnipSettings { TranslatorProvider = TranslatorProvider.Off };
        Assert.AreEqual("off", TranslationMemory.BuildProviderKey(off));
    }

    [TestMethod]
    public void Clear_DiscardsScheduledWritesAndCleanFlushDoesNotRecreateFile()
    {
        string key = TranslationMemory.BuildProviderKey(_settings);
        TranslationMemory.Store(["hello"], ["你好"], key, "zh");
        TranslationMemory.ScheduleFlush();
        TranslationMemory.Clear();
        TranslationMemory.Flush();
        Assert.IsFalse(File.Exists(_path));
        Assert.IsNull(TranslationMemory.Lookup(["hello"], key, "zh")[0]);
    }

    [TestMethod]
    public void Flush_WritesHashedKeysAndEncryptedValuesOnly()
    {
        string key = TranslationMemory.BuildProviderKey(_settings);
        TranslationMemory.Store(["secret source text"], ["秘密译文"], key, "简体中文");
        TranslationMemory.Flush();

        string file = File.ReadAllText(_path);
        Assert.IsFalse(file.Contains("secret source text"), "source text must not be recoverable from disk");
        Assert.IsFalse(file.Contains("秘密译文"), "translation must not be plaintext on disk");
        StringAssert.Contains(file, "hmac256:");
        Assert.IsFalse(file.Contains("sha256:"), "new keys must be salted, not plain SHA-256");
        StringAssert.Contains(file, "dpapi:tm:v1:");

        // The per-install salt is persisted DPAPI-encrypted next to the cache.
        string saltFile = File.ReadAllText(_path + ".salt");
        StringAssert.StartsWith(saltFile, "dpapi:tm-salt:v1:");

        TranslationMemory.SetPathForTests(_path);
        Assert.AreEqual("秘密译文", TranslationMemory.Lookup(["secret source text"], key, "简体中文")[0]);
    }

    [TestMethod]
    public void LegacyPlaintextFile_IsMigratedAndRewrittenProtected()
    {
        string key = TranslationMemory.BuildProviderKey(_settings);
        long now = DateTime.UtcNow.Ticks;
        var legacy = new[]
        {
            new
            {
                Key = key.Length + "|" + key + "|" + "简体中文".Length + "|简体中文|hello",
                Value = "你好",
                LastUsedUtcTicks = now,
            },
        };
        File.WriteAllText(_path, JsonSerializer.Serialize(legacy));
        TranslationMemory.SetPathForTests(_path);

        Assert.AreEqual("你好", TranslationMemory.Lookup(["hello"], key, "简体中文")[0]);

        TranslationMemory.Flush();
        string file = File.ReadAllText(_path);
        Assert.IsFalse(file.Contains("hello"), "legacy plaintext key must be hashed after migration");
        Assert.IsFalse(file.Contains("你好"), "legacy plaintext value must be encrypted after migration");
    }

    [TestMethod]
    public void ExpiredLegacyEntries_AreDroppedOnLoad()
    {
        string key = TranslationMemory.BuildProviderKey(_settings);
        long stale = DateTime.UtcNow.AddDays(-31).Ticks;
        var legacy = new[]
        {
            new
            {
                Key = key.Length + "|" + key + "|" + "简体中文".Length + "|简体中文|old",
                Value = "旧",
                LastUsedUtcTicks = stale,
            },
        };
        File.WriteAllText(_path, JsonSerializer.Serialize(legacy));
        TranslationMemory.SetPathForTests(_path);

        Assert.IsNull(TranslationMemory.Lookup(["old"], key, "简体中文")[0], "entries idle past the TTL must expire");
        Assert.AreEqual(0, TranslationMemory.Count);
    }

    [TestMethod]
    public void LegacyUnsaltedSha256Key_IsLookedUpAndRekeyedSalted()
    {
        string key = TranslationMemory.BuildProviderKey(_settings);
        long now = DateTime.UtcNow.Ticks;
        string composite = key.Length + "|" + key + "|" + "简体中文".Length + "|简体中文|hello";
        string legacyKey = "sha256:" + Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(composite)));
        var legacy = new[]
        {
            new
            {
                Key = legacyKey,
                Value = "你好",
                CreatedUtcTicks = now,
                LastUsedUtcTicks = now,
            },
        };
        File.WriteAllText(_path, JsonSerializer.Serialize(legacy));
        TranslationMemory.SetPathForTests(_path);

        Assert.AreEqual("你好", TranslationMemory.Lookup(["hello"], key, "简体中文")[0]);

        TranslationMemory.Flush();
        string file = File.ReadAllText(_path);
        StringAssert.Contains(file, "hmac256:");
        Assert.IsFalse(file.Contains("sha256:"), "legacy unsalted key must be re-keyed on hit");
        Assert.IsFalse(file.Contains("你好"), "legacy plaintext value must be encrypted after migration");

        TranslationMemory.SetPathForTests(_path);
        Assert.AreEqual("你好", TranslationMemory.Lookup(["hello"], key, "简体中文")[0]);
    }

    [TestMethod]
    public void EncryptionFailure_DeletesLegacyPlaintextFileButKeepsEntries()
    {
        string key = TranslationMemory.BuildProviderKey(_settings);
        long now = DateTime.UtcNow.Ticks;
        var legacy = new[]
        {
            new
            {
                Key = key.Length + "|" + key + "|" + "简体中文".Length + "|简体中文|hello",
                Value = "你好",
                LastUsedUtcTicks = now,
            },
        };
        File.WriteAllText(_path, JsonSerializer.Serialize(legacy));
        TranslationMemory.SetPathForTests(_path);
        Assert.AreEqual("你好", TranslationMemory.Lookup(["hello"], key, "简体中文")[0]);

        TranslationMemory.ForceEncryptionFailureForTests = true;
        try
        {
            TranslationMemory.Flush();
        }
        finally
        {
            TranslationMemory.ForceEncryptionFailureForTests = false;
        }

        Assert.IsFalse(File.Exists(_path), "legacy plaintext must not linger when the protected rewrite fails");
        Assert.AreEqual("你好", TranslationMemory.Lookup(["hello"], key, "简体中文")[0], "entries stay in memory");

        // Once encryption works again the cache is rewritten protected.
        TranslationMemory.Flush();
        Assert.IsTrue(File.Exists(_path));
        Assert.IsFalse(File.ReadAllText(_path).Contains("你好"));
    }

    [TestMethod]
    public void EncryptionFailure_KeepsAlreadyProtectedFile()
    {
        string key = TranslationMemory.BuildProviderKey(_settings);
        TranslationMemory.Store(["hello"], ["你好"], key, "简体中文");
        TranslationMemory.Flush();
        Assert.IsTrue(File.Exists(_path));

        TranslationMemory.Store(["world"], ["世界"], key, "简体中文");
        TranslationMemory.ForceEncryptionFailureForTests = true;
        try
        {
            TranslationMemory.Flush();
        }
        finally
        {
            TranslationMemory.ForceEncryptionFailureForTests = false;
        }

        Assert.IsTrue(File.Exists(_path), "an already-protected cache file must survive a failed flush");
    }

    [TestMethod]
    public void Clear_RemovesSaltFile()
    {
        string key = TranslationMemory.BuildProviderKey(_settings);
        TranslationMemory.Store(["hello"], ["你好"], key, "简体中文");
        TranslationMemory.Flush();
        Assert.IsTrue(File.Exists(_path + ".salt"));

        TranslationMemory.Clear();

        Assert.IsFalse(File.Exists(_path + ".salt"), "clear rotates the salt");
    }
}
