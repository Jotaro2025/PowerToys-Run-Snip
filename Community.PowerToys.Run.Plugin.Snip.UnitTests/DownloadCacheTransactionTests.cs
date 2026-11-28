// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Community.PowerToys.Run.Plugin.Snip.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Community.PowerToys.Run.Plugin.Snip.UnitTests;

[TestClass]
public class DownloadCacheTransactionTests
{
    private string _root;

    [TestInitialize]
    public void Init()
    {
        _root = Path.Combine(Path.GetTempPath(), "snip-transaction-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task SamePathWaitsAndCancelledWaiterDoesNotReleaseOwner()
    {
        string path = Path.Combine(_root, "model");
        using var owner = await DownloadPathLock.AcquireAsync(path, CancellationToken.None);
        using var cancelled = new CancellationTokenSource();
        var waiting = DownloadPathLock.AcquireAsync(Path.Combine(_root, ".", "model"), cancelled.Token);
        Assert.IsFalse(waiting.IsCompleted);
        cancelled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => waiting);
        var next = DownloadPathLock.AcquireAsync(path, CancellationToken.None);
        Assert.IsFalse(next.IsCompleted);
        using var other = await DownloadPathLock.AcquireAsync(path + "-other", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));
        owner.Dispose();
        using var acquired = await next.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [TestMethod]
    public void FileCommitReplacesOldDataAndRetainsOldDataOnFailure()
    {
        string target = Path.Combine(_root, "model");
        string staging = target + ".downloading";
        File.WriteAllText(target, "old");
        File.WriteAllText(staging, "verified-new");
        DownloadCacheTransaction.CommitFile(staging, target);
        Assert.AreEqual("verified-new", File.ReadAllText(target));
        Assert.IsFalse(File.Exists(staging));
        Assert.ThrowsExactly<FileNotFoundException>(() => DownloadCacheTransaction.CommitFile(staging, target));
        Assert.AreEqual("verified-new", File.ReadAllText(target));
    }

    [TestMethod]
    public void FileRecoveryRestoresBackupWithoutOverwritingExistingTarget()
    {
        string target = Path.Combine(_root, "model");
        File.WriteAllText(target + DownloadCacheTransaction.BackupSuffix, "old");
        DownloadCacheTransaction.RecoverFile(target);
        Assert.AreEqual("old", File.ReadAllText(target));
        File.WriteAllText(target + DownloadCacheTransaction.BackupSuffix, "older");
        DownloadCacheTransaction.RecoverFile(target);
        Assert.AreEqual("old", File.ReadAllText(target));
    }

    [TestMethod]
    public void FileRecoveryCleansStaleBackupWhenTargetExists()
    {
        string target = Path.Combine(_root, "model");
        File.WriteAllText(target, "current");
        File.WriteAllText(target + DownloadCacheTransaction.BackupSuffix, "stale");
        DownloadCacheTransaction.RecoverFile(target);
        Assert.AreEqual("current", File.ReadAllText(target));
        Assert.IsFalse(File.Exists(target + DownloadCacheTransaction.BackupSuffix));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DirectoryRecoveryRequiresVerificationMarker(bool verified)
    {
        string target = Path.Combine(_root, "ocr");
        string staging = target + ".staging";
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "asset"), "new");
        if (verified)
        {
            File.WriteAllText(staging + DownloadCacheTransaction.ReadySuffix, "verified");
        }

        DownloadCacheTransaction.RecoverDirectory(target, p => File.Exists(Path.Combine(p, "asset")));
        Assert.AreEqual(verified, Directory.Exists(target));
        Assert.AreEqual(!verified, Directory.Exists(staging));
    }

    [TestMethod]
    public void DirectoryRecoveryAfterOldRenameRestoresOldCache()
    {
        string target = Path.Combine(_root, "ocr");
        string backup = target + DownloadCacheTransaction.BackupSuffix;
        Directory.CreateDirectory(backup);
        File.WriteAllText(Path.Combine(backup, "asset"), "old");
        DownloadCacheTransaction.RecoverDirectory(target, p => File.Exists(Path.Combine(p, "asset")));
        Assert.AreEqual("old", File.ReadAllText(Path.Combine(target, "asset")));
    }

    [TestMethod]
    public void DirectoryRecoveryRemovesLeftoverStagingOnceTargetComplete()
    {
        string target = Path.Combine(_root, "ocr");
        string staging = target + ".staging";
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "asset"), "restored");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "asset"), "verified-new");
        File.WriteAllText(staging + DownloadCacheTransaction.ReadySuffix, "verified");

        DownloadCacheTransaction.RecoverDirectory(target, p => File.Exists(Path.Combine(p, "asset")));
        Assert.IsFalse(Directory.Exists(staging));
        Assert.IsFalse(File.Exists(staging + DownloadCacheTransaction.ReadySuffix));
    }

    [TestMethod]
    public void DirectoryCommitFailureRollsBackOldCache()
    {
        string target = Path.Combine(_root, "ocr");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "asset"), "old");
        Assert.ThrowsExactly<DirectoryNotFoundException>(
            () => DownloadCacheTransaction.CommitDirectory(target + ".missing", target));
        Assert.AreEqual("old", File.ReadAllText(Path.Combine(target, "asset")));
    }

    [TestMethod]
    public async Task HashCancellationPreservesPartial()
    {
        string path = Path.Combine(_root, "model.downloading");
        await File.WriteAllBytesAsync(path, new byte[1024]);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => HyMtModelDownloader.FinalizePartialAsync(path, "test", 1, cancelled.Token));
        Assert.AreEqual(1024L, new FileInfo(path).Length);
    }
}
