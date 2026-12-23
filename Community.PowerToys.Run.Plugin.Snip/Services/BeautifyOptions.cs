// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>Export beautification options (padding / rounded corners / shadow / background).</summary>
public sealed record BeautifyOptions
{
    /// <summary>Padding around the image in output pixels (0-256).</summary>
    public int Padding { get; init; } = 32;

    /// <summary>Corner radius of the image in output pixels (0-64, clamped to half the short edge).</summary>
    public int CornerRadius { get; init; } = 12;

    /// <summary>Draw a soft drop shadow under the image.</summary>
    public bool Shadow { get; init; } = true;

    /// <summary>Background color behind the padding; <c>null</c> = transparent.</summary>
    public Color? Background { get; init; } = Colors.White;

    /// <summary>Builds options from settings, clamping every value.</summary>
    public static BeautifyOptions FromSettings(SnipSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new BeautifyOptions
        {
            Padding = Math.Clamp(settings.BeautifyPadding, 0, 256),
            CornerRadius = Math.Clamp(settings.BeautifyCornerRadius, 0, 64),
            Shadow = settings.BeautifyShadow,
            Background = string.IsNullOrWhiteSpace(settings.BeautifyBackgroundColorHex)
                ? null
                : SnipSettings.ParseColorHexOrDefault(settings.BeautifyBackgroundColorHex, Colors.White),
        };
    }

    /// <summary>True when applying these options would change nothing.</summary>
    public bool IsNoOp => Padding <= 0 && CornerRadius <= 0 && !Shadow;
}
