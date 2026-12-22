using System.Windows.Input;

namespace SoundVault.App.Services;

/// <summary>分區導覽鍵位動作。</summary>
public enum ZoneNavAction
{
    None,
    MoveUp,
    MoveDown,
    MoveLeft,
    MoveRight,
    FocusLeftZone,
    FocusRightZone
}

/// <summary>
/// 將方向鍵、WASD、Q/E 與 Ctrl+←/→ 統一映射為分區導覽動作，
/// 嚴格依修飾鍵區分單鍵導覽與既有 Ctrl/Alt/Shift 快捷鍵。
/// </summary>
public static class ZoneKeyMap
{
    public static ZoneNavAction Resolve(Key key, ModifierKeys modifiers)
    {
        if (modifiers == ModifierKeys.Control)
        {
            return key switch
            {
                Key.Left => ZoneNavAction.FocusLeftZone,
                Key.Right => ZoneNavAction.FocusRightZone,
                _ => ZoneNavAction.None
            };
        }

        if (modifiers != ModifierKeys.None) return ZoneNavAction.None;

        return key switch
        {
            Key.Up or Key.W => ZoneNavAction.MoveUp,
            Key.Down or Key.S => ZoneNavAction.MoveDown,
            Key.Left or Key.A => ZoneNavAction.MoveLeft,
            Key.Right or Key.D => ZoneNavAction.MoveRight,
            Key.Q => ZoneNavAction.FocusLeftZone,
            Key.E => ZoneNavAction.FocusRightZone,
            _ => ZoneNavAction.None
        };
    }
}
