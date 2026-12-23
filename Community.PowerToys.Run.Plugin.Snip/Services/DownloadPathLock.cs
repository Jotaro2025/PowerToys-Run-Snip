// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Serializes cache transactions by normalized path, both within this
/// process and across processes.
/// </summary>
/// <remarks>
/// Two layers, always acquired in this order:
/// <list type="number">
/// <item>an in-process gate keyed by the normalized path, so concurrent
/// callers in this process queue instead of spinning on the file lock
/// (a second <see cref="FileShare.None"/> open fails even in-process);</item>
/// <item>an OS file lock on <c>&lt;path&gt;.lock</c> held open for the
/// lease's lifetime, so other processes (e.g. the settings window and the
/// Run plugin) cannot download/convert into the same directory at once.
/// The OS releases it if the holder crashes, so a leftover lock file is
/// harmless and is deliberately never deleted (deleting it would race a
/// waiter that just opened it).</item>
/// </list>
/// The lock is not reentrant: acquiring the same path again while holding
/// it waits until the timeout. Acquisition is bounded by
/// <see cref="DefaultTimeout"/> unless overridden, and the lease releases
/// both layers on dispose, including when the guarded work throws.
/// </remarks>
internal static class DownloadPathLock
{
    /// <summary>
    /// Upper bound for one acquisition. A holder may legitimately download
    /// several model files (each request is capped by the HTTP timeout)
    /// and then convert, so this is generous; it only stops a waiter from
    /// hanging forever behind a wedged holder.
    /// </summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly object Sync = new();
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);

    public static Task<IDisposable> AcquireAsync(string path, CancellationToken cancellationToken)
        => AcquireAsync(path, DefaultTimeout, cancellationToken);

    internal static async Task<IDisposable> AcquireAsync(
        string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        string key = Normalize(path);
        var elapsed = Stopwatch.StartNew();

        Entry entry = RentEntry(key);
        bool gateHeld = false;
        try
        {
            // Layer 1: in-process gate, bounded by the same deadline.
            TimeSpan remaining = timeout - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero
                || !await entry.WaitAsync(remaining, cancellationToken).ConfigureAwait(false))
            {
                throw new TimeoutException(
                    $"Timed out after {timeout} waiting for the download lock for '{key}'.");
            }

            gateHeld = true;

            // Layer 2: cross-process file lock.
            FileStream stream = await AcquireFileLockAsync(key, timeout, elapsed, cancellationToken)
                .ConfigureAwait(false);
            return new Lease(key, entry, stream);
        }
        catch
        {
            Release(key, entry, gateHeld);
            throw;
        }
    }

    /// <summary>
    /// Non-blocking acquisition for synchronous callers (e.g. deleting a
    /// language pack): returns false instead of waiting when another
    /// in-process or cross-process holder is active.
    /// </summary>
    internal static bool TryAcquire(string path, out IDisposable? lease)
    {
        string key = Normalize(path);
        Entry entry = RentEntry(key);
        if (!entry.TryWait())
        {
            Release(key, entry, acquired: false);
            lease = null;
            return false;
        }

        try
        {
            FileStream? stream = TryOpenLockFile(key);
            if (stream is null)
            {
                Release(key, entry, acquired: true);
                lease = null;
                return false;
            }

            lease = new Lease(key, entry, stream);
            return true;
        }
        catch
        {
            Release(key, entry, acquired: true);
            throw;
        }
    }

    /// <summary>
    /// Blocking acquisition for synchronous callers: polls
    /// <see cref="TryAcquire"/> until <paramref name="timeout"/> elapses,
    /// returning null instead of throwing on timeout so best-effort work
    /// (cache flush/clear) can defer to a later attempt.
    /// </summary>
    internal static IDisposable? AcquireBlocking(string path, TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            if (TryAcquire(path, out IDisposable? lease))
            {
                return lease;
            }

            if (elapsed.Elapsed >= timeout)
            {
                return null;
            }

            Thread.Sleep(timeout - elapsed.Elapsed > PollInterval
                ? PollInterval
                : timeout - elapsed.Elapsed);
        }
    }

    private static string Normalize(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static Entry RentEntry(string key)
    {
        lock (Sync)
        {
            if (!Entries.TryGetValue(key, out Entry? entry))
            {
                entry = new Entry();
                Entries.Add(key, entry);
            }

            entry.Users++;
            return entry;
        }
    }

    private static async Task<FileStream> AcquireFileLockAsync(
        string key, TimeSpan timeout, Stopwatch elapsed, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileStream? stream = TryOpenLockFile(key);
            if (stream is not null)
            {
                return stream;
            }

            TimeSpan remaining = timeout - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException(
                    $"Timed out after {timeout} waiting for the cross-process download lock for '{key}'. "
                    + "Another process may be downloading or converting this model.");
            }

            await Task.Delay(
                remaining < PollInterval ? remaining : PollInterval, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Opens the lock file exclusively, or returns null when another holder
    /// (in any process) already has it. Non-contention I/O errors throw.
    /// </summary>
    private static FileStream? TryOpenLockFile(string key)
    {
        string lockPath = key + ".lock";
        string? parent = Path.GetDirectoryName(lockPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        try
        {
            return new FileStream(
                lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when (IsLockContention(ex))
        {
            return null;
        }
    }

    private static bool IsLockContention(IOException ex)
    {
        // Windows: ERROR_SHARING_VIOLATION (32) / ERROR_LOCK_VIOLATION (33).
        // Elsewhere FileShare.None is flock-backed and contention surfaces
        // as a plain IOException; the parent directory was just created, so
        // retrying until the deadline is the right response there too.
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        int code = ex.HResult & 0xFFFF;
        return code is 32 or 33;
    }

    private static void Release(string key, Entry entry, bool acquired)
    {
        lock (Sync)
        {
            if (acquired)
            {
                entry.Release();
            }

            if (--entry.Users == 0)
            {
                Entries.Remove(key);
                entry.Dispose();
            }
        }
    }

    private sealed class Entry : IDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);

        public int Users { get; set; }

        public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
            => _gate.WaitAsync(timeout, cancellationToken);

        public bool TryWait() => _gate.Wait(0);

        public void Release() => _gate.Release();

        public void Dispose() => _gate.Dispose();
    }

    private sealed class Lease(string key, Entry entry, FileStream stream) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            // File lock first, then the in-process gate, so a queued caller
            // in this process does not wake and spin on a file lock we still
            // hold. (A waiter in another process may still win the file lock
            // next; that only affects fairness, not exclusion.)
            stream.Dispose();
            Release(key, entry, acquired: true);
        }
    }
}
