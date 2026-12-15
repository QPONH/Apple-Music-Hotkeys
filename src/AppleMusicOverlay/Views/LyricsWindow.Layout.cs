using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using AppleMusicOverlay.Services;
using AppleMusicOverlay.Models;

namespace AppleMusicOverlay.Views;

public sealed partial class LyricsWindow
{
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
            foreach (var update in _pageUpdates) update(position);
            return;
        }
        _pageUpdates.Clear();
        bool vertical = _settings.LyricsOrientation == "Vertical";
        double padding = vertical ? Math.Clamp(_settings.LyricsSidePadding, 0, 36) : 12;
        double w = Math.Max(1, (ActualWidth > 30 ? ActualWidth : Width) - 2 * padding);
        double h = Math.Max(1, (ActualHeight > 30 ? ActualHeight : Height) - 24);
        var canvas = new Canvas { ClipToBounds = true };
        var root = new Border
        {
            Background = _settings.LyricsBackgroundEnabled ? new SolidColorBrush(Color.FromArgb(155, 0, 0, 0)) : Brushes.Transparent,
            Padding = new Thickness(padding, 12, padding, 12), ClipToBounds = true, Child = canvas,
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
        double gap = two ? Math.Min(h * .09, vertical && layout == "RightAligned" ? 16 : 6) : 0;
        double rowHeight = two ? (h - gap) / 2 : h;
        var originalSize = Math.Clamp(_settings.LyricsFontSize, 10, 120);
        var translationSize = Math.Clamp(_settings.LyricsTranslationFontSize, 8, 96);
        var translationBrush = LyricStyle.CreateBrush(_settings.LyricsColor);
        var start = line?.Start ?? TimeSpan.Zero;
        var end = nextStart ?? start;
        if (end <= start) end = start + TimeSpan.FromSeconds(5);

        // Reserve an explicit gutter between the two diagonal groups. A single
        // sentence still gets the whole width. The horizontal layout is unaffected.
        bool staggered = vertical && diagonal && two;
        double gutter = staggered ? Math.Clamp(_settings.LyricsColumnGap, 0, Math.Min(40, w * .4)) : 0;
        double region = staggered ? (w - gutter) / 2 : w;

        void Sentence(string text, string translation, bool preview)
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
            if (pair)
            {
                double columnGap = Math.Min(region * .4, _settings.LyricsColumnGap);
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
                    double share = Math.Clamp(originalSize / (originalSize + translationSize), .5, .7);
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
            var color = LyricStyle.CreateBrush(preview ? _settings.LyricsNextColor : _settings.LyricsCurrentColor);
            var primary = Place(canvas, main, text, vertical, mainAlign, valign, asTranslation ? translationSize : originalSize,
                asTranslation ? translationBrush : color, start, end, position,
                preview && !asTranslation);
            if (translated)
            {
                var translatedFrame = Place(canvas, secondary, translation, verticalTranslation, secondaryAlign, valign,
                    translationSize, translationBrush, start, end, position, preview);
                if (!pair) return;
                // Anchor the two measured columns as one unit instead of pinning each to
                // the edge of a half-empty rectangle. Reposition only when the page changes.
                bool left = translationLayout == "LeftVertical";
                var first = left ? translatedFrame : primary;
                var last = left ? primary : translatedFrame;
                double firstMax = first.Width, lastMax = last.Width;
                double distance = Math.Max(0, region - firstMax - lastMax);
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
                    double slack = Math.Max(0, region - distance - first.Width - last.Width);
                    double x = mainAlign == HorizontalAlignment.Right ? slack :
                        mainAlign == HorizontalAlignment.Left ? 0 : slack / 2;
                    Canvas.SetLeft(first, origin + x);
                    Canvas.SetLeft(last, origin + x + first.Width + distance);
                }
                Pack(position);
                _pageUpdates.Add(Pack);
            }
        }
        Sentence(current, currentTranslation, false);
        int split = canvas.Children.Count;
        Sentence(next, nextTranslation, true);
        if (staggered && align != HorizontalAlignment.Center && split > 0 && canvas.Children.Count > split)
        {
            // Anchor the whole pair, keeping the gutter independent of the edge padding.
            var shift = new TranslateTransform();
            canvas.RenderTransform = shift;
            bool left = align == HorizontalAlignment.Left;
            var outside = canvas.Children.Cast<Grid>().Skip(left ? 0 : split)
                .Take(left ? split : canvas.Children.Count - split).ToArray();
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
                double margin = region;
                foreach (var frame in outside)
                {
                    var view = (Viewbox)frame.Children[0];
                    view.Measure(new Size(frame.Width, frame.Height));
                    double startX = Canvas.GetLeft(frame);
                    margin = Math.Min(margin, left ? startX + frame.Width - view.DesiredSize.Width
                        : w - startX - view.DesiredSize.Width);
                }
                shift.X = left ? -margin : margin;
            }
            Position(position);
            _pageUpdates.Add(Position);
        }
        Content = root;
        _renderSignature = signature;
    }

    // Measure using the actual WPF font, fallback glyphs and word wrapping. Only replace
    // the visible page on a boundary or a seek, never rebuild the controls on every tick.
    private Grid Place(Canvas canvas, Rect area, string text, bool vertical, HorizontalAlignment align,
        VerticalAlignment valign, double size, Brush brush,
        TimeSpan start, TimeSpan end, TimeSpan now, bool preview)
    {
        var frame = new Grid { Width = area.Width, Height = area.Height, ClipToBounds = true };
        Canvas.SetTop(frame, area.Y);
        Canvas.SetLeft(frame, area.X);
        canvas.Children.Add(frame);
        var view = new Viewbox { HorizontalAlignment = align, VerticalAlignment = valign,
            Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
        frame.Children.Add(view);
        bool rotate = vertical && _settings.LyricsWordVerticalLayout == "Rotate90" && IsMostlyWordBased(text);
        FrameworkElement Make(string value, double font)
        {
            TextBlock Block(string t) => new()
            {
                Text = t, FontSize = font, Foreground = brush, TextWrapping = TextWrapping.Wrap,
                MaxWidth = area.Width, TextAlignment = align switch
                {
                    HorizontalAlignment.Left => TextAlignment.Left,
                    HorizontalAlignment.Right => TextAlignment.Right, _ => TextAlignment.Center
                }
            };
            if (!vertical) return Block(value);
            if (rotate)
            {
                // WPF's positive rotation is clockwise: each baseline faces left.
                var rotated = Block(value);
                rotated.MaxWidth = area.Height;
                rotated.LayoutTransform = new RotateTransform(90);
                return rotated;
            }
            var panel = new WrapPanel { Orientation = Orientation.Vertical };
            double total = 0, tallest = 0;
            foreach (string token in VerticalTokens(value))
            {
                var block = Block(token);
                block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                total += block.DesiredSize.Height;
                tallest = Math.Max(tallest, block.DesiredSize.Height);
                panel.Children.Add(block);
            }
            panel.Height = Math.Max(tallest, Math.Min(area.Height, total));
            return panel;
        }
        bool Fits(string value, double font)
        {
            var block = Make(value, font);
            block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return block.DesiredSize.Width <= area.Width + .01 && block.DesiredSize.Height <= area.Height + .01;
        }

        double minimum = Math.Min(size, Math.Max(11, Math.Min(18, size * .65)));
        bool fullSize = text.Length <= 512 && Fits(text, size);
        if (fullSize || (text.Length <= 512 && Fits(text, minimum)))
        {
            if (!fullSize)
            {
                double high = size, low = minimum;
                while (high - low > .5)
                {
                    double mid = (high + low) / 2;
                    if (Fits(text, mid)) low = mid;
                    else high = mid;
                }
                size = low;
            }
            view.Child = Make(text, size);
            return frame;
        }

        int[] offsets = [.. StringInfo.ParseCombiningCharacters(text), text.Length];
        var pages = new List<(TimeSpan At, string Value)>();
        for (int i = 0; i < offsets.Length - 1;)
        {
            int low = i + 1, limit = Math.Min(i + 512, offsets.Length - 1);
            int high = Math.Min(i + 8, limit);
            while (high < limit && Fits(text[offsets[i]..offsets[high]], minimum))
            {
                low = high;
                high = Math.Min(i + (high - i) * 2, limit);
            }
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                if (Fits(text[offsets[i]..offsets[mid]], minimum)) low = mid;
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
            int page = Math.Max(0, pages.FindLastIndex(p => p.At <= position));
            if (page == shown) return;
            view.Child = Make(pages[page].Value, minimum);
            shown = page;
        }
        Update(now);
        if (pages.Count > 1) _pageUpdates.Add(Update);
        return frame;
    }

    private static IEnumerable<string> VerticalTokens(string value)
    {
        var elements = StringInfo.GetTextElementEnumerator(value);
        var word = new System.Text.StringBuilder();
        while (elements.MoveNext())
        {
            string glyph = elements.GetTextElement();
            if (IsWordCharacter(glyph[0])) { word.Append(glyph); continue; }
            if (word.Length > 0) { yield return word.ToString(); word.Clear(); }
            if (!string.IsNullOrWhiteSpace(glyph)) yield return glyph;
        }
        if (word.Length > 0) yield return word.ToString();
    }
}

