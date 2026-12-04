// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Community.PowerToys.Run.Plugin.Snip.Models;
using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class TranslatorFactoryTests
{
    [TestMethod]
    public void ValidateReportsOffProvider()
    {
        var error = TranslatorFactory.Validate(new SnipSettings { TranslatorProvider = TranslatorProvider.Off });
        Assert.IsFalse(string.IsNullOrWhiteSpace(error));
    }

    [TestMethod]
    public void ValidateAcceptsFirefoxNmtDefault()
    {
        var error = TranslatorFactory.Validate(new SnipSettings
        {
            TranslatorProvider = TranslatorProvider.FirefoxNmt,
            TargetLanguage = "简体中文",
        });
        Assert.IsNull(error);
    }

    [TestMethod]
    public void ValidateRejectsFirefoxNmtWithoutTargetLanguage()
    {
        var error = TranslatorFactory.Validate(new SnipSettings
        {
            TranslatorProvider = TranslatorProvider.FirefoxNmt,
            TargetLanguage = string.Empty,
        });
        Assert.IsFalse(string.IsNullOrWhiteSpace(error));
    }
}
