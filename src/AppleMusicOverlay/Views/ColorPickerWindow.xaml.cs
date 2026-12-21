using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AppleMusicOverlay.Models;
using AppleMusicOverlay.Services;

namespace AppleMusicOverlay.Views;

public partial class ColorPickerWindow : Window
{
    private readonly LyricColor _target;
    private readonly Action<double> _commit;
    private readonly SolidColorBrush _hueBrush = new();
    private double _hue, _saturation, _value, _opacity;
    private bool _formatting;

    internal ColorPickerWindow(LyricColor target, OverlaySettings settings, Action<double> commit)
    {
        _target = target;
        _commit = commit;
        InitializeComponent();
        Heading.Text = Title = target.Label + "颜色";
        Sample.Background = target.Brush;
        Field.Background = _hueBrush;
        _opacity = settings.LyricsOpacity;
        Percent.Text = (_opacity * 100).ToString("0.##");
        FromColor(target.Brush.Color);
        WriteHex();
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => PositionMarkers();

    private void FromColor(Color color)
    {
        (_hue, _saturation, _value) = LyricStyle.ToHsv(color, _hue);
        _target.Brush.Color = color;
        PositionMarkers();
    }

    private void PositionMarkers()
    {
        _hueBrush.Color = LyricStyle.FromHsv(_hue, 1, 1);
        Canvas.SetLeft(Ring, _saturation * Field.ActualWidth - Ring.Width / 2);
        Canvas.SetTop(Ring, (1 - _value) * Field.ActualHeight - Ring.Height / 2);
        Canvas.SetTop(HueMark, _hue * Hue.ActualHeight - HueMark.Height / 2);
    }

    private void PickStart(object sender, MouseButtonEventArgs e)
    {
        var area = (Grid)sender;
        if (area.CaptureMouse()) Pick(area, e.GetPosition(area));
    }

    private void PickMove(object sender, MouseEventArgs e)
    {
        if (sender is Grid { IsMouseCaptured: true } area) Pick(area, e.GetPosition(area));
    }

    private void PickEnd(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Grid { IsMouseCaptured: true } area) return;
        Pick(area, e.GetPosition(area));
        area.ReleaseMouseCapture();
    }

    private void Pick(Grid area, Point point)
    {
        double y = Math.Clamp(point.Y / area.ActualHeight, 0, 1);
        if (area == Hue) _hue = y;
        else
        {
            _saturation = Math.Clamp(point.X / area.ActualWidth, 0, 1);
            _value = 1 - y;
        }
        PositionMarkers();
        var color = LyricStyle.FromHsv(_hue, _saturation, _value);
        if (_target.Brush.Color == color) return;
        _target.Brush.Color = color;
        WriteHex();
    }

    // Dragging only updates the live brush. Persist once when capture ends.
    private void PickCommit(object sender, MouseEventArgs e) => Save();
    private void Save() => _commit(_opacity);

    private void WriteHex()
    {
        _formatting = true;
        Hex.ClearValue(Control.BorderBrushProperty);
        Hex.Text = LyricStyle.ToHex(_target.Brush.Color);
        _formatting = false;
    }

    private void HexChanged(object sender, TextChangedEventArgs e)
    {
        if (_formatting) return;
        string text = Hex.Text.Trim();
        if (text.Length != (text.StartsWith('#') ? 7 : 6) || !LyricStyle.TryParseColor(text, out var color))
        {
            Hex.BorderBrush = Brushes.LightCoral;
            return;
        }
        Hex.ClearValue(Control.BorderBrushProperty);
        FromColor(color);
        Save();
    }

    private void FormatHex(object sender, RoutedEventArgs e) => WriteHex();

    private void OpacityChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _opacity = LyricStyle.ParseOpacityPercent(Percent.Text, _opacity);
        Save();
    }

    private void FormatPercent(object sender, RoutedEventArgs e) => Percent.Text = (_opacity * 100).ToString("0.##");

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
        else if (e.Key == Key.Enter) Keyboard.ClearFocus();
    }

    private void MoveWindow(object sender, MouseButtonEventArgs e) => DragMove();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
