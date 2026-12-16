using Absentia.Core.Localization;

namespace Absentia.Core;

/// <summary>escape 序列配置里使用的按键名 → 虚拟键码。</summary>
public static class VkNames
{
    private static readonly Dictionary<string, int> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Esc"] = 0x1B,
        ["Escape"] = 0x1B,
        ["LeftShift"] = 0xA0,
        ["RightShift"] = 0xA1,
        ["LeftCtrl"] = 0xA2,
        ["RightCtrl"] = 0xA3,
        ["LeftAlt"] = 0xA4,
        ["RightAlt"] = 0xA5,
        ["Space"] = 0x20,
        ["Tab"] = 0x09,
        ["Enter"] = 0x0D,
        ["Backspace"] = 0x08,
        ["Up"] = 0x26,
        ["Down"] = 0x28,
        ["Left"] = 0x25,
        ["Right"] = 0x27,
        ["F1"] = 0x70,
        ["F2"] = 0x71,
        ["F3"] = 0x72,
        ["F4"] = 0x73,
        ["F5"] = 0x74,
        ["F6"] = 0x75,
        ["F7"] = 0x76,
        ["F8"] = 0x77,
        ["F9"] = 0x78,
        ["F10"] = 0x79,
        ["F11"] = 0x7A,
        ["F12"] = 0x7B,
        ["CapsLock"] = 0x14,
        ["NumLock"] = 0x90,
        ["ScrollLock"] = 0x91,
        ["Insert"] = 0x2D,
        ["Delete"] = 0x2E,
        ["Home"] = 0x24,
        ["End"] = 0x23,
        ["PageUp"] = 0x21,
        ["PageDown"] = 0x22,
        ["MouseLeft"] = 0x0201,
        ["MouseRight"] = 0x0204,
        ["MouseMiddle"] = 0x0207,
    };

    // 0-9 / A-Z 直接支持
    public static bool TryParse(string name, out EscapeInput input)
    {
        input = default;
        if (string.IsNullOrWhiteSpace(name))
            return false;

        name = name.Trim();

        if (Map.TryGetValue(name, out var vk))
        {
            input = name.StartsWith("Mouse", StringComparison.OrdinalIgnoreCase)
                ? EscapeInput.Mouse(vk == 0x0201 ? 1 : vk == 0x0204 ? 2 : 3)
                : EscapeInput.Key(vk);
            return true;
        }

        if (name.Length == 1)
        {
            var c = char.ToUpperInvariant(name[0]);
            if (c is >= 'A' and <= 'Z')
            {
                input = EscapeInput.Key(c);
                return true;
            }

            if (c is >= '0' and <= '9')
            {
                input = EscapeInput.Key(c);
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<EscapeInput> ParseSequence(IEnumerable<string> names, out string? error)
    {
        var list = new List<EscapeInput>();
        error = null;
        foreach (var name in names)
        {
            if (!TryParse(name, out var input))
            {
                error = CoreLoc.Format("vk.unknownKeyFormat", "未知按键名：{0}", name);
                return list;
            }

            list.Add(input);
        }

        if (list.Count == 0)
            error = CoreLoc.Get("vk.emptySequence", "序列不能为空");
        return list;
    }
}
