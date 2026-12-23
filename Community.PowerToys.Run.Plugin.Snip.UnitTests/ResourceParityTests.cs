// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;

using Community.PowerToys.Run.Plugin.Snip.Properties;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Guard: the neutral (en-US) and zh-CN resource sets must carry exactly
/// the same keys with non-empty values, so a string added to one language
/// cannot silently fall back (or go missing) in the other.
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
