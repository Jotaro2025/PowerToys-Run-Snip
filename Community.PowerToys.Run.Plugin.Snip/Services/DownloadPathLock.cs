// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Serializes cache transactions, including queued callers, by normalized path.</summary>
internal static class DownloadPathLock
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<IDisposable> AcquireAsync(string path, CancellationToken cancellationToken)
    {
        string key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        Entry? entry;
        lock (Sync)
        {
            if (!Entries.TryGetValue(key, out entry))
            {
                entry = new Entry();
                Entries.Add(key, entry);
            }

            entry.Users++;
        }

        try
        {
            await entry.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new Lease(key, entry);
        }
        catch
        {
            Release(key, entry, acquired: false);
            throw;
        }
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
        private int _users;

        public int Users
        {
            get => _users;
            set => _users = value;
        }

        public Task WaitAsync(CancellationToken cancellationToken) => _gate.WaitAsync(cancellationToken);

        public void Release() => _gate.Release();

        public void Dispose() => _gate.Dispose();
    }

    private sealed class Lease(string key, Entry entry) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Release(key, entry, acquired: true);
            }
        }
    }
}
