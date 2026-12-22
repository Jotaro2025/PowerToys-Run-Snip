// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Windows;
using System.Windows.Media;

namespace Community.PowerToys.Run.Plugin.Snip.Core.Annotations;

/// <summary>
/// Text annotation anchored at <see cref="Origin"/>. The text is rendered in a
/// single line using the system default font.
/// </summary>
public sealed record TextAnnotation : Annotation
{
    public required string Text { get; init; }

    public required Point Origin { get; init; }

    public required double FontSize { get; init; }

    /// <summary>
    /// Rounded background drawn behind the text, or <c>null</c> for none.
    /// Captured from the text-background settings when the annotation is
    /// created/edited, so later setting changes do not restyle old text.
    /// </summary>
    public Color? BackgroundColor { get; init; }

    /// <summary>Background opacity 0-1; ignored when <see cref="BackgroundColor"/> is null.</summary>
    public double BackgroundOpacity { get; init; }

    public override Annotation ShallowCopy() => this;
}
