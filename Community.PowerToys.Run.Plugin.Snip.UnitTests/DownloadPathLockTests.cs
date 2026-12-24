// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class DownloadPathLockTests
{
    private string _root = null!;
    private string _pairDir = null!;

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "snip-dpl-" + Guid.NewGuid().ToString("N"));
        _pairDir = Path.Combine(_root, "en_zh-Hans");
        Directory.CreateDirectory(_pairDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            if (_root != null && Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leftover GUID temp tree: transient AV/indexer locks on
            // the runner must not fail a test that already passed.
        }
    }

    [TestMethod]
    public async Task SamePath_SerializesUntilReleased()
    {
        using IDisposable first = await DownloadPathLock.AcquireAsync(_pairDir, CancellationToken.None);
        Task<IDisposable> second = DownloadPathLock.AcquireAsync(
            _pairDir, TimeSpan.FromSeconds(10), CancellationToken.None);

        Task completed = await Task.WhenAny(second, Task.Delay(200));
        Assert.AreNotSame(second, completed, "second acquisition must wait for the first lease");

        first.Dispose();
        using IDisposable lease = await second;
    }

    [TestMethod]
    public async Task DifferentPaths_DoNotBlockEachOther()
    {
        string other = Path.Combine(_root, "en_ja");
        using IDisposable first = await DownloadPathLock.AcquireAsync(_pairDir, CancellationToken.None);
        using IDisposable second = await DownloadPathLock.AcquireAsync(
            other, TimeSpan.FromSeconds(5), CancellationToken.None);
    }

    [TestMethod]
    public async Task Timeout_ThrowsAndDoesNotLeakTheGate()
    {
        using IDisposable first = await DownloadPathLock.AcquireAsync(_pairDir, CancellationToken.None);

        await Assert.ThrowsExactlyAsync<TimeoutException>(() => DownloadPathLock.AcquireAsync(
            _pairDir, TimeSpan.FromMilliseconds(200), CancellationToken.None));

        first.Dispose();
        // The timed-out waiter must not leave the gate held or the entry
        // corrupted: a fresh acquisition succeeds immediately.
        using IDisposable lease = await DownloadPathLock.AcquireAsync(
            _pairDir, TimeSpan.FromSeconds(5), CancellationToken.None);
    }

    [TestMethod]
    public async Task Cancellation_ThrowsAndDoesNotLeakTheGate()
    {
        using IDisposable first = await DownloadPathLock.AcquireAsync(_pairDir, CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAsync<OperationCanceledException>(() => DownloadPathLock.AcquireAsync(
            _pairDir, TimeSpan.FromSeconds(30), cts.Token));

        first.Dispose();
        using IDisposable lease = await DownloadPathLock.AcquireAsync(
            _pairDir, TimeSpan.FromSeconds(5), CancellationToken.None);
    }

    [TestMethod]
    public async Task FileLockHeldByAnotherHolder_BlocksUntilReleased()
    {
        // Simulate another process: hold the lock file exclusively. The
        // in-process gate is free, so only the cross-process layer can be
        // what blocks (and later admits) the acquisition.
        string lockPath = _pairDir + ".lock";
        using (var foreign = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsExactlyAsync<TimeoutException>(() => DownloadPathLock.AcquireAsync(
                _pairDir, TimeSpan.FromMilliseconds(400), CancellationToken.None));
        }

        using IDisposable lease = await DownloadPathLock.AcquireAsync(
            _pairDir, TimeSpan.FromSeconds(5), CancellationToken.None);
    }

    [TestMethod]
    public async Task ExceptionInsideLease_StillReleases()
    {
        try
        {
            using IDisposable lease = await DownloadPathLock.AcquireAsync(_pairDir, CancellationToken.None);
            throw new InvalidOperationException("simulated download failure");
        }
        catch (InvalidOperationException)
        {
        }

        using IDisposable next = await DownloadPathLock.AcquireAsync(
            _pairDir, TimeSpan.FromSeconds(5), CancellationToken.None);
    }

    [TestMethod]
    public async Task TryAcquire_FailsWhileHeldAndSucceedsAfterRelease()
    {
        using IDisposable first = await DownloadPathLock.AcquireAsync(_pairDir, CancellationToken.None);
        Assert.IsFalse(DownloadPathLock.TryAcquire(_pairDir, out IDisposable? blocked));
        Assert.IsNull(blocked);

        first.Dispose();
        Assert.IsTrue(DownloadPathLock.TryAcquire(_pairDir, out IDisposable? lease));
        lease!.Dispose();
    }
}
