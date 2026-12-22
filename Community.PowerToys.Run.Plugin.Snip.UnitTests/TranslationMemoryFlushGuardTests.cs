// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;

using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class TranslationMemoryFlushGuardTests
{
    [TestMethod]
    public void RunFlushGuarded_SwallowsFlushExceptions()
    {
        // The flush timer callback runs on a timer thread, where an
        // unhandled exception would terminate the host process. The guard
        // used by that callback must never throw, whatever Flush hits.
        TranslationMemory.RunFlushGuarded(
            () => throw new InvalidOperationException("simulated flush failure"));
        TranslationMemory.RunFlushGuarded(
            () => throw new OutOfMemoryException("simulated flush failure"));
    }

    [TestMethod]
    public void RunFlushGuarded_RunsTheFlush()
    {
        bool ran = false;
        TranslationMemory.RunFlushGuarded(() => ran = true);
        Assert.IsTrue(ran);
    }
}
