// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

/// <summary>
/// Font-size presets for text annotations. The size chosen here is stored
/// on each <c>TextAnnotation.FontSize</c>, so the editor, the selection
/// bounds and the exported image all render the same size; it is not a
/// persisted setting, so older settings files need no migration.
/// </summary>
internal static class TextFontSizes
{
    /// <summary>Smallest selectable text size (DIP).</summary>
    internal const double Min = 8;

    /// <summary>Largest selectable text size (DIP).</summary>
    internal const double Max = 96;

    /// <summary>Size for the first text annotation (matches the old stroke-width-derived default at width 3).</summary>
    internal const double Default = 20;

    private static readonly double[] Presets = [12, 16, 20, 24, 32, 40, 48, 64];

    /// <summary>Clamps a size into the supported range; non-finite input falls back to <see cref="Default"/>.</summary>
    internal static double Clamp(double size)
        => double.IsFinite(size) ? Math.Clamp(size, Min, Max) : Default;

    /// <summary>
    /// Moves <paramref name="steps"/> presets up (positive) or down
    /// (negative) from <paramref name="current"/>. A current size between
    /// presets (e.g. from a resize-handle drag) steps to the nearest
    /// preset in that direction; the ends clamp instead of wrapping.
    /// A size already beyond the preset range (handle drags can reach
    /// <see cref="Min"/>–<see cref="Max"/>) stepping further outward
    /// stays put — it must never move the other way, which the old
    /// "nearest preset" math did (A+ at 70 shrank to 64, A- at 10 grew
    /// to 12).
    /// </summary>
    internal static double Step(double current, int steps)
    {
        double size = Clamp(current);
        if (steps == 0)
        {
            return size;
        }

        // Bound the step count so extreme inputs cannot overflow the
        // index arithmetic below; more steps than presets all land on
        // the same end preset anyway.
        steps = Math.Clamp(steps, -Presets.Length, Presets.Length);

        if (steps > 0)
        {
            if (size >= Presets[Presets.Length - 1])
            {
                return size;
            }

            // First preset strictly above the current size, then count on.
            int index = Presets.Length - 1;
            for (int i = 0; i < Presets.Length; i++)
            {
                if (Presets[i] > size)
                {
                    index = i;
                    break;
                }
            }

            return Presets[Math.Min(Presets.Length - 1, index + steps - 1)];
        }

        if (size <= Presets[0])
        {
            return size;
        }

        // Last preset strictly below the current size, then count on.
        int downIndex = 0;
        for (int i = Presets.Length - 1; i >= 0; i--)
        {
            if (Presets[i] < size)
            {
                downIndex = i;
                break;
            }
        }

        return Presets[Math.Max(0, downIndex + steps + 1)];
    }
}
