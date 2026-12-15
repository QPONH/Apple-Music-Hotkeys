using AppleMusicOverlay.Models;

namespace AppleMusicOverlay.Services;

public enum HotkeyApplyFailureKind
{
    None,
    InternalConflict,
    InvalidKey
}

public sealed record HotkeyApplyResult(bool Success, string Message, HotkeyApplyFailureKind FailureKind = HotkeyApplyFailureKind.None, AppAction? ConflictAction = null);

public static class KeyboardHotkeyBindingManager
{
    private sealed record HotkeyInfo(
        string UiLabel, string ConflictLabel,
        Func<OverlaySettings, string> Get,
        Action<OverlaySettings, string> Set);

    private static readonly IReadOnlyDictionary<AppAction, HotkeyInfo> Hotkeys = new Dictionary<AppAction, HotkeyInfo>
    {
        [AppAction.PreviousTrack] = new("上一曲", "上一曲", s => s.KeyboardPrevious, (s, v) => s.KeyboardPrevious = v),
        [AppAction.NextTrack] = new("下一曲", "下一曲", s => s.KeyboardNext, (s, v) => s.KeyboardNext = v),
        [AppAction.TogglePlayPause] = new("播放/暂停", "播放 / 暂停", s => s.KeyboardToggle, (s, v) => s.KeyboardToggle = v),
        [AppAction.VolumeUp] = new("音量+", "Apple Music 音量 +5%", s => s.KeyboardVolumeUp, (s, v) => s.KeyboardVolumeUp = v),
        [AppAction.VolumeDown] = new("音量-", "Apple Music 音量 -5%", s => s.KeyboardVolumeDown, (s, v) => s.KeyboardVolumeDown = v)
    };

    public static Dictionary<AppAction, string> CreateSnapshot(OverlaySettings settings) =>
        Hotkeys.ToDictionary(entry => entry.Key, entry => entry.Value.Get(settings).Trim());

    public static string GetSettingValue(OverlaySettings settings, AppAction action) => Hotkeys[action].Get(settings);
    public static string GetUiLabel(AppAction action) => Hotkeys.TryGetValue(action, out var info) ? info.UiLabel : action.ToString();

    public static HotkeyApplyResult Apply(OverlaySettings settings, AppAction action, string hotkeyText)
    {
        string normalized = hotkeyText.Trim();
        if (normalized.Length > 0)
        {
            if (!HotkeyParser.TryParse(normalized, out var wanted))
                return new(false, "不支持这个按键，请改用字母、数字、方向键等。", HotkeyApplyFailureKind.InvalidKey);
            foreach (var (other, info) in Hotkeys)
            {
                if (other != action && HotkeyParser.TryParse(info.Get(settings), out var existing) && existing == wanted)
                    return new(false, $"该快捷键已被“{info.ConflictLabel}”使用。", HotkeyApplyFailureKind.InternalConflict, other);
            }
        }
        Hotkeys[action].Set(settings, normalized);
        return new(true, string.IsNullOrWhiteSpace(normalized) ? "点击“应用”后清除快捷键。" : $"已录入 {normalized}，点击“应用”后生效。");
    }
}
