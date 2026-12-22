// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Community.PowerToys.Run.Plugin.Snip.Properties;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Documents the Settings UI limitation: PowerToys Run AdditionalOptions cannot
/// dynamically hide engine-specific fields, so we rely on label prefixes.
/// </summary>
[TestClass]
public class SettingsFoldTests
{
    [TestMethod]
    public void FirefoxNmtOptionLabels_UseFirefoxNmtPrefix()
    {
        Assert.IsTrue(Resources.opt_tr_fnmt_dir_label.StartsWith("Firefox NMT ·", System.StringComparison.Ordinal));
        Assert.IsTrue(Resources.opt_tr_fnmt_src_label.StartsWith("Firefox NMT ·", System.StringComparison.Ordinal));
        Assert.IsTrue(Resources.opt_tr_fnmt_offline_label.StartsWith("Firefox NMT ·", System.StringComparison.Ordinal));
        Assert.IsTrue(Resources.opt_tr_fnmt_idle_label.StartsWith("Firefox NMT ·", System.StringComparison.Ordinal));
    }

    [TestMethod]
    public void TranslatorProviderDescription_MentionsFirefoxNmt()
    {
        StringAssert.Contains(Resources.opt_tr_provider_desc, "Firefox NMT");
    }
}
