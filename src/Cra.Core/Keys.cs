using System.Text;

namespace Cra.Core;

/// <summary>Turns names like "enter", "ctrl+c" or "shift+tab" into what a terminal sends for them.</summary>
public static class Keys
{
    static readonly Dictionary<string, string> Letters = new()      // ESC [ 1 ; modifier X
    {
        ["up"] = "A", ["down"] = "B", ["right"] = "C", ["left"] = "D", ["home"] = "H", ["end"] = "F",
        ["f1"] = "P", ["f2"] = "Q", ["f3"] = "R", ["f4"] = "S",
    };

    static readonly Dictionary<string, int> Numbers = new()         // ESC [ number ; modifier ~
    {
        ["insert"] = 2, ["ins"] = 2, ["delete"] = 3, ["del"] = 3, ["pageup"] = 5, ["pgup"] = 5, ["pagedown"] = 6, ["pgdn"] = 6,
        ["f5"] = 15, ["f6"] = 17, ["f7"] = 18, ["f8"] = 19, ["f9"] = 20, ["f10"] = 21, ["f11"] = 23, ["f12"] = 24,
    };

    /// <returns>What to send, or null if there is no such key.</returns>
    public static string? Parse(string name)
    {
        string key = name.Trim().ToLowerInvariant();
        bool ctrl = false, alt = false, shift = false;
        while (key.IndexOf('+') is var plus and > 0 && plus < key.Length - 1)
        {
            switch (key[..plus])
            {
                case "ctrl": ctrl = true; break;
                case "alt": alt = true; break;
                case "shift": shift = true; break;
                default: return null;
            }
            key = key[(plus + 1)..];
        }
        int modifier = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (ctrl ? 4 : 0);
        string before = alt ? "\x1b" : "";

        if (Letters.TryGetValue(key, out string? letter))
            return modifier > 1 ? $"\x1b[1;{modifier}{letter}" : key[0] == 'f' && key.Length == 2 ? $"\x1bO{letter}" : $"\x1b[{letter}";
        if (Numbers.TryGetValue(key, out int number))
            return modifier > 1 ? $"\x1b[{number};{modifier}~" : $"\x1b[{number}~";
        switch (key)
        {
            case "enter" or "return": return before + "\r";
            case "tab": return shift ? "\x1b[Z" : before + "\t";
            case "esc" or "escape": return before + "\x1b";
            case "space": return before + (ctrl ? "\0" : " ");
            case "backspace": return before + (ctrl ? "\b" : "\x7f");
        }
        if (key.EnumerateRunes().Count() != 1) return null;
        if (!ctrl) return before + (shift ? key.ToUpperInvariant() : key);
        return key[0] is >= 'a' and <= 'z' or '[' or '\\' or ']' or '^' or '_' ? before + (char)(char.ToUpperInvariant(key[0]) & 0x1F) : null;
    }

    /// <summary>Shows typed text with its control characters visible, for the record of what was typed.</summary>
    public static string Describe(string typed)
    {
        var s = new StringBuilder();
        foreach (char c in typed)
            s.Append(c switch { '\r' => "⏎", '\t' => "⇥", '\x1b' => "␛", '\x7f' => "⌫", < ' ' => "^" + (char)(c + 64), _ => c.ToString() });
        return s.ToString();
    }
}
