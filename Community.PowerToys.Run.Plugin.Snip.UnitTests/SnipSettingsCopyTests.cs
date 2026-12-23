// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Linq;
using System.Reflection;

using Community.PowerToys.Run.Plugin.Snip;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Clone must cover every option and CopyFrom every user option (the
/// hidden editor-owned RecentColors/LastSelection are deliberately
/// excluded from CopyFrom so a stale settings draft cannot roll them
/// back): a property added to <see cref="SnipSettings"/> but forgotten in
/// one of the hand-written copy lists silently resets (or fails to
/// apply) that setting. Reflection over all writable properties keeps
/// the lists honest as options are added.
/// </summary>
[TestClass]
public sealed class SnipSettingsCopyTests
{
    [TestMethod]
    public void CloneCopiesEveryProperty()
    {
        var original = NonDefaultSettings();

        var clone = original.Clone();

        AssertAllPropertiesEqual(original, clone);
    }

    [TestMethod]
    public void CopyFromCopiesEveryUserProperty()
    {
        var original = NonDefaultSettings();
        var target = new SnipSettings
        {
            RecentColors = "#112233",
            LastSelection = "live-selection",
        };

        target.CopyFrom(original);

        AssertAllPropertiesEqual(original, target, except: ["RecentColors", "LastSelection"]);

        // Hidden editor-owned options keep the live values, not the
        // draft snapshot's.
        Assert.AreEqual("#112233", target.RecentColors);
        Assert.AreEqual("live-selection", target.LastSelection);
    }

    private static SnipSettings NonDefaultSettings()
    {
        var settings = new SnipSettings();
        foreach (var property in WritableProperties())
        {
            property.SetValue(settings, NonDefaultValue(property));
        }

        return settings;
    }

    private static void AssertAllPropertiesEqual(
        SnipSettings expected,
        SnipSettings actual,
        string[] except = null)
    {
        foreach (var property in WritableProperties())
        {
            if (except != null && except.Contains(property.Name))
            {
                continue;
            }

            Assert.AreEqual(
                property.GetValue(expected),
                property.GetValue(actual),
                $"property {property.Name} was not copied");
        }
    }

    private static PropertyInfo[] WritableProperties()
        => typeof(SnipSettings)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite)
            .ToArray();

    private static object NonDefaultValue(PropertyInfo property)
    {
        var type = property.PropertyType;
        if (type == typeof(string))
        {
            return "value-" + property.Name;
        }

        if (type == typeof(bool))
        {
            // Flip whatever the default is so a missed copy is visible.
            return !(bool)property.GetValue(new SnipSettings());
        }

        if (type == typeof(int))
        {
            return (int)property.GetValue(new SnipSettings()) + 4242;
        }

        if (type == typeof(double))
        {
            return (double)property.GetValue(new SnipSettings()) + 42.5;
        }

        if (type.IsEnum)
        {
            object fallback = property.GetValue(new SnipSettings());
            foreach (object value in Enum.GetValues(type))
            {
                if (!value.Equals(fallback))
                {
                    return value;
                }
            }

            throw new NotSupportedException($"Enum {type.Name} has a single value.");
        }

        throw new NotSupportedException(
            $"Add a non-default test value for {property.Name} ({type.Name}).");
    }
}
