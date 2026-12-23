// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Recursive directory deletion that never follows reparse points
/// (junctions / symbolic links). <see cref="Directory.Delete(string, bool)"/>
/// with <c>recursive: true</c> descends into a junction inside the tree and
/// deletes the <em>target's</em> contents, so a link planted (or left by
/// another tool) inside a model-pack / history / legacy-cache directory
/// could turn a routine cleanup into deleting files elsewhere on disk.
/// Here a reparse point — including the root itself — is removed as a link
/// only; its target is never enumerated or touched.
/// </summary>
internal static class SafeDirectoryDelete
{
    /// <summary>
    /// Deletes <paramref name="path"/> and everything under it, without
    /// following reparse points. A missing path is a no-op. I/O failures
    /// propagate to the caller (same surface as
    /// <see cref="Directory.Delete(string, bool)"/>).
    /// </summary>
    public static void DeleteRecursive(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        FileAttributes rootAttributes;
        try
        {
            rootAttributes = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }

        if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
        {
            DeleteLink(path, rootAttributes);
            return;
        }

        if ((rootAttributes & FileAttributes.Directory) == 0)
        {
            DeleteFile(path, rootAttributes);
            return;
        }

        // Iterative post-order walk: collect real subdirectories first,
        // deleting files and links as they are met, then remove the
        // directories deepest-first. No recursion depth limit, and a
        // reparse point is never pushed onto the stack.
        var pending = new Stack<string>();
        var directories = new List<string>();
        pending.Push(path);
        while (pending.Count > 0)
        {
            string directory = pending.Pop();
            directories.Add(directory);
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    DeleteLink(entry, attributes);
                }
                else if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(entry);
                }
                else
                {
                    DeleteFile(entry, attributes);
                }
            }
        }

        for (int i = directories.Count - 1; i >= 0; i--)
        {
            Directory.Delete(directories[i], recursive: false);
        }
    }

    private static void DeleteLink(string path, FileAttributes attributes)
    {
        // Removing the link itself must not touch the target. Directory
        // links (junctions, directory symlinks) go through Directory.Delete
        // with recursive: false; file links through File.Delete.
        if ((attributes & FileAttributes.Directory) != 0)
        {
            Directory.Delete(path, recursive: false);
        }
        else
        {
            File.Delete(path);
        }
    }

    private static void DeleteFile(string path, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }

        File.Delete(path);
    }
}
