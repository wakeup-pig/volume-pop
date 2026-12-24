using System.Text;
using System.Windows.Input;

namespace VolumePop.Services;

/// <summary>
/// Global hotkey combination stored as (Win32 modifier flags, virtual-key code). Persisted in
/// settings as "mods:vk" (e.g. "3:79" = Ctrl+Alt+O) so it survives across releases.
/// </summary>
public readonly record struct HotkeySpec(uint Modifiers, uint VirtualKey)
{
    public const uint ModAlt = 0x0001;
    public const uint ModCtrl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;

    public bool IsValid => VirtualKey != 0 && (Modifiers & (ModAlt | ModCtrl | ModShift | ModWin)) != 0;

    public string Serialize() => $"{Modifiers}:{VirtualKey}";

    public static HotkeySpec? Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var parts = s.Split(':');
        if (parts.Length != 2) return null;
        if (!uint.TryParse(parts[0], out uint mods) || !uint.TryParse(parts[1], out uint vk)) return null;
        var spec = new HotkeySpec(mods, vk);
        return spec.IsValid ? spec : null;
    }

    public static string Format(string? s)
    {
        var h = Parse(s);
        return h.HasValue ? h.Value.Display : "未设置";
    }

    /// <summary>Human readable combo, e.g. "Ctrl+Alt+O" or "F9".</summary>
    public string Display
    {
        get
        {
            var parts = new List<string>(4);
            if ((Modifiers & ModCtrl) != 0) parts.Add("Ctrl");
            if ((Modifiers & ModAlt) != 0) parts.Add("Alt");
            if ((Modifiers & ModShift) != 0) parts.Add("Shift");
            if ((Modifiers & ModWin) != 0) parts.Add("Win");
            parts.Add(KeyName(VirtualKey));
            return string.Join("+", parts);
        }
    }

    public static string KeyName(uint vk)
    {
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
        if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F);
        var key = KeyInterop.KeyFromVirtualKey((int)vk);
        return key switch
        {
            Key.Space => "Space",
            Key.Left or Key.Right => "←/→",
            Key.Up or Key.Down => "↑/↓",
            Key.Return => "Enter",
            Key.Back => "Backspace",
            Key.OemPlus => "=",
            Key.OemMinus => "-",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemQuestion => "/",
            Key.OemOpenBrackets => "[",
            Key.OemCloseBrackets => "]",
            Key.OemSemicolon => ";",
            Key.OemQuotes => "'",
            Key.OemTilde => "`",
            Key.OemPipe => "\\",
            Key.Snapshot => "PrintScreen",
            Key.Next => "PageDown",
            Key.Prior => "PageUp",
            _ => key.ToString()
        };
    }
}
