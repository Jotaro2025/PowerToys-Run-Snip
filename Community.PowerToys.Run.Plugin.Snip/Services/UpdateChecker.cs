// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Lightweight GitHub Releases check. Default-off; failures (private repo, rate limit,
/// offline) are silent. Compares <c>tag_name</c> to the installed <c>plugin.json</c> Version.
/// </summary>
public static class UpdateChecker
{
    internal const string DefaultReleasesApi =
        "https://api.github.com/repos/Jotaro2025/PowerToys-Run-Snip/releases/latest";

    // One check sequence in flight at a time; a failed sequence releases
    // the latch so a later MaybeStart (settings save, re-Init) retries
    // instead of the old one-shot behavior where a single offline moment
    // disabled update checks for the whole process. A successful check
    // suppresses re-checks for a day so UpdateSettings churn does not
    // hammer the GitHub API.
    private static int _inFlight;
    private static long _lastSuccessUtcTicks;

    internal static readonly TimeSpan SuccessCooldown = TimeSpan.FromHours(24);

    /// <summary>Backoff before retry <paramref name="attempt"/> (1-based failure count).</summary>
    internal static TimeSpan BackoffDelay(int attempt)
        => attempt switch
        {
            <= 1 => TimeSpan.FromSeconds(30),
            2 => TimeSpan.FromMinutes(2),
            _ => TimeSpan.FromMinutes(10),
        };

    /// <summary>
    /// Starts a background check when <paramref name="enabled"/>, unless
    /// one is already running or one succeeded within
    /// <see cref="SuccessCooldown"/>. Failures retry with backoff inside
    /// the sequence and never latch the checker off.
    /// </summary>
    public static void MaybeStart(bool enabled, string releasesApiUrl, Action<string, string> notify)
    {
        if (!enabled || notify == null)
        {
            return;
        }

        long lastSuccess = Interlocked.Read(ref _lastSuccessUtcTicks);
        if (lastSuccess != 0
            && DateTime.UtcNow - new DateTime(lastSuccess, DateTimeKind.Utc) < SuccessCooldown)
        {
            return;
        }

        if (Interlocked.Exchange(ref _inFlight, 1) != 0)
        {
            return;
        }

        // SafeFireAndForget observes the task (the old bare "_ = Task.Run"
        // left a fault outside the inner try — e.g. scheduling itself
        // failing — unobserved) and its synchronous-failure path is guarded
        // here so a check that never started releases the in-flight latch:
        // the next MaybeStart may retry.
        try
        {
            // Schedule first, inside this try: SafeFireAndForget swallows a
            // synchronous throw from its operation, which would hide a
            // scheduling failure from the latch reset below.
            Task check = Task.Run(async () =>
            {
                try
                {
                    bool succeeded = await CheckWithRetriesAsync(
                        () => FetchLatestTagAsync(
                            string.IsNullOrWhiteSpace(releasesApiUrl)
                                ? DefaultReleasesApi
                                : releasesApiUrl.Trim()),
                        delay => Task.Delay(delay),
                        notify).ConfigureAwait(false);
                    if (succeeded)
                    {
                        Interlocked.Exchange(ref _lastSuccessUtcTicks, DateTime.UtcNow.Ticks);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _inFlight, 0);
                }
            });
            SafeFireAndForget.Run(
                () => check,
                "UpdateChecker.CheckAsync",
                typeof(UpdateChecker));
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _inFlight, 0);
            Log.Exception($"Snip update check start failed: {ex.Message}", ex, typeof(UpdateChecker));
        }
    }

    /// <summary>
    /// One check sequence: fetch the latest tag, retrying failures (null
    /// tag = HTTP/network failure, or an exception) with
    /// <see cref="BackoffDelay"/> between attempts, up to
    /// <paramref name="maxAttempts"/> tries. Returns true when a tag was
    /// fetched (whether or not it is newer); false after exhausting
    /// retries, leaving the caller free to start a new sequence later.
    /// Fetch/delay are injectable for tests.
    /// </summary>
    internal static async Task<bool> CheckWithRetriesAsync(
        Func<Task<string?>> fetchTag,
        Func<TimeSpan, Task> delay,
        Action<string, string> notify,
        int maxAttempts = 4)
    {
        ArgumentNullException.ThrowIfNull(fetchTag);
        ArgumentNullException.ThrowIfNull(delay);
        ArgumentNullException.ThrowIfNull(notify);
        string local = ReadInstalledVersion() ?? "0.0.0";
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                string? remote = await fetchTag().ConfigureAwait(false);
                if (remote != null)
                {
                    if (IsNewer(remote, local))
                    {
                        // Resource is "… {0} … {1} …"; avoid CA1863
                        // CompositeFormat ceremony for a one-shot notify.
                        // Display the normalized parsed version, not the
                        // raw tag (which could carry control characters
                        // after a '-' suffix into the notification).
                        string remoteDisplay = TryParseVersion(remote, out var parsed)
                            ? parsed!.ToString(3)
                            : remote;
                        string template = Properties.Resources.msg_update_available;
                        string title = template.Replace("{0}", remoteDisplay, StringComparison.Ordinal)
                            .Replace("{1}", local, StringComparison.Ordinal);
                        notify(title, "https://github.com/Jotaro2025/PowerToys-Run-Snip/releases");
                    }

                    return true;
                }
            }
            catch (Exception ex)
            {
                Log.Exception($"Snip update check failed: {ex.Message}", ex, typeof(UpdateChecker));
            }

            if (attempt < maxAttempts)
            {
                await delay(BackoffDelay(attempt)).ConfigureAwait(false);
            }
        }

        return false;
    }

    /// <summary>True when <paramref name="remoteTag"/> is a newer SemVer-ish version than <paramref name="localVersion"/>.</summary>
    internal static bool IsNewer(string remoteTag, string localVersion)
    {
        if (!TryParseVersion(remoteTag, out var remote) || !TryParseVersion(localVersion, out var local))
        {
            return false;
        }

        return remote > local;
    }

    /// <summary>Strips a leading <c>v</c>/<c>V</c> and parses major.minor.patch.</summary>
    internal static bool TryParseVersion(string text, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var s = text.Trim();
        if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V'))
        {
            s = s[1..];
        }

        // Ignore pre-release suffixes for comparison (1.4.0-beta → 1.4.0).
        int dash = s.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            s = s[..dash];
        }

        if (!Version.TryParse(s, out var parsed))
        {
            return false;
        }

        // Normalize missing components to 0: Version(1, 8) compares as
        // *less than* Version(1, 8, 0) (build = -1), so a "v1.8" tag
        // would never count as equal to an installed 1.8.0.
        version = new Version(
            parsed.Major,
            parsed.Minor,
            Math.Max(0, parsed.Build),
            Math.Max(0, parsed.Revision));
        return true;
    }

    internal static string? ReadInstalledVersion()
    {
        try
        {
            string? dir = Path.GetDirectoryName(typeof(UpdateChecker).Assembly.Location);
            if (string.IsNullOrEmpty(dir))
            {
                return null;
            }

            string path = Path.Combine(dir, "plugin.json");
            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("Version", out var v))
            {
                return v.GetString();
            }
        }
        catch (Exception ex)
        {
            Log.Exception($"Snip: read plugin.json version failed: {ex.Message}", ex, typeof(UpdateChecker));
        }

        return null;
    }

    internal static async Task<string?> FetchLatestTagAsync(string apiUrl, HttpMessageHandler? handler = null)
    {
        HttpMessageHandler? own = null;
        var http = handler != null
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient(own = new HttpClientHandler(), disposeHandler: true);
        try
        {
            http.Timeout = TimeSpan.FromSeconds(8);
            http.DefaultRequestHeaders.UserAgent.ParseAdd("PowerToys-Run-Snip-UpdateCheck");
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await http.GetAsync(new Uri(apiUrl)).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                // Private repo (404), rate limit, etc. — stay quiet.
                Log.Info($"Snip update check HTTP {(int)resp.StatusCode}", typeof(UpdateChecker));
                return null;
            }

            // Cap the body: a release payload is a few KB; an unbounded
            // parse of a hostile/broken endpoint response is not.
            if (resp.Content.Headers.ContentLength is long declared && declared > 1024 * 1024)
            {
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var capped = new MemoryStream();
            byte[] buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                if (capped.Length + read > 1024 * 1024)
                {
                    return null;
                }

                capped.Write(buffer, 0, read);
            }

            capped.Position = 0;
            using var doc = await JsonDocument.ParseAsync(capped).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("tag_name", out var tag))
            {
                return tag.GetString();
            }

            return null;
        }
        finally
        {
            http.Dispose();
            own?.Dispose();
        }
    }
}
