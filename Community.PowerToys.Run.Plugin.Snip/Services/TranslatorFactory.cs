// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;

using Community.PowerToys.Run.Plugin.Snip.Models;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Validates translator settings and builds an <see cref="ITranslator"/>.</summary>
public static class TranslatorFactory
{
    /// <summary>
    /// Returns a localized Chinese/English error when the provider is off or
    /// misconfigured; otherwise <c>null</c>.
    /// </summary>
    public static string? Validate(SnipSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        switch (settings.TranslatorProvider)
        {
            case TranslatorProvider.Off:
                return Properties.Resources.tr_err_provider_off;

            case TranslatorProvider.FirefoxNmt:
                if (string.IsNullOrWhiteSpace(settings.TargetLanguage))
                {
                    return Properties.Resources.tr_err_no_language;
                }

                try
                {
                    FirefoxNmtTranslator.ResolveLanguageCode(settings.TargetLanguage);
                    if (!string.IsNullOrWhiteSpace(settings.FirefoxNmtSourceLanguage))
                    {
                        FirefoxNmtTranslator.NormalizeSourceLanguage(settings.FirefoxNmtSourceLanguage);
                    }
                }
                catch (TranslatorException ex)
                {
                    return ex.Message;
                }

                return null;

            default:
                return Properties.Resources.tr_err_provider_off;
        }
    }

    /// <summary>
    /// Builds a translator for the current settings.
    /// FirefoxNmt returns a process-wide cached instance — do not dispose;
    /// call <see cref="FirefoxNmtTranslatorCache.Unload"/> on plugin shutdown.
    /// </summary>
    public static ITranslator Create(SnipSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var error = Validate(settings);
        if (error != null)
        {
            throw new TranslatorException(error);
        }

        return settings.TranslatorProvider switch
        {
            TranslatorProvider.FirefoxNmt => GetFirefoxNmt(settings),
            _ => throw new TranslatorException(Properties.Resources.tr_err_provider_off),
        };
    }

    private static FirefoxNmtTranslator GetFirefoxNmt(SnipSettings settings)
    {
        FirefoxNmtTranslatorCache.ConfigureIdleUnload(settings.FirefoxNmtIdleUnloadMinutes);
        return FirefoxNmtTranslatorCache.GetOrCreate(
            settings.FirefoxNmtModelDir,
            settings.FirefoxNmtSourceLanguage,
            settings.FirefoxNmtOfflineMode);
    }
}
