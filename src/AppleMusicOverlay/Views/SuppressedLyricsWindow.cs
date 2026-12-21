using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AppleMusicOverlay.Services;

namespace AppleMusicOverlay.Views;

public partial class SuppressedLyricsWindow : Window
{
    private readonly LyricsService _lyricsService;
    public event Action? Changed;

    public SuppressedLyricsWindow(LyricsService lyricsService)
    {
        _lyricsService = lyricsService;
        InitializeComponent();
        Refresh();
    }

    private void Refresh()
    {
        var map = _lyricsService.GetRejectedMap();
        Tracks.ItemsSource = map.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new
        {
            p.Key,
            Name = p.Key.Trim().Replace("\n", " — "),
            Detail = p.Value.Count >= LyricsService.AllProviderNames.Length
                ? "全部来源已排除"
                : "已排除 " + string.Join("、", p.Value.Select(LyricsService.DisplayName))
        }).ToArray();
        Empty.Visibility = map.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RestoreAll.IsEnabled = map.Count != 0;
        CountText.Text = $"共 {map.Count} 首";
    }

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key }) return;
        _lyricsService.UnblockTrack(key);
        Refresh();
        Changed?.Invoke();
    }

    private void RestoreAll_Click(object sender, RoutedEventArgs e)
    {
        _lyricsService.ClearBlocked();
        Refresh();
        Changed?.Invoke();
    }

    private void MoveWindow(object sender, MouseButtonEventArgs e) => DragMove();
}
