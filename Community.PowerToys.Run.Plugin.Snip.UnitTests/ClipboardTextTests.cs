// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Text;

using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

/// <summary>
/// Pure-logic parts of <see cref="ClipboardService.CopyText"/>: the
/// CF_UNICODETEXT payload and the history/cloud exclusion format names.
/// The clipboard transaction itself is not exercised (it would clobber the
/// developer's real clipboard).
/// </summary>
[TestClass]
public class ClipboardTextTests
{
    [TestMethod]
    public void BuildUnicodeTextBytesIsUtf16LeWithNulTerminator()
    {
        byte[] bytes = ClipboardService.BuildUnicodeTextBytes("Ab");

        CollectionAssert.AreEqual(new byte[] { (byte)'A', 0, (byte)'b', 0, 0, 0 }, bytes);
    }

    [TestMethod]
    public void BuildUnicodeTextBytesRoundTripsCjkAndSurrogatePairs()
    {
        const string text = "翻译 token 😀";

        byte[] bytes = ClipboardService.BuildUnicodeTextBytes(text);

        Assert.AreEqual((text.Length + 1) * 2, bytes.Length);
        Assert.AreEqual(0, bytes[^2]);
        Assert.AreEqual(0, bytes[^1]);
        Assert.AreEqual(text, Encoding.Unicode.GetString(bytes, 0, bytes.Length - 2));
    }

    [TestMethod]
    public void BuildUnicodeTextBytesEmptyIsJustTheTerminator()
    {
        CollectionAssert.AreEqual(new byte[] { 0, 0 }, ClipboardService.BuildUnicodeTextBytes(string.Empty));
    }

    [TestMethod]
    public void BuildUnicodeTextBytesNullThrows()
    {
        Assert.ThrowsException<ArgumentNullException>(() => ClipboardService.BuildUnicodeTextBytes(null!));
    }

    [TestMethod]
    public void ExclusionFormatNamesAreTheDocumentedRegisteredNames()
    {
        CollectionAssert.AreEqual(
            new[]
            {
                "ExcludeClipboardContentFromMonitorProcessing",
                "CanIncludeInClipboardHistory",
                "CanUploadToCloudClipboard",
            },
            ClipboardService.ExclusionFormatNames);
    }
}
