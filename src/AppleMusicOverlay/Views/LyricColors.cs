using System.Windows.Media;
using AppleMusicOverlay.Models;
using AppleMusicOverlay.Services;

namespace AppleMusicOverlay.Views;

// Keep a single mutable brush per role on the UI thread. A color change repaints
// the swatch and existing lyrics without measuring or paginating the text again.
internal sealed class LyricColor(string label, Action<OverlaySettings, string> write)
{
    public string Label { get; } = label;
    public SolidColorBrush Brush { get; } = new();
    public void Store(OverlaySettings settings) => write(settings, LyricStyle.ToHex(Brush.Color));
}

internal sealed class LyricColors
{
    public LyricColor Current { get; } = new("当前句", (s, hex) => s.LyricsCurrentColor = hex);
    public LyricColor Next { get; } = new("下一句", (s, hex) => s.LyricsNextColor = hex);
    public LyricColor Translation { get; } = new("译文", (s, hex) => s.LyricsColor = hex);

    public void Load(OverlaySettings settings)
    {
        Current.Brush.Color = LyricStyle.ParseColor(settings.LyricsCurrentColor);
        Next.Brush.Color = LyricStyle.ParseColor(settings.LyricsNextColor);
        Translation.Brush.Color = LyricStyle.ParseColor(settings.LyricsColor);
    }
}
