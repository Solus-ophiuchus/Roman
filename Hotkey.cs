using System.Runtime.InteropServices;

// A keyboard shortcut that does what "Hey Roman" does: Roman beeps and listens for one command. Press it again while Roman is listening
// to cancel, or while voice typing to stop typing. Windows delivers the key press straight to Roman (RegisterHotKey), so Roman reads no
// other key you press and the program in front doesn't get this one. Set it in config.json as "Hotkey" ("" = no hotkey), e.g. "Ctrl+Alt+R".
sealed class HotkeyListener : NativeWindow, IDisposable
{
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
    const int WM_HOTKEY = 0x0312, Id = 0x524F;   // "RO"
    const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;

    bool registered;
    public event Action? Pressed;
    public string Spec { get; private set; } = "";

    // "Ctrl+Alt+R", "ctrl + shift + F9", "Win+Space": modifiers and one key. A key on its own would take that key away from every program,
    // so at least one modifier is needed (F13-F24 are the exception: no keyboard has them by default).
    public static bool TryParse(string spec, out uint mods, out uint vk, out string error)
    {
        mods = 0; vk = 0; error = "";
        Keys key = Keys.None; int keys = 0;
        foreach (var raw in spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl": case "control": case "strg": mods |= MOD_CONTROL; continue;
                case "alt": mods |= MOD_ALT; continue;
                case "shift": mods |= MOD_SHIFT; continue;
                case "win": case "windows": case "super": mods |= MOD_WIN; continue;
            }
            string name = raw.Length == 1 && char.IsDigit(raw[0]) ? "D" + raw : raw;
            if (!Enum.TryParse(name, true, out Keys k) || k == Keys.None || (k & Keys.Modifiers) != 0) { error = $"I don't know the key \"{raw}\"."; return false; }
            key = k; keys++;
        }
        if (keys != 1) { error = "A hotkey needs exactly one key besides Ctrl, Alt, Shift or Win."; return false; }
        bool bigF = key >= Keys.F13 && key <= Keys.F24;
        if (mods == 0 && !bigF) { error = "A hotkey needs Ctrl, Alt, Shift or Win with it, otherwise that key would stop working in every program."; return false; }
        vk = (uint)key;
        return true;
    }

    // true when Windows accepted it; otherwise error says why (often: another program already uses that combination)
    public bool Register(string spec, out string error)
    {
        Unregister();
        error = "";
        if (string.IsNullOrWhiteSpace(spec)) return false;
        if (!TryParse(spec, out uint mods, out uint vk, out error)) return false;
        if (Handle == IntPtr.Zero) CreateHandle(new CreateParams());
        if (!RegisterHotKey(Handle, Id, mods | MOD_NOREPEAT, vk))
        {
            error = $"another program already uses {spec} (Windows error {Marshal.GetLastWin32Error()}).";
            return false;
        }
        registered = true; Spec = spec;
        return true;
    }

    public void Unregister()
    {
        if (registered && Handle != IntPtr.Zero) UnregisterHotKey(Handle, Id);
        registered = false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && (int)m.WParam == Id) Pressed?.Invoke();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        Unregister();
        if (Handle != IntPtr.Zero) DestroyHandle();
    }
}
