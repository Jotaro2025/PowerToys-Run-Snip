// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Writes PNG screenshots to disk, resolving the target directory and making
/// sure an existing file is never overwritten.
/// </summary>
public static class ScreenshotFileSaver
{
    public const string FileNamePrefix = "snapshot";

    /// <summary>File name prefix for translated images saved from the result window.</summary>
    public const string TranslatedFileNamePrefix = "translate";

    /// <summary>
    /// Resolves the save directory: trims the configured value, falls back when
    /// it is empty, contains invalid path characters, or is not rooted (e.g. a
    /// typo like "shots" or "C:\Sho<ts"), so a bad setting degrades to the
    /// default folder instead of failing every auto-save.
    /// </summary>
    public static string ResolveDirectory(string configured, string fallbackDirectory)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return fallbackDirectory;
        }

        var candidate = configured.Trim();

        // Trim trailing separators, but never into the root itself:
        // "C:\" (a legitimate folder-picker result) must stay rooted
        // instead of degrading to the drive-relative "C:" and falling
        // back to the default folder.
        string root = Path.GetPathRoot(candidate) ?? string.Empty;
        if (candidate.Length > root.Length)
        {
            candidate = candidate.TrimEnd('\\', '/');
            if (candidate.Length < root.Length)
            {
                candidate = root;
            }
        }

        // GetInvalidPathChars only carries control characters; < > | " etc. come
        // from GetInvalidFileNameChars. Check the directory's name segments
        // (excluding the drive prefix) against the stricter set.
        bool invalid = candidate.IndexOfAny(Path.GetInvalidPathChars()) >= 0;
        if (!invalid)
        {
            foreach (var segment in candidate.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (segment.Length == 0 || segment.EndsWith(':'))
                {
                    continue; // drive root or empty middle segment
                }

                if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    invalid = true;
                    break;
                }
            }
        }

        if (invalid || !Path.IsPathRooted(candidate))
        {
            return fallbackDirectory;
        }

        return candidate;
    }

    public static string BuildFileName()
        => string.Format(CultureInfo.InvariantCulture, "{0}_{1:yyyyMMdd_HHmmss_fff}.png", FileNamePrefix, DateTime.Now);

    /// <summary>
    /// Suggested save-dialog file name from the user's template (empty =
    /// historical name), sized by the final image dimensions. This is a
    /// preview/default only: <c>{seq}</c> is shown as 1 (or 001, …) and no
    /// directory is probed, so the name actually saved may carry a higher
    /// sequence when earlier ones are taken — auto-save probing
    /// (<see cref="BuildUniquePath(string, string, int, int, string)"/>)
    /// and the save dialog decide the final name.
    /// </summary>
    public static string BuildFileName(string? template, int width, int height, string extension = ".png")
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0}_{1:yyyyMMdd_HHmmss_fff}{2}",
                FileNamePrefix,
                DateTime.Now,
                NormalizeExtension(extension));
        }

        return FileNameTemplate.Expand(template, DateTime.Now, width, height) + NormalizeExtension(extension);
    }

    private static string NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return ".png";
        }

        string ext = extension.Trim().ToLowerInvariant();
        if (!ext.StartsWith('.'))
        {
            ext = "." + ext;
        }

        // Whitelist the formats the saver can actually produce. Anything
        // else (including separators that would let the suffix escape
        // the save directory when combined into a path) falls back to
        // PNG instead of being spliced into a file name verbatim.
        return ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp"
            or ".tif" or ".tiff" or ".gif"
            ? ext
            : ".png";
    }

    /// <summary>Suggested PNG file name for a translated image (Save File dialog default).</summary>
    public static string BuildTranslatedFileName(string extension = ".png")
        => string.Format(
            CultureInfo.InvariantCulture,
            "{0}_{1:yyyyMMdd_HHmmss_fff}{2}",
            TranslatedFileNamePrefix,
            DateTime.Now,
            NormalizeExtension(extension));

    public static string BuildUniquePath(string directory)
        => BuildUniquePath(directory, template: null, width: 0, height: 0);

    /// <summary>
    /// First free path in <paramref name="directory"/> for the template:
    /// with <c>{seq}</c> the smallest free sequence wins; without it a
    /// <c>_1</c>, <c>_2</c>, ... suffix is appended on collision, so an
    /// existing file is never overwritten either way. This is a probe, not
    /// a reservation: another saver can take the returned name first, so
    /// callers must open with <see cref="FileMode.CreateNew"/> and re-probe
    /// on failure (as <see cref="SavePngAsync"/> does).
    /// </summary>
    public static string BuildUniquePath(string directory, string? template, int width, int height, string extension = ".png")
    {
        string ext = NormalizeExtension(extension);
        var now = DateTime.Now;
        if (FileNameTemplate.UsesSequence(template))
        {
            for (var seq = 1; seq < 10000; seq++)
            {
                var candidate = Path.Combine(directory, FileNameTemplate.Expand(template, now, width, height, seq) + ext);
                if (!PathTaken(candidate))
                {
                    return candidate;
                }
            }

            return Path.Combine(
                directory,
                string.Format(CultureInfo.InvariantCulture, "{0}_{1:N}{2}", FileNameTemplate.Expand(template, now, width, height), Guid.NewGuid(), ext));
        }

        string baseName = string.IsNullOrWhiteSpace(template)
            ? string.Format(CultureInfo.InvariantCulture, "{0}_{1:yyyyMMdd_HHmmss_fff}", FileNamePrefix, now)
            : FileNameTemplate.Expand(template, now, width, height);
        var path = Path.Combine(directory, baseName + ext);
        if (!PathTaken(path))
        {
            return path;
        }

        for (var i = 1; i < 1000; i++)
        {
            path = Path.Combine(directory, string.Format(CultureInfo.InvariantCulture, "{0}_{1}{2}", baseName, i, ext));
            if (!PathTaken(path))
            {
                return path;
            }
        }

        return Path.Combine(directory, string.Format(CultureInfo.InvariantCulture, "{0}_{1:N}{2}", baseName, Guid.NewGuid(), ext));
    }

    // A directory squatting on the candidate name blocks CreateNew just
    // like a file does, so both count as taken.
    private static bool PathTaken(string path) => File.Exists(path) || Directory.Exists(path);

    public static Task<(bool Ok, string? Path, string? Error)> SavePngAsync(
        byte[] pngBytes,
        string configuredDirectory,
        string fallbackDirectory,
        string? fileNameTemplate = null,
        int width = 0,
        int height = 0)
        => SaveAsync(pngBytes, configuredDirectory, fallbackDirectory, fileNameTemplate, width, height, ".png");

    /// <summary>
    /// Writes already-encoded image bytes in any supported format
    /// (<paramref name="extension"/> picks the file name suffix; the bytes
    /// must already be encoded in that format).
    /// </summary>
    public static async Task<(bool Ok, string? Path, string? Error)> SaveAsync(
        byte[] imageBytes,
        string configuredDirectory,
        string fallbackDirectory,
        string? fileNameTemplate = null,
        int width = 0,
        int height = 0,
        string extension = ".png")
    {
        if (imageBytes == null || imageBytes.Length == 0)
        {
            // Never report success for a zero-byte "saved" image.
            return (false, null, Properties.Resources.msg_save_write_failed
                .Replace("{0}", configuredDirectory ?? string.Empty, StringComparison.Ordinal)
                .Replace("{1}", "empty image data", StringComparison.Ordinal));
        }

        var directory = ResolveDirectory(configuredDirectory, fallbackDirectory);
        string? createdPath = null;
        try
        {
            if (!Directory.Exists(directory))
            {
                try
                {
                    Directory.CreateDirectory(directory);
                }
                catch (Exception ex)
                {
                    return (false, null, Properties.Resources.msg_save_dir_failed.Replace("{0}", directory, StringComparison.Ordinal) + "\r\n" + ex.Message);
                }
            }

            // BuildUniquePath probes with File.Exists, which races other
            // savers (parallel captures, another process): the probed name
            // can be taken before CreateNew runs. Retry with the next
            // sequence/suffix instead of failing the save; only the
            // CreateNew open is retried, so a mid-write failure (disk full,
            // …) still reports immediately without leaving duplicates.
            const int maxAttempts = 100;
            for (int attempt = 1; ; attempt++)
            {
                var path = BuildUniquePath(directory, fileNameTemplate, width, height, extension);
                FileStream fs;
                try
                {
                    fs = new FileStream(
                        path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                }
                catch (IOException) when (attempt < maxAttempts && PathTaken(path))
                {
                    continue;
                }

                createdPath = path;
                await using (fs.ConfigureAwait(false))
                {
                    await fs.WriteAsync(imageBytes).ConfigureAwait(false);
                    await fs.FlushAsync().ConfigureAwait(false);
                }

                return (true, path, null);
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            TryDeletePartial(createdPath);
            return (false, null, Properties.Resources.msg_save_access_denied.Replace("{0}", directory, StringComparison.Ordinal) + "\r\n" + ex.Message);
        }
        catch (IOException ex) when (ex is not DirectoryNotFoundException)
        {
            TryDeletePartial(createdPath);
            return (false, null, Properties.Resources.msg_save_write_failed.Replace("{0}", directory, StringComparison.Ordinal).Replace("{1}", ex.Message, StringComparison.Ordinal));
        }
        catch (Exception ex)
        {
            TryDeletePartial(createdPath);
            return (false, null, ex.Message);
        }
    }

    // A mid-write failure (disk full, device removed) must not leave a
    // truncated image at the final path masquerading as a saved capture.
    private static void TryDeletePartial(string? path)
    {
        try
        {
            if (path != null && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort; the save already reported its failure.
        }
    }

    /// <summary>
    /// Opens Explorer with <paramref name="path"/> selected. Best-effort:
    /// a failure (no shell, file already moved) never fails the save.
    /// </summary>
    public static bool OpenFolderForFile(string? path)
    {
        // A quote would break out of the /select argument quoting, and a
        // missing file makes Explorer open an unrelated folder; both are
        // reported as "not opened" instead of launching anything.
        if (string.IsNullOrWhiteSpace(path)
            || path.Contains('"')
            || !File.Exists(path))
        {
            return false;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + path + "\"",
                UseShellExecute = true,
            });
            return process != null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Opens the containing folder after a save when the user opted in.</summary>
    public static void MaybeOpenFolderAfterSave(SnipSettings? settings, string? path)
    {
        if (settings?.OpenFolderAfterSave == true)
        {
            OpenFolderForFile(path);
        }
    }
}
