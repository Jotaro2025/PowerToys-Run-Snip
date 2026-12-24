// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Resources;
using System.Text.RegularExpressions;

using Community.PowerToys.Run.Plugin.Snip.Properties;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Guard: the neutral (en-US) and zh-CN resource sets must carry exactly
/// the same keys with non-empty values, so a string added to one language
/// cannot silently fall back (or go missing) in the other. Also pins
/// format-placeholder parity (a zh string dropping {0} would silently
/// lose substituted text at runtime), that every strongly-typed
/// Resources property actually resolves in both cultures (a Designer
/// entry with no .resx key returns null at runtime, which key-set parity
/// alone cannot see), and that no zh value is an untranslated copy of
/// the English one outside a small allowlist.
/// </summary>
[TestClass]
public sealed class ResourceParityTests
{
    private static Dictionary<string, string> LoadSet(CultureInfo culture)
    {
        ResourceSet? set = Resources.ResourceManager.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
        Assert.IsNotNull(set, $"no resource set for {culture.Name}");
        var values = new Dictionary<string, string>(System.StringComparer.Ordinal);
        foreach (DictionaryEntry entry in set)
        {
            values[(string)entry.Key] = entry.Value as string ?? string.Empty;
        }

        return values;
    }

    [TestMethod]
    public void EnglishAndChineseResourceKeysMatchExactly()
    {
        var english = LoadSet(CultureInfo.InvariantCulture);
        var chinese = LoadSet(new CultureInfo("zh-CN"));

        Assert.IsNotEmpty(english);
        CollectionAssert.AreEquivalent(
            english.Keys.ToArray(),
            chinese.Keys.ToArray(),
            "en/zh resource key sets diverged; add the missing key to both .resx files");
    }

    [TestMethod]
    public void FormatPlaceholdersMatchBetweenLanguages()
    {
        var english = LoadSet(CultureInfo.InvariantCulture);
        var chinese = LoadSet(new CultureInfo("zh-CN"));

        foreach (string key in english.Keys)
        {
            Assert.IsTrue(
                chinese.TryGetValue(key, out string? chineseValue),
                $"resource '{key}' missing in zh-CN");
            CollectionAssert.AreEquivalent(
                Placeholders(english[key]),
                Placeholders(chineseValue ?? string.Empty),
                $"resource '{key}' placeholders diverged between en and zh-CN");
        }
    }

    private static string[] Placeholders(string value)
    {
        // Strip escaped braces first and allow alignment ({0,-10}):
        // both are valid format items the naive pattern misread.
        string stripped = value
            .Replace("{{", string.Empty, StringComparison.Ordinal)
            .Replace("}}", string.Empty, StringComparison.Ordinal);
        return Regex.Matches(stripped, @"\{(\d+)(?:,[^}:]*)?(?::[^}]*)?\}")
            .Select(match => match.Groups[1].Value)
            .ToArray();
    }

    [TestMethod]
    public void EveryDesignerPropertyResolvesInBothLanguages()
    {
        var properties = typeof(Resources)
            .GetProperties(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(property => property.PropertyType == typeof(string))
            .ToArray();
        Assert.IsNotEmpty(properties);

        CultureInfo previous = Resources.Culture;
        try
        {
            foreach (var culture in new[] { CultureInfo.InvariantCulture, new CultureInfo("zh-CN") })
            {
                Resources.Culture = culture;
                foreach (var property in properties)
                {
                    string? value = (string?)property.GetValue(null);
                    Assert.IsFalse(
                        string.IsNullOrWhiteSpace(value),
                        $"Resources.{property.Name} resolved empty for {culture.Name}; Designer/.resx drift");
                }
            }
        }
        finally
        {
            Resources.Culture = previous;
        }
    }

    [TestMethod]
    public void ChineseValuesAreNotUntranslatedCopiesOfEnglish()
    {
        // Identical in both languages by design: a file-dialog filter
        // (format names/extensions only) and a proper noun.
        var allowlist = new HashSet<string>(StringComparer.Ordinal)
        {
            "save_dialog_filter",
            "settings_about_github",
        };
        var english = LoadSet(CultureInfo.InvariantCulture);
        var chinese = LoadSet(new CultureInfo("zh-CN"));

        foreach (string key in english.Keys)
        {
            if (allowlist.Contains(key))
            {
                continue;
            }

            Assert.AreNotEqual(
                english[key],
                chinese[key],
                $"resource '{key}' is identical in en and zh-CN; untranslated?");
        }
    }

    [TestMethod]
    public void NoResourceValueIsEmptyInEitherLanguage()
    {
        foreach (var culture in new[] { CultureInfo.InvariantCulture, new CultureInfo("zh-CN") })
        {
            foreach (var (key, value) in LoadSet(culture))
            {
                Assert.IsFalse(
                    string.IsNullOrWhiteSpace(value),
                    $"resource '{key}' is empty for {culture.Name}");
            }
        }
    }
}
