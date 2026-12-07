using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

// "Fix this", "translate this to Hindi", "make this formal": Roman works on the text you have highlighted in the window you are in and
// replaces it right there - no copying and pasting by you. It presses Ctrl+C to take the selected text, lets the language model work on
// it, and presses Ctrl+V to put the result in its place; whatever was on your clipboard before is put back afterwards. Ctrl+Z in that
// program undoes the replacement. "Summarize this" and "explain this" don't replace anything: they show the result and put it on the clipboard.
// It will not do this in a console / terminal window (Ctrl+C there stops running programs), in a window that runs as administrator
// (Windows drops the keystrokes), or while a game or full-screen video is in front. The text is never written to the log.

sealed record SelResult(bool Ok, string Title, string Body, int Chars);

static class SelectionTools
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    const ushort VK_CONTROL = 0x11, VK_C = 0x43, VK_V = 0x56;
    const int MaxChars = 8000;

    // Ctrl+C in these stops whatever is running instead of copying
    static readonly HashSet<string> TerminalClasses = new(StringComparer.OrdinalIgnoreCase)
        { "ConsoleWindowClass", "CASCADIA_HOSTING_WINDOW_CLASS", "VirtualConsoleClass", "mintty", "PuTTY", "Alacritty", "org.wezfurlong.wezterm", "PseudoConsoleWindow" };
    static readonly HashSet<string> TerminalProcesses = new(StringComparer.OrdinalIgnoreCase)
        { "cmd", "powershell", "pwsh", "windowsterminal", "wt", "conhost", "openconsole", "wezterm-gui", "alacritty", "putty", "kitty", "mintty", "bash", "ubuntu", "wsl", "wslhost" };

    // is the window in front a place where Ctrl+C means "stop"?
    public static bool IsTerminal(IntPtr hwnd, out string process)
    {
        process = "";
        var cls = new StringBuilder(128); GetClassName(hwnd, cls, 128);
        GetWindowThreadProcessId(hwnd, out uint pid);
        try { process = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { }
        return TerminalClasses.Contains(cls.ToString()) || TerminalProcesses.Contains(process);
    }

    // ----- the clipboard as it was (best effort: text, rich text, HTML, pictures, file lists) -----

    sealed class Snapshot
    {
        public readonly Dictionary<string, object> Items = new();
        public bool WasEmpty;
        public static Snapshot Take()
        {
            var s = new Snapshot();
            var data = Clipboard.GetDataObject();
            var formats = data?.GetFormats(false) ?? Array.Empty<string>();
            s.WasEmpty = formats.Length == 0;
            foreach (var f in formats)
            {
                try
                {
                    object? o = data!.GetData(f, false);
                    if (o is string or string[] or System.Collections.Specialized.StringCollection) s.Items[f] = o;
                    else if (o is Bitmap bmp) s.Items[f] = new Bitmap(bmp);
                    else if (o is MemoryStream ms) s.Items[f] = ms.ToArray();
                    else if (o is byte[] b) s.Items[f] = b;
                }
                catch { }
            }
            return s;
        }

        // false when something was on the clipboard that could not be kept
        public bool Complete => WasEmpty || Items.Count > 0;

        public void Restore()
        {
            if (Items.Count == 0) { try { Clipboard.Clear(); } catch { } return; }
            var o = new DataObject();
            foreach (var kv in Items)
            {
                try { o.SetData(kv.Key, kv.Value is byte[] bytes ? new MemoryStream(bytes) : kv.Value); } catch { }
            }
            Clipboard.SetDataObject(o, true, 10, 50);
        }
    }

    // ----- what to do -----

    // op: grammar | translate:<language> | rewrite:<style> | upper | lower | unwrap (replace the selection) | summarize | explain (show the result)
    public static async Task<SelResult> RunAsync(string op, Config cfg)
    {
        string verb = op.Split(':')[0], arg = op.Contains(':') ? op[(op.IndexOf(':') + 1)..] : "";
        bool replace = verb is "grammar" or "translate" or "rewrite" or "upper" or "lower" or "unwrap";

        var target = GetForegroundWindow();
        if (target == IntPtr.Zero) return new(false, "No window in front", "Click into the text first.", 0);
        if (IsTerminal(target, out string proc))
            return new(false, "Not in a terminal", $"Ctrl+C in {(proc.Length > 0 ? proc : "a terminal")} stops running programs, so Roman won't press it there. Use the clipboard instead: copy the text, then say \"fix the clipboard\".", 0);
        if (TextInput.ForegroundIsElevated())
            return new(false, "This window runs as administrator", "Windows won't let Roman copy or paste there. Copy the text yourself and say \"fix the clipboard\".", 0);
        if (GpuGuard.FullScreenAppRunning())
            return new(false, "A full-screen app is in front", "Roman doesn't press keys over a game or a full-screen video.", 0);
        if (!cfg.UseLlm || !LlmRouter.Available(cfg.LlmModel))
            if (verb is not ("upper" or "lower" or "unwrap"))
                return new(false, "This needs Roman Brain", "Fixing, translating, rewriting and summarizing are done by the language model, which isn't installed or is switched off.", 0);

        var snap = Snapshot.Take();
        if (!snap.Complete) return new(false, "Roman can't keep your clipboard safe", "Something is on the clipboard that Roman can't save and restore, so it didn't touch it. Copy the text yourself and say \"fix the clipboard\".", 0);

        string? selected = null;
        try
        {
            // take the selection: clear the clipboard so that anything that arrives afterwards is the selection
            try { Clipboard.Clear(); } catch { }
            uint seq = GetClipboardSequenceNumber();
            for (int attempt = 0; attempt < 2 && selected == null; attempt++)   // a busy program can miss the first Ctrl+C
            {
                if (GetForegroundWindow() != target) { snap.Restore(); return new(false, "You switched windows", "Roman copies from the window that was in front when you asked. Ask again.", 0); }
                if (!TextInput.Chord(VK_CONTROL, VK_C)) { snap.Restore(); return new(false, "Windows refused the keys", "Roman couldn't press Ctrl+C in this window.", 0); }
                for (int i = 0; i < 24; i++)   // up to 0.6 s per try: a browser can be slow to answer
                {
                    await Task.Delay(25);
                    if (GetClipboardSequenceNumber() != seq) { try { if (Clipboard.ContainsText()) { selected = Clipboard.GetText(); break; } } catch { } }
                }
            }
            if (string.IsNullOrWhiteSpace(selected)) { snap.Restore(); return new(false, "Nothing is selected", "Highlight the text first, then ask again.", 0); }
            if (replace && selected.Length > MaxChars)
            {
                snap.Restore();
                return new(false, "That's too much text", $"{selected.Length:N0} characters are selected; Roman can replace up to {MaxChars:N0} at a time. Select less.", 0);
            }

            var (ok, output, title) = await ClipboardTools.TransformAsync(verb, arg, selected, cfg);
            if (!ok) { snap.Restore(); return new(false, "I couldn't do that", title, 0); }

            if (!replace)
            {
                // shown and put on the clipboard; what was there before can be brought back with "restore the clipboard"
                snap.Restore();
                ClipboardTools.Put(output);
                return new(true, title + " - copied to the clipboard", Preview(output), output.Length);
            }

            // still the same window? the model may have taken a few seconds
            if (GetForegroundWindow() != target) { snap.Restore(); return new(false, "You switched windows", "Roman didn't paste into the new window. Ask again where you want it.", 0); }
            Clipboard.SetDataObject(output, true, 10, 50);
            if (!TextInput.Chord(VK_CONTROL, VK_V)) { snap.Restore(); return new(false, "Windows refused the keys", "Roman couldn't press Ctrl+V in this window.", 0); }
            await Task.Delay(450);   // the program reads the clipboard a moment after the key press
            snap.Restore();
            return new(true, title + " - replaced in place", Preview(output) + "\n\n(Ctrl+Z undoes it)", output.Length);
        }
        catch
        {
            try { snap.Restore(); } catch { }
            throw;
        }
    }

    // Presses Ctrl+V in the window in front ("reply to this and paste it")
    public static async Task<bool> PasteAsync()
    {
        var target = GetForegroundWindow();
        if (target == IntPtr.Zero || IsTerminal(target, out _) || TextInput.ForegroundIsElevated() || GpuGuard.FullScreenAppRunning()) return false;
        bool ok = TextInput.Chord(VK_CONTROL, VK_V);
        await Task.Delay(300);
        return ok;
    }

    static string Preview(string text) => text.Length > 1500 ? text[..1500] + "..." : text;
}
