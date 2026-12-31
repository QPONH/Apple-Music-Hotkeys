using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace AppleMusicOverlay.Views;

// Only the labels change for display. The parser and persisted bindings use their original key names.
public sealed class ShortcutButton : Button
{
    public static readonly DependencyProperty RecordingProperty =
        DependencyProperty.Register(nameof(Recording), typeof(bool), typeof(ShortcutButton));

    public bool Recording
    {
        get => (bool)GetValue(RecordingProperty);
        set => SetValue(RecordingProperty, value);
    }

    public string Text
    {
        set
        {
            string[] keys = value.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string[] labels = new string[Math.Max(0, keys.Length * 2 - 1)];
            for (int i = 0; i < keys.Length; i++)
            {
                if (i > 0) labels[i * 2 - 1] = "+";
                labels[i * 2] = keys[i] switch
                {
                    "Left" => "←", "Right" => "→", "Up" => "↑", "Down" => "↓",
                    "Space" => "空格", _ => keys[i]
                };
            }
            Content = labels.Length == 0 ? null : labels;
            AutomationProperties.SetHelpText(this, labels.Length == 0 ? "未设置" : value);
        }
    }
}
