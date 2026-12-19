namespace ScreenRec.Core;

/// <summary>ホットキーの組み合わせ（例: Ctrl+Alt+R）。文字列との相互変換と、Windows の仮想キーコードを持つ。</summary>
public sealed record HotkeyGesture(bool Ctrl, bool Alt, bool Shift, bool Win, uint VirtualKey, string KeyName)
{
    /// <summary>RegisterHotKey に渡す修飾キーのビット。</summary>
    public uint Modifiers => (Alt ? 0x1u : 0) | (Ctrl ? 0x2u : 0) | (Shift ? 0x4u : 0) | (Win ? 0x8u : 0);

    public bool HasModifier => Ctrl || Alt || Shift || Win;

    public override string ToString()
    {
        var parts = new List<string>();
        if (Ctrl) parts.Add("Ctrl");
        if (Alt) parts.Add("Alt");
        if (Shift) parts.Add("Shift");
        if (Win) parts.Add("Win");
        parts.Add(KeyName);
        return string.Join("+", parts);
    }

    private static readonly Dictionary<string, uint> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PrintScreen"] = 0x2C, ["Pause"] = 0x13, ["Insert"] = 0x2D, ["Delete"] = 0x2E,
        ["Home"] = 0x24, ["End"] = 0x23, ["PageUp"] = 0x21, ["PageDown"] = 0x22,
        ["Space"] = 0x20, ["Left"] = 0x25, ["Up"] = 0x26, ["Right"] = 0x27, ["Down"] = 0x28,
    };

    /// <summary>仮想キーコードから表示名を得る。ホットキーに使えないキーなら null。</summary>
    public static string? NameOf(uint vk)
    {
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();          // A〜Z
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();          // 0〜9
        if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x70 + 1);          // F1〜F24
        foreach (var kv in NamedKeys)
            if (kv.Value == vk) return kv.Key;
        return null;
    }

    public static HotkeyGesture? FromVirtualKey(bool ctrl, bool alt, bool shift, bool win, uint vk)
    {
        string? name = NameOf(vk);
        if (name == null) return null;
        var g = new HotkeyGesture(ctrl, alt, shift, win, vk, name);
        return g.IsUsable ? g : null;
    }

    /// <summary>修飾キーなしで使えるのはファンクションキーなど一部だけ（文字キー単独は入力の邪魔になる）。</summary>
    public bool IsUsable
    {
        get
        {
            if (HasModifier) return true;
            return (VirtualKey >= 0x70 && VirtualKey <= 0x87) || VirtualKey == 0x2C || VirtualKey == 0x13;
        }
    }

    public static bool TryParse(string? text, out HotkeyGesture? gesture)
    {
        gesture = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        bool ctrl = false, alt = false, shift = false, win = false;
        string? key = null;
        foreach (string raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    ctrl = true;
                    break;
                case "alt":
                    alt = true;
                    break;
                case "shift":
                    shift = true;
                    break;
                case "win":
                case "windows":
                    win = true;
                    break;
                default:
                    if (key != null) return false; // キーが 2 つある
                    key = raw;
                    break;
            }
        }
        if (key == null) return false;

        uint vk;
        string name;
        if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]))
        {
            char c = char.ToUpperInvariant(key[0]);
            vk = c;
            name = c.ToString();
        }
        else if ((key[0] == 'F' || key[0] == 'f') && int.TryParse(key.AsSpan(1), out int fn) && fn >= 1 && fn <= 24)
        {
            vk = (uint)(0x70 + fn - 1);
            name = "F" + fn;
        }
        else if (NamedKeys.TryGetValue(key, out uint named))
        {
            vk = named;
            name = NamedKeys.Keys.First(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            return false;
        }

        var g = new HotkeyGesture(ctrl, alt, shift, win, vk, name);
        if (!g.IsUsable) return false;
        gesture = g;
        return true;
    }
}
