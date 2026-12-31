using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AppleMusicOverlay.Views;

internal static class VerticalLyrics
{
    internal readonly record struct Segment(double Start, string Text);
    internal sealed record Column(bool Rotated, List<Segment> Parts, bool HasMore = false)
    {
        public int IndexAt(double progress)
        {
            int lo = 0, hi = Parts.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (Parts[mid].Start <= progress) lo = mid;
                else hi = mid - 1;
            }
            return lo;
        }
    }

    internal static TextBlock ColumnText(string text, double size, bool rotated)
    {
        var block = new TextBlock
        {
            Text = text, FontSize = size, TextWrapping = TextWrapping.NoWrap,
            TextAlignment = TextAlignment.Center
        };
        if (rotated) block.LayoutTransform = new RotateTransform(90);
        return block;
    }

    // Measure one unwrapped column at the requested font size. Upright Latin words
    // are indivisible. Rotated text can split a long word only at a grapheme boundary.
    internal static Column SplitColumn(string text, double size, double height, bool rotateWords, bool firstOnly = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return new(false, [new(0, "")]);
        bool rotated = rotateWords && IsMostlyWordBased(text);
        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var tokens = rotated ? TextElements(text).ToArray() : VerticalTokens(text).ToArray();
        if (tokens.Length == 0) return new(false, [new(0, "")]);

        int[] lengths = new int[tokens.Length + 1];
        for (int i = 0; i < tokens.Length; i++)
            lengths[i + 1] = lengths[i] + (rotated || tokens[i].Length == 1 ? 1 : new StringInfo(tokens[i]).LengthInTextElements);

        var parts = new List<Segment>();
        var probe = ColumnText("", size, rotated);
        var unlimited = new Size(double.PositiveInfinity, double.PositiveInfinity);
        string Slice(int from, int to) => string.Join(rotated ? "" : "\n", tokens, from, to - from).Trim();
        bool Fits(int from, int to)
        {
            probe.Text = Slice(from, to);
            probe.Measure(unlimited);
            return probe.DesiredSize.Height <= height + .01;
        }

        for (int from = 0; from < tokens.Length;)
        {
            // Always advance at least one element. Viewbox scales a single oversized glyph.
            int lo = from + 1, hi = Math.Min(from + 4, tokens.Length);
            while (hi < tokens.Length && Fits(from, hi))
            {
                lo = hi;
                hi = Math.Min(tokens.Length, from + (hi - from) * 2);
            }
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (Fits(from, mid)) lo = mid;
                else hi = mid - 1;
            }

            if (lo < tokens.Length)
            {
                // Prefer a whole word in rotated text or a nearby punctuation break.
                for (int k = lo; k > from; --k)
                {
                    if (rotated && (char.IsWhiteSpace(tokens[k - 1][0]) || char.IsWhiteSpace(tokens[k][0]))) { lo = k; break; }
                    if (k - from >= (lo - from) * .7 && char.IsPunctuation(tokens[k - 1][0]))
                    { lo = k; break; }
                }
            }
            parts.Add(new((double)lengths[from] / lengths[^1], Slice(from, lo)));
            if (firstOnly) return new(rotated, parts, lo < tokens.Length);
            from = lo;
            while (from < tokens.Length && string.IsNullOrWhiteSpace(tokens[from])) from++;
        }
        return new(rotated, parts);
    }

    private static IEnumerable<string> TextElements(string value)
    {
        var it = StringInfo.GetTextElementEnumerator(value);
        while (it.MoveNext()) yield return it.GetTextElement();
    }

    internal static bool IsMostlyWordBased(string text)
    {
        int wordCharacters = 0;
        int cjkCharacters = 0;
        foreach (char c in text)
        {
            if (IsCjk(c)) cjkCharacters++;
            else if (char.IsLetterOrDigit(c)) wordCharacters++;
        }
        return wordCharacters > 0 && wordCharacters > cjkCharacters;
    }

    private static bool IsCjk(char c) =>
        (c >= '\u3040' && c <= '\u30ff') || (c >= '\u3400' && c <= '\u9fff') || (c >= '\uf900' && c <= '\ufaff')
        || (c >= '\uff66' && c <= '\uff9d') || (c >= '\uac00' && c <= '\ud7af');

    private static bool IsWordCharacter(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
        || (c >= '\u00C0' && c <= '\u00D6') || (c >= '\u00D8' && c <= '\u00F6') || (c >= '\u00F8' && c <= '\u024F')
        || (c >= '\u0370' && c <= '\u03FF') || (c >= '\u0400' && c <= '\u04FF')
        || c == '&' || c == '\'' || c == '\u2019';

    private static IEnumerable<string> VerticalTokens(string value)
    {
        var word = new System.Text.StringBuilder();
        foreach (string glyph in TextElements(value))
        {
            if (IsWordCharacter(glyph[0])) { word.Append(glyph); continue; }
            if (word.Length > 0) { yield return word.ToString(); word.Clear(); }
            if (!string.IsNullOrWhiteSpace(glyph)) yield return glyph;
        }
        if (word.Length > 0) yield return word.ToString();
    }
}
