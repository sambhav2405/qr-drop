// Global keyboard shortcuts: what exists, what the user chose, and which combos are allowed.
// This file has no window code, so a future Mac/Linux app can reuse the model (list, saved choice, rules);
// only the part that talks to the operating system (HotkeyWin, at the bottom) is Windows-only.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace QRDrop;

public sealed class HotkeyDef
{
    public string Id, Name, Help;     // Help: one friendly line, shown on the first-run window
    public uint Mods, Vk;             // default combo (Mods: Alt=1 Ctrl=2 Shift=4 Win=8)
    public int NativeId;              // number the operating system knows it by
}

public sealed class HotkeySetting
{
    public bool On { get; set; } = true;
    public uint Mods { get; set; }
    public uint Vk { get; set; }
}

public sealed class HotkeyFile
{
    public bool Decided { get; set; }          // false until the person has seen the first-run window
    public int Seen { get; set; }              // how many shortcuts existed when they last decided (a new one asks again)
    public Dictionary<string, HotkeySetting> List { get; set; } = new();
}

public static class HotkeyModel
{
    public const uint Alt = 1, Ctrl = 2, Shift = 4, Win = 8;

    /// Add new shortcuts here; they get a switch in Settings and are announced once after an update.
    public static readonly List<HotkeyDef> All = new()
    {
        new HotkeyDef { Id = "show", NativeId = 1, Name = "Open QR Drop", Mods = Ctrl | Alt, Vk = 'Q',
            Help = "Send the clipboard or a file to your phone, and show the pairing QR." },
        new HotkeyDef { Id = "send", NativeId = 2, Name = "Send copied", Mods = Ctrl | Alt, Vk = 'S',
            Help = "Send whatever text or file is currently copied to your phone right away." },
        new HotkeyDef { Id = "snip", NativeId = 3, Name = "Snip & send", Mods = Ctrl | Alt, Vk = 'P',
            Help = "Capture any region of your screen and send it straight to your phone." },
    };

    public static HotkeyFile Load(string dataDir)
    {
        HotkeyFile f = null;
        try { f = JsonSerializer.Deserialize<HotkeyFile>(File.ReadAllText(Path.Combine(dataDir, "hotkeys.json"))); } catch { }
        f ??= new HotkeyFile();
        foreach (var d in All)
            if (!f.List.TryGetValue(d.Id, out var s) || s.Vk == 0) f.List[d.Id] = new HotkeySetting { On = true, Mods = d.Mods, Vk = d.Vk };
        return f;
    }

    public static void Save(string dataDir, HotkeyFile f)
    {
        try { File.WriteAllText(Path.Combine(dataDir, "hotkeys.json"), JsonSerializer.Serialize(f)); } catch { }
    }

    /// True when a shortcut is new since the person last decided (first run, or an update added one).
    public static bool NeedsAsking(HotkeyFile f) => !f.Decided || f.Seen < All.Count;

    public static string Format(uint mods, uint vk)
    {
        var p = new List<string>();
        if ((mods & Ctrl) != 0) p.Add("Ctrl");
        if ((mods & Alt) != 0) p.Add("Alt");
        if ((mods & Shift) != 0) p.Add("Shift");
        if ((mods & Win) != 0) p.Add("Win");
        p.Add(KeyName(vk));
        return string.Join("+", p);
    }

    static string KeyName(uint vk) =>
        vk >= 'A' && vk <= 'Z' || vk >= '0' && vk <= '9' ? ((char)vk).ToString()
        : vk >= 0x70 && vk <= 0x87 ? "F" + (vk - 0x6F)
        : vk switch { 0x20 => "Space", 0x0D => "Enter", 0x09 => "Tab", 0x1B => "Esc", 0x2D => "Insert", 0x2E => "Delete",
                      0x24 => "Home", 0x23 => "End", 0x21 => "PageUp", 0x22 => "PageDown", _ => "Key" + vk };

    // combos Windows or everyday editing already own
    static readonly HashSet<(uint, uint)> Taken = new()
    {
        (Ctrl | Alt, 0x2E), (Ctrl | Shift, 0x1B), (Alt, 0x09), (Alt, 0x73), (Alt, 0x1B), (Alt, 0x20), (Ctrl, 0x1B),
        (Ctrl | Alt, 0x09), (Alt | Shift, 0x09), (Ctrl, 0x09),
    };

    /// Returns a short reason if the combo cannot be used, or null if it is fine.
    /// (The operating system has the last word: registering can still fail if another app holds it.)
    public static string Check(string id, uint mods, uint vk, HotkeyFile f)
    {
        bool modKey = vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C;
        if (vk == 0 || modKey) return "Press a letter, number or F-key together with Ctrl, Alt or Win.";
        if ((mods & (Ctrl | Alt | Win)) == 0) return "Use Ctrl, Alt or Win together with the key.";
        if (Taken.Contains((mods, vk))) return "Windows already uses that combination.";
        if ((mods & Win) != 0) return "Windows keeps most Win shortcuts for itself. Try Ctrl+Alt.";
        if (mods == Ctrl && (vk is 'A' or 'C' or 'V' or 'X' or 'Z' or 'Y' or 'S' or 'F' or 'P' or 'N' or 'O' or 'W' or 'T'))
            return "That is a normal editing shortcut. Add Alt or Shift.";
        foreach (var d in All)
            if (d.Id != id && f.List.TryGetValue(d.Id, out var o) && o.On && o.Mods == mods && o.Vk == vk)
                return $"Already used for “{d.Name}”.";
        return null;
    }
}

#if WINDOWS
public static class HotkeyWin
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
    const uint NoRepeat = 0x4000;

    public static bool Register(IntPtr hwnd, HotkeyDef d, HotkeySetting s) => RegisterHotKey(hwnd, d.NativeId, s.Mods | NoRepeat, s.Vk);
    public static void Unregister(IntPtr hwnd, HotkeyDef d) => UnregisterHotKey(hwnd, d.NativeId);
}
#endif
