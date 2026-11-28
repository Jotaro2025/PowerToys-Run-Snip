// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Recoverable replacement of verified download caches. Caller holds the path lock.</summary>
internal static class DownloadCacheTransaction
{
    internal const string BackupSuffix = ".previous";
    internal const string ReadySuffix = ".ready";

    public static void RecoverFile(string target)
    {
        string backup = target + BackupSuffix;
        if (!File.Exists(target) && File.Exists(backup))
        {
            File.Move(backup, target);
            return;
        }

        // A leftover backup next to a complete target is dead weight (600 MB
        // for the GGUF); its only consumer is a future CommitFile replace.
        TryDeleteFile(backup);
    }

    public static void CommitFile(string verifiedSource, string target)
    {
        if (File.Exists(target))
        {
            File.Replace(verifiedSource, target, target + BackupSuffix);
            TryDeleteFile(target + BackupSuffix);
        }
        else
        {
            File.Move(verifiedSource, target);
        }
    }

    public static void RecoverDirectory(string target, Func<string, bool> isComplete)
    {
        string backup = target + BackupSuffix;
        string staging = target + ".staging";
        if (!Directory.Exists(target))
        {
            if (Directory.Exists(backup))
            {
                Directory.Move(backup, target);
            }
            else if (File.Exists(staging + ReadySuffix) && isComplete(staging))
            {
                Directory.Move(staging, target);
            }
        }

        if (isComplete(target))
        {
            TryDeleteDirectory(backup);
            TryDeleteFile(staging + ReadySuffix);

            // No download is in flight under the path lock, so any staging
            // content is stale once the target verifies complete.
            TryDeleteDirectory(staging);
        }
    }

    public static void CommitDirectory(string staging, string target)
    {
        string backup = target + BackupSuffix;

        // The marker is written only after package hash and extracted layout validation.
        File.WriteAllText(staging + ReadySuffix, "verified");
        if (Directory.Exists(target))
        {
            // Failure here keeps the active directory intact.
            if (Directory.Exists(backup))
            {
                Directory.Delete(backup, recursive: true);
            }

            Directory.Move(target, backup);
        }

        try
        {
            Directory.Move(staging, target);
        }
        catch
        {
            if (!Directory.Exists(target) && Directory.Exists(backup))
            {
                Directory.Move(backup, target);
            }

            throw;
        }

        TryDeleteDirectory(backup);
        TryDeleteFile(staging + ReadySuffix);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover backup is safe and can be recovered on the next run.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Do not turn a completed installation into a failure during cleanup.
        }
    }
}
