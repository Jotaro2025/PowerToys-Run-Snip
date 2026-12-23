// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Community.PowerToys.Run.Plugin.Snip.Models;
using Wox.Plugin.Logger;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Immutable snapshot of the settings the local API actually reads. The
/// live <see cref="SnipSettings"/> is mutated field-by-field by
/// UpdateSettings / the settings window on other threads, so holding it
/// directly let an in-flight translation read a torn mix of old and new
/// values. Apply() clones the settings first and derives every decision
/// (snapshot, enabled, token, port, origins) from that single clone, then
/// atomically swaps the snapshot in.
/// </summary>
internal sealed record LocalApiSettingsSnapshot(
    TranslatorProvider Provider,
    string FirefoxNmtModelDir,
    string FirefoxNmtSourceLanguage,
    bool FirefoxNmtOfflineMode,
    string TargetLanguage)
{
    public static LocalApiSettingsSnapshot From(SnipSettings settings) => new(
        settings.TranslatorProvider,
        settings.FirefoxNmtModelDir ?? string.Empty,
        settings.FirefoxNmtSourceLanguage ?? string.Empty,
        settings.FirefoxNmtOfflineMode,
        settings.TargetLanguage ?? string.Empty);
}
