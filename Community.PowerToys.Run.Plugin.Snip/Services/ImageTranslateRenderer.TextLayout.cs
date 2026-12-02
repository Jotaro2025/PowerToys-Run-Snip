// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace Community.PowerToys.Run.Plugin.Snip.Services;

public static partial class ImageTranslateRenderer
{
    /// <summary>
    /// Inserts line breaks so Latin wraps on words and CJK (no whitespace) on characters
    /// when a single line would exceed <paramref name="maxWidth"/> at <paramref name="fontSize"/>.
    /// </summary>
    internal static string WrapText(string text, double maxWidth, double fontSize)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0 || maxWidth <= 1 || fontSize < 1)
        {
            return text;
        }

        return WrapTextCore(text, maxWidth, fontSize, new TextMeasureCache(TextWeightKind.Normal));
    }

    private static string WrapTextCore(string text, double maxWidth, double fontSize, TextMeasureCache cache)
    {
        var lines = new List<string>();
        foreach (var paragraphSpan in text.AsSpan().EnumerateLines())
        {
            if (paragraphSpan.IsEmpty)
            {
                lines.Add(string.Empty);
                continue;
            }

            string paragraph = paragraphSpan.ToString();
            if (ContainsWhiteSpace(paragraphSpan))
            {
                lines.AddRange(WrapByWords(paragraph, maxWidth, fontSize, cache));
            }
            else
            {
                lines.AddRange(WrapByCharacters(paragraph, maxWidth, fontSize, cache));
            }
        }

        return string.Join("\n", lines);
    }

    private static bool ContainsWhiteSpace(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                return true;
            }
        }

        return false;
    }

    private static List<string> WrapByWords(string paragraph, double maxWidth, double fontSize, TextMeasureCache cache)
    {
        var tokens = TokenizeWords(paragraph);
        var lines = new List<string>();
        var current = new StringBuilder();

        void Commit()
        {
            if (current.Length == 0)
            {
                return;
            }

            lines.Add(current.ToString());
            current.Clear();
        }

        foreach (var token in tokens)
        {
            if (current.Length == 0)
            {
                if (cache.MeasureWidth(token, fontSize) <= maxWidth)
                {
                    current.Append(token);
                }
                else
                {
                    lines.AddRange(WrapByCharacters(token, maxWidth, fontSize, cache));
                }

                continue;
            }

            string candidate = current + token;
            if (cache.MeasureWidth(candidate, fontSize) <= maxWidth)
            {
                current.Append(token);
                continue;
            }

            Commit();
            var next = token.TrimStart();
            if (next.Length == 0)
            {
                continue;
            }

            if (cache.MeasureWidth(next, fontSize) <= maxWidth)
            {
                current.Append(next);
            }
            else
            {
                lines.AddRange(WrapByCharacters(next, maxWidth, fontSize, cache));
            }
        }

        Commit();
        return lines;
    }

    private static List<string> WrapByCharacters(string text, double maxWidth, double fontSize, TextMeasureCache cache)
    {
        var lines = new List<string>();
        if (string.IsNullOrEmpty(text))
        {
            return lines;
        }

        var current = new StringBuilder();
        double currentWidth = 0;
        foreach (var ch in text)
        {
            double chWidth = cache.MeasureCharWidth(ch, fontSize);
            if (current.Length > 0 && (currentWidth + chWidth) > maxWidth)
            {
                lines.Add(current.ToString());
                current.Clear();
                currentWidth = 0;
            }

            current.Append(ch);
            currentWidth += chWidth;
        }

        if (current.Length > 0)
        {
            lines.Add(current.ToString());
        }

        return lines;
    }

    /// <summary>
    /// Splits into tokens where each token is either a run of non-whitespace, or a
    /// single whitespace character (so spaces stay attached for measuring).
    /// </summary>
    private static List<string> TokenizeWords(string paragraph)
    {
        var tokens = new List<string>();
        var word = new StringBuilder();
        foreach (var ch in paragraph)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (word.Length > 0)
                {
                    tokens.Add(word.ToString());
                    word.Clear();
                }

                tokens.Add(ch.ToString());
            }
            else
            {
                word.Append(ch);
            }
        }

        if (word.Length > 0)
        {
            tokens.Add(word.ToString());
        }

        return tokens;
    }

    internal static double FitFontSize(string text, double maxWidth, double maxHeight)
        => FitFontSize(text, maxWidth, maxHeight, MaxFontSize, new TextMeasureCache(TextWeightKind.Normal));

    private static double FitFontSize(
        string text,
        double maxWidth,
        double maxHeight,
        double maxFontSize,
        TextMeasureCache cache)
    {
        double lo = MinFontSize;
        double hi = Math.Max(
            MinFontSize + 0.5,
            Math.Min(Math.Min(MaxFontSize, maxFontSize), maxHeight));
        double best = MinFontSize;

        // One cache shared across binary-search iterations + wrap measurements.
        for (int i = 0; i < 12; i++)
        {
            double mid = (lo + hi) / 2;
            var display = WrapTextCore(text, maxWidth, mid, cache);
            var size = MeasureUnclipped(display, mid, maxWidth, cache.Weight);
            if (size.Width <= maxWidth + 0.5 && size.Height <= maxHeight + 0.5)
            {
                best = mid;
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        return best;
    }

    private static FormattedText CreateLaidOutText(
        string display,
        double fontSize,
        double maxWidth,
        Color foreground,
        TextWeightKind weight)
    {
        Brush brush = foreground == Colors.Black
            ? Brushes.Black
            : foreground == Colors.White
                ? Brushes.White
                : CreateFrozenBrush(foreground);

        // No MaxTextHeight: WPF drops the whole line (Width/Height become 0) when the
        // line box is a fraction taller than the clip height, which erased the source
        // text and drew nothing. Overflow is clipped by the blit region instead.
        return new FormattedText(
            display,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            SelectTypeface(weight),
            fontSize,
            brush,
            1.0)
        {
            MaxTextWidth = maxWidth,
            Trimming = TextTrimming.None,
        };
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// True laid-out size of the wrapped text with only MaxTextWidth applied.
    /// Setting MaxTextHeight would clamp FormattedText.Height to the box, hiding
    /// overflow from FitFontSize's binary search (it then always "fits" and never
    /// shrinks).
    /// </summary>
    private static Size MeasureUnclipped(string display, double fontSize, double maxWidth, TextWeightKind weight)
    {
        var ft = new FormattedText(
            display,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            SelectTypeface(weight),
            fontSize,
            Brushes.Black,
            1.0)
        {
            MaxTextWidth = maxWidth,
            Trimming = TextTrimming.None,
        };

        return new Size(ft.Width, ft.Height);
    }

    /// <summary>
    /// Per fit/wrap pass cache of FormattedText widths (and GlyphTypeface advances
    /// for CJK character peeling) so FitFontSize / WrapText do not rebuild metrics
    /// for the same string×size repeatedly.
    /// </summary>
    private sealed class TextMeasureCache
    {
        private readonly Dictionary<(string Text, int SizeKey), double> _stringWidths = new();
        private readonly Dictionary<(int Char, int SizeKey), double> _charWidths = new();
        private GlyphTypeface? _glyphTypeface;
        private bool _glyphResolved;

        public TextMeasureCache(TextWeightKind weight)
        {
            Weight = weight;
        }

        public TextWeightKind Weight { get; }

        public double MeasureWidth(string text, double fontSize)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0;
            }

            int sizeKey = SizeKey(fontSize);
            var key = (text, sizeKey);
            if (_stringWidths.TryGetValue(key, out double cached))
            {
                return cached;
            }

            var ft = new FormattedText(
                text,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                SelectTypeface(Weight),
                fontSize,
                Brushes.Black,
                1.0);
            double width = ft.WidthIncludingTrailingWhitespace;
            _stringWidths[key] = width;
            return width;
        }

        /// <summary>
        /// Prefer GlyphTypeface advance (CJK-safe, no FormattedText alloc); fall back
        /// to a single-char FormattedText cached by codepoint×size.
        /// </summary>
        public double MeasureCharWidth(char ch, double fontSize)
        {
            int sizeKey = SizeKey(fontSize);
            var key = ((int)ch, sizeKey);
            if (_charWidths.TryGetValue(key, out double cached))
            {
                return cached;
            }

            double width;
            if (TryGetGlyphTypeface(out GlyphTypeface? glyph)
                && glyph.CharacterToGlyphMap.TryGetValue(ch, out ushort glyphIndex))
            {
                width = glyph.AdvanceWidths[glyphIndex] * fontSize;
            }
            else
            {
                width = MeasureWidth(ch.ToString(), fontSize);
            }

            _charWidths[key] = width;
            return width;
        }

        private bool TryGetGlyphTypeface([NotNullWhen(true)] out GlyphTypeface? glyph)
        {
            if (!_glyphResolved)
            {
                _glyphResolved = true;
                _ = SelectTypeface(Weight).TryGetGlyphTypeface(out _glyphTypeface);
            }

            glyph = _glyphTypeface;
            return glyph != null;
        }

        private static int SizeKey(double fontSize)
            => (int)Math.Round(fontSize * 100.0);
    }
}
