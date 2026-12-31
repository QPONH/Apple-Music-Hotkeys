using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using AppleMusicOverlay.Services;
using AppleMusicOverlay.Models;
using static AppleMusicOverlay.Views.VerticalLyrics;

namespace AppleMusicOverlay.Views;

public sealed partial class LyricsWindow
{
    private Action<TimeSpan>? _advanceColumns;
    private readonly List<Action<TimeSpan>> _pageUpdates = new();

    private void Render(string current, string next, string currentTranslation = "", string nextTranslation = "",
        LyricLine? line = null, TimeSpan position = default, TimeSpan? nextStart = null)
    {
        if (!_settings.LyricsTranslationEnabled) currentTranslation = nextTranslation = "";
        bool translatedPreview = _settings.LyricsNextLineMode == "Translation" && currentTranslation.Length > 0;
        if (_settings.LyricsNextLineMode == "Hidden") next = nextTranslation = "";
        else if (translatedPreview)
        {
            next = currentTranslation;
            currentTranslation = nextTranslation = "";
        }

        var signature = (current, next, currentTranslation, nextTranslation, line?.Start, nextStart);
        if (signature == _renderSignature)
        {
            _advanceColumns?.Invoke(position);
            foreach (var update in _pageUpdates) update(position);
            return;
        }
        _advanceColumns = null;
        _pageUpdates.Clear();
        bool vertical = _settings.LyricsOrientation == "Vertical";
        double padding = vertical ? _settings.LyricsSidePadding : 12;
        double w = Math.Max(1, (ActualWidth > 30 ? ActualWidth : Width) - 2 * padding);
        double h = Math.Max(1, (ActualHeight > 30 ? ActualHeight : Height) - 24);
        // WPF permits negative margins, but not negative Border.Padding.
        var canvas = new Canvas { ClipToBounds = true, Margin = new Thickness(padding, 0, padding, 0) };
        var root = new Border
        {
            Background = _settings.LyricsBackgroundEnabled ? new SolidColorBrush(Color.FromArgb(155, 0, 0, 0)) : Brushes.Transparent,
            Padding = new Thickness(0, 12, 0, 12), ClipToBounds = true, Child = canvas,
            Opacity = LyricStyle.ClampOpacity(_settings.LyricsOpacity)
        };
        if (!_settings.LyricsBackgroundEnabled)
            root.Effect = new DropShadowEffect { Color = Colors.Black, ShadowDepth = 0, BlurRadius = 7, Opacity = 0.9 };

        bool wordBased = IsMostlyWordBased(current.Length > 0 ? current : next);
        string layout = wordBased ? _settings.LyricsWordVerticalLayout : _settings.LyricsNonWordVerticalLayout;
        string translationLayout = vertical ? _settings.LyricsVerticalTranslationLayout : _settings.LyricsHorizontalTranslationLayout;
        bool two = next.Length > 0 && current.Length > 0;
        bool diagonal = vertical ? layout == "Diagonal" : translationLayout == "Diagonal" &&
            (currentTranslation.Length > 0 || nextTranslation.Length > 0);
        var align = (vertical ? _settings.LyricsVerticalAnchor : _settings.LyricsAlignment) switch
        {
            "Left" => HorizontalAlignment.Left, "Right" => HorizontalAlignment.Right, _ => HorizontalAlignment.Center
        };
        if (vertical && layout == "RightAligned") align = HorizontalAlignment.Right;
        var valign = vertical ? _settings.LyricsVerticalAlignment switch
        {
            "Top" => VerticalAlignment.Top, "Bottom" => VerticalAlignment.Bottom, _ => VerticalAlignment.Center
        } : VerticalAlignment.Center;
        var originalSize = Math.Clamp(_settings.LyricsFontSize, 10, 120);
        var translationSize = OverlaySettings.NormalizeTranslationSize(_settings.LyricsTranslationFontSize);
        var translationBrush = _colors.Translation.Brush;
        var start = line?.Start ?? TimeSpan.Zero;
        var end = nextStart ?? start;
        if (end <= start) end = start + TimeSpan.FromSeconds(5);

        double share = Math.Clamp(originalSize / (originalSize + translationSize), .5, .7);
        double TextHeight(double available, string translation) =>
            translation.Length > 0 && translationLayout == "BottomSmall" ? available * share : available;
        bool rotateWords = _settings.LyricsWordVerticalLayout == "Rotate90";
        bool continueBelow = vertical && line != null && !translatedPreview && _settings.LyricsNextLineMode != "Hidden";
        Column? full = null;
        if (continueBelow && !two)
        {
            full = SplitColumn(current, originalSize, TextHeight(h, currentTranslation), rotateWords, firstOnly: true);
            two = full.HasMore;
            if (two) full = null;
        }
        double gap = two ? Math.Min(h * .09, vertical && layout == "RightAligned" ? 16 : 6) : 0;
        double rowHeight = two ? (h - gap) / 2 : h;

        // Reserve an explicit gutter between the two diagonal groups. A single
        // sentence still gets the whole width. The horizontal layout is unaffected.
        bool staggered = vertical && diagonal && two;
        double gutter = staggered ? Math.Min(_settings.LyricsColumnGap, w * .4) : 0;
        double region = staggered ? (w - gutter) / 2 : w;

        void Sentence(string text, string translation, bool preview, bool rotated = false, bool translatedRotated = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            double y = two && preview ? rowHeight + gap : 0;
            double origin = staggered && preview ? region + gutter : 0;
            var main = new Rect(origin, y, region, rowHeight);
            var mainAlign = staggered ? (preview ? HorizontalAlignment.Left : HorizontalAlignment.Right) : align;
            var secondary = main;
            var secondaryAlign = staggered ? mainAlign : HorizontalAlignment.Right;
            bool verticalTranslation = vertical && translationLayout != "BottomSmall";
            bool translated = !string.IsNullOrWhiteSpace(translation);
            bool pair = translated && verticalTranslation;
            double columnGap = Math.Min(region * .4, _settings.LyricsColumnGap);
            if (pair)
            {
                double available = region - columnGap;
                main.Width = Math.Clamp(originalSize / (originalSize + translationSize), .45, .67) * available;
                secondary.Width = available - main.Width;
                secondaryAlign = mainAlign;
            }
            else if (!vertical && diagonal && (two || translated))
            {
                mainAlign = preview ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                secondaryAlign = preview ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                if (translated)
                {
                    main = new Rect(preview ? w * .46 : 0, y, w * .54, rowHeight);
                    secondary = new Rect(preview ? 0 : w * .56, y, w * .44, rowHeight);
                }
            }
            else if (translated)
            {
                if (translationLayout is "BottomRightSmall" or "BottomSmall")
                {
                    main.Height = rowHeight * share;
                    secondary = new Rect(origin, y + main.Height, region, rowHeight - main.Height);
                }
                else
                {
                    bool left = translationLayout is "LeftLarge" or "LeftVertical";
                    main = new Rect(left ? w * .43 : 0, y, w * .57, rowHeight);
                    secondary = new Rect(left ? 0 : w * .59, y, w * .41, rowHeight);
                    secondaryAlign = left ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                }
            }

            bool asTranslation = preview && translatedPreview;
            var color = preview ? _colors.Next.Brush : _colors.Current.Brush;
            var primary = Place(canvas, main, text, vertical, mainAlign, valign, asTranslation ? translationSize : originalSize,
                asTranslation ? translationBrush : color, start, end, position,
                preview && !asTranslation, rotated);
            if (translated)
            {
                var translatedFrame = Place(canvas, secondary, translation, verticalTranslation, secondaryAlign, valign,
                    translationSize, translationBrush, start, end, position, preview, translatedRotated);
                if (!pair) return;
                // Anchor the two measured columns as one unit instead of pinning each to
                // the edge of a half-empty rectangle. Reposition only when the page changes.
                bool left = translationLayout == "LeftVertical";
                var first = left ? translatedFrame : primary;
                var last = left ? primary : translatedFrame;
                double firstMax = first.Width, lastMax = last.Width;
                var a = (Viewbox)first.Children[0];
                var b = (Viewbox)last.Children[0];
                UIElement? oldA = null, oldB = null;
                void Pack(TimeSpan _)
                {
                    if (oldA == a.Child && oldB == b.Child) return;
                    oldA = a.Child;
                    oldB = b.Child;
                    a.Measure(new Size(firstMax, rowHeight));
                    b.Measure(new Size(lastMax, rowHeight));
                    first.Width = Math.Min(firstMax, a.DesiredSize.Width);
                    last.Width = Math.Min(lastMax, b.DesiredSize.Width);
                    // With a negative gap either column can become the outermost one.
                    double offset = first.Width + columnGap;
                    double leftEdge = Math.Min(0, offset);
                    double rightEdge = Math.Max(first.Width, offset + last.Width);
                    double slack = Math.Max(0, region - (rightEdge - leftEdge));
                    double x = mainAlign == HorizontalAlignment.Right ? slack :
                        mainAlign == HorizontalAlignment.Left ? 0 : slack / 2;
                    Canvas.SetLeft(first, origin + x - leftEdge);
                    Canvas.SetLeft(last, origin + x - leftEdge + offset);
                }
                Pack(position);
                _pageUpdates.Add(Pack);
            }
        }
        void AlignGroups(int split)
        {
            if (staggered && align != HorizontalAlignment.Center && split > 0 && canvas.Children.Count > split)
            {
                // Anchor the whole pair, keeping the gutter independent of the edge padding.
                var shift = new TranslateTransform();
                canvas.RenderTransform = shift;
                bool left = align == HorizontalAlignment.Left;
                var frames = canvas.Children.Cast<Grid>();
                // Overlapping diagonal groups can cross, so measure both outer edges.
                var outside = (gutter < 0 ? frames : left ? frames.Take(split) : frames.Skip(split)).ToArray();
                var rendered = new UIElement?[outside.Length];
                void Position(TimeSpan _)
                {
                    bool changed = false;
                    for (int i = 0; i < outside.Length; i++)
                    {
                        var child = ((Viewbox)outside[i].Children[0]).Child;
                        if (rendered[i] == child) continue;
                        rendered[i] = child;
                        changed = true;
                    }
                    if (!changed) return;
                    double margin = w;
                    foreach (var frame in outside)
                    {
                        var view = (Viewbox)frame.Children[0];
                        view.Measure(new Size(frame.Width, frame.Height));
                        double startX = Canvas.GetLeft(frame);
                        double width = view.DesiredSize.Width;
                        if (view.HorizontalAlignment == HorizontalAlignment.Right) startX += frame.Width - width;
                        margin = Math.Min(margin, left ? startX : w - startX - width);
                    }
                    shift.X = left ? -margin : margin;
                }
                Position(position);
                _pageUpdates.Add(Position);
            }
        }

        if (!vertical)
        {
            Sentence(current, currentTranslation, false);
            int split = canvas.Children.Count;
            Sentence(next, nextTranslation, true);
            AlignGroups(split);
        }
        else
        {
            // Status messages have no playback clock, so they must fit in one static view.
            var original = full ?? SplitColumn(current, originalSize,
                line is null ? double.PositiveInfinity : TextHeight(rowHeight, currentTranslation), rotateWords);
            var upcoming = SplitColumn(next, translatedPreview ? translationSize : originalSize,
                TextHeight(rowHeight, nextTranslation), rotateWords, firstOnly: !translatedPreview);
            Column Translation(string value, bool firstOnly) => translationLayout == "BottomSmall"
                ? new(false, [new(0, value)]) : SplitColumn(value, translationSize, rowHeight, rotateWords, firstOnly);
            var translated = Translation(currentTranslation, false);
            var following = Translation(nextTranslation, true);
            (int Main, int Translation, int Preview) shown = (-1, -1, -1);
            void Advance(TimeSpan now)
            {
                double progress = (now - start) / (end - start);
                int i = original.IndexAt(progress);
                int j = translated.IndexAt(progress);
                int k = upcoming.IndexAt(progress);
                if (shown == (i, j, k)) return;
                shown = (i, j, k);
                position = now;
                _pageUpdates.Clear();
                canvas.Children.Clear();
                canvas.RenderTransform = Transform.Identity;
                Sentence(original.Parts[i].Text, translated.Parts[j].Text, false, original.Rotated, translated.Rotated);
                int split = canvas.Children.Count;
                if (continueBelow && i + 1 < original.Parts.Count)
                {
                    var tail = original.Parts[i + 1];
                    int t = translated.IndexAt(tail.Start);
                    Sentence(tail.Text, t == j ? "" : translated.Parts[t].Text, true, original.Rotated, translated.Rotated);
                }
                else
                {
                    Sentence(upcoming.Parts[k].Text, following.Parts[0].Text, true, upcoming.Rotated, following.Rotated);
                }
                AlignGroups(split);
            }
            Advance(position);
            if (original.Parts.Count > 1 || translated.Parts.Count > 1 || upcoming.Parts.Count > 1)
                _advanceColumns = Advance;
        }
        Content = root;
        _renderSignature = signature;
    }

    // Measure using the actual WPF font, fallback glyphs and word wrapping. Only replace
    // the visible page on a boundary or a seek, never rebuild the controls on every tick.
    private Grid Place(Canvas canvas, Rect area, string text, bool vertical, HorizontalAlignment align,
        VerticalAlignment valign, double size, Brush brush,
        TimeSpan start, TimeSpan end, TimeSpan now, bool preview, bool rotated)
    {
        var frame = new Grid { Width = area.Width, Height = area.Height, ClipToBounds = true };
        Canvas.SetTop(frame, area.Y);
        Canvas.SetLeft(frame, area.X);
        canvas.Children.Add(frame);
        var view = new Viewbox { HorizontalAlignment = align, VerticalAlignment = valign,
            Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
        frame.Children.Add(view);
        if (vertical)
        {
            var column = ColumnText(text, size, rotated);
            column.Foreground = brush;
            view.Child = column;
            return frame;
        }
        TextBlock Make(string value, double font) => new()
        {
            Text = value, FontSize = font, Foreground = brush, TextWrapping = TextWrapping.Wrap,
            MaxWidth = area.Width, TextAlignment = align switch
            {
                HorizontalAlignment.Left => TextAlignment.Left,
                HorizontalAlignment.Right => TextAlignment.Right, _ => TextAlignment.Center
            }
        };
        FrameworkElement? MeasureIfFits(string value, double font)
        {
            var block = Make(value, font);
            block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return block.DesiredSize.Width <= area.Width + .01 && block.DesiredSize.Height <= area.Height + .01
                ? block : null;
        }

        double minimum = Math.Min(size, Math.Clamp(size * .65, 11, 18));
        // Keep the measured horizontal block when it fits.
        if (text.Length <= 512)
        {
            var best = MeasureIfFits(text, size);
            if (best is null && minimum < size && MeasureIfFits(text, minimum) is { } smallest)
            {
                best = smallest;
                double high = size, low = minimum;
                while (high - low > .5)
                {
                    double mid = (high + low) / 2;
                    if (MeasureIfFits(text, mid) is { } candidate) { low = mid; best = candidate; }
                    else high = mid;
                }
            }
            if (best is not null)
            {
                view.Child = best;
                return frame;
            }
        }

        int[] offsets = [.. StringInfo.ParseCombiningCharacters(text), text.Length];
        var pages = new List<(TimeSpan At, string Value)>();
        for (int i = 0; i < offsets.Length - 1;)
        {
            int low = i + 1, limit = Math.Min(i + 512, offsets.Length - 1);
            int high = Math.Min(i + 8, limit);
            while (high < limit && MeasureIfFits(text[offsets[i]..offsets[high]], minimum) is not null)
            {
                low = high;
                high = Math.Min(i + (high - i) * 2, limit);
            }
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                if (MeasureIfFits(text[offsets[i]..offsets[mid]], minimum) is not null) low = mid;
                else high = mid - 1;
            }
            // Prefer whole words and punctuation, without losing any graphemes.
            if (low < offsets.Length - 1)
                for (int k = low; k > i + (low - i) * .65; k--)
                {
                    char c = text[offsets[k] - 1];
                    if (char.IsWhiteSpace(c) || char.IsPunctuation(c)) { low = k; break; }
                }
            var at = start + (end - start) * ((double)i / (offsets.Length - 1));
            pages.Add((at, text[offsets[i]..offsets[low]].Trim()));
            i = low;
            if (preview) break;
        }
        int shown = -1;
        void Update(TimeSpan position)
        {
            if (shown >= 0 && position >= pages[shown].At &&
                (shown + 1 == pages.Count || position < pages[shown + 1].At)) return;
            int page = Math.Max(0, pages.FindLastIndex(p => p.At <= position));
            if (page == shown) return;
            view.Child = Make(pages[page].Value, minimum);
            shown = page;
        }
        Update(now);
        if (pages.Count > 1) _pageUpdates.Add(Update);
        return frame;
    }

}

