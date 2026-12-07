using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

// "Switch to Discord", "minimize everything", "snap Chrome to the left", "move this to the other monitor", "maximize this window".
// Roman looks at the windows that are open right now, picks the one you mean by its program name or title, and uses the same window
// functions as the title-bar buttons. It never closes a window. While a game or full-screen video is in front it only switches away
// from it: it will not minimize, move or resize it.

static class WindowControl
{
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr p);
    delegate bool EnumProc(IntPtr h, IntPtr p);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint flags);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern void SwitchToThisWindow(IntPtr h, bool altTab);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    const int SW_MINIMIZE = 6, SW_MAXIMIZE = 3, SW_RESTORE = 9, SW_SHOW = 5;
    const int GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000;
    const uint SWP_NOZORDER = 4, SWP_NOACTIVATE = 0x10;

    public static bool IncludeOwnWindows;   // Roman never lists its own windows; the tests use windows of their own process
    public sealed record WinInfo(IntPtr Hwnd, string Title, string Process, string Product, uint Pid);

    // ---------- which windows are open ----------

    // Windows you could switch to, in the order you used them (the one in front first)
    public static List<WinInfo> TopWindows()
    {
        var list = new List<WinInfo>();
        uint me = (uint)Environment.ProcessId;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            int len = GetWindowTextLength(h);
            if (len == 0) return true;
            int ex = GetWindowLong(h, GWL_EXSTYLE);
            if ((ex & WS_EX_TOOLWINDOW) != 0 && (ex & WS_EX_APPWINDOW) == 0) return true;
            if (GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero && (ex & WS_EX_APPWINDOW) == 0) return true;
            if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return true;   // on another virtual desktop / suspended Store app
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == me && !IncludeOwnWindows) return true;
            var cls = new StringBuilder(64); GetClassName(h, cls, 64);
            if (cls.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return true;
            var sb = new StringBuilder(len + 1); GetWindowText(h, sb, sb.Capacity);
            string proc = "", product = "";
            try
            {
                using var p = Process.GetProcessById((int)pid);
                proc = p.ProcessName;
                try { product = p.MainModule?.FileVersionInfo.ProductName ?? ""; } catch { }
            }
            catch { }
            if (proc.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) || proc.Equals("SystemSettingsBroker", StringComparison.OrdinalIgnoreCase)) return true;
            list.Add(new WinInfo(h, sb.ToString(), proc, product, pid));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    // the part of a title after the last " - " is usually the program ("Untitled - Notepad", "Inbox - Gmail - Google Chrome")
    static IEnumerable<string> Names(WinInfo w)
    {
        yield return w.Process; yield return w.Product; yield return w.Title;
        var parts = Regex.Split(w.Title, @"\s[-–—|]\s");
        if (parts.Length > 1) { yield return parts[^1]; yield return parts[0]; }
    }

    static string Norm(string s) => CommandMatcher.Normalize(Regex.Replace(s, @"\.exe$", "", RegexOptions.IgnoreCase));

    // how well a spoken name fits this window, 0..1
    public static double Score(string spoken, WinInfo w)
    {
        string n = Norm(spoken);
        if (n.Length == 0) return 0;
        double best = 0;
        var nt = n.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var cand in Names(w))
        {
            string c = Norm(cand);
            if (c.Length == 0) continue;
            double s = c == n ? 1.0 : CommandMatcher.Similarity(n, c);
            var ct = c.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (nt.Length > 0 && nt.All(t => ct.Contains(t))) s = Math.Max(s, 0.92);                                  // every word you said is in it
            else if (n.Length >= 4 && c.StartsWith(n, StringComparison.Ordinal)) s = Math.Max(s, 0.88);                 // "chrome" for "chrome browser"
            best = Math.Max(best, s);
        }
        return best;
    }

    // The window you mean by this name, or null. Of several windows of one program the one you used last wins.
    public static WinInfo? Find(string spoken, List<WinInfo>? windows = null)
    {
        windows ??= TopWindows();
        WinInfo? best = null; double bs = 0;
        foreach (var w in windows)
        {
            double s = Score(spoken, w);
            if (s > bs + 0.04) { bs = s; best = w; }   // the earlier (more recently used) window keeps a tie
        }
        return bs >= 0.82 ? best : null;
    }

    // ---------- what to do ----------

    // spec: switch|<name> · minimize|<name> · maximize|<name> · restore|<name> · snap|left|<name> · snap|right|<name> · monitor|<which>|<name> · minimize-all · restore-all
    // (a blank name means the window in front). Returns whether it worked, and a short note when it didn't.
    public static (bool Ok, string Note) Run(string spec)
    {
        var p = spec.Split('|');
        string verb = p[0];
        bool fullScreen = GpuGuard.FullScreenAppRunning();
        if (verb != "switch" && fullScreen) return (false, "A game or full-screen video is in front, so Roman won't minimize, move or resize windows. Switching to another window still works.");

        if (verb == "minimize-all" || verb == "restore-all")
        {
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
                if (verb == "minimize-all") shell.MinimizeAll(); else shell.UndoMinimizeALL();
                return (true, "");
            }
            catch (Exception ex) { return (false, "Windows didn't allow it: " + ex.Message); }
        }

        string name = (verb switch { "snap" or "monitor" => p.ElementAtOrDefault(2), _ => p.ElementAtOrDefault(1) } ?? "").Trim();
        IntPtr h;
        if (name.Length == 0 || IsThis(name)) { h = GetForegroundWindow(); if (h == IntPtr.Zero || IsShell(h)) return (false, "There is no window in front to use."); }
        else
        {
            var w = Find(name);
            if (w == null) return (false, $"I can't see a window called {name}.");
            h = w.Hwnd;
        }

        switch (verb)
        {
            case "switch": return Focus(h) ? (true, "") : (false, "Windows wouldn't bring that window to the front.");
            case "minimize": ShowWindow(h, SW_MINIMIZE); return (true, "");
            case "maximize": ShowWindow(h, SW_MAXIMIZE); return (true, "");
            case "restore": ShowWindow(h, SW_RESTORE); return (true, "");
            case "snap": return Snap(h, p[1] == "left") ? (true, "") : (false, "That window can't be resized.");
            case "monitor":
            {
                var screens = System.Windows.Forms.Screen.AllScreens;
                if (screens.Length < 2) return (false, "There is only one screen.");
                var areas = screens.Select(s => s.WorkingArea).ToList();
                var cur = System.Windows.Forms.Screen.FromHandle(h);
                int from = Array.FindIndex(screens, s => s.DeviceName == cur.DeviceName);
                int primary = Array.FindIndex(screens, s => s.Primary);
                int to = PickScreen(screens.Select(s => s.Bounds).ToList(), from, primary, p[1]);
                if (to < 0) return (false, "I don't know which screen you mean.");
                if (to == from) return (false, "It is already on that screen.");
                bool zoomed = IsZoomed(h);
                if (zoomed || IsIconic(h)) ShowWindow(h, SW_RESTORE);
                GetWindowRect(h, out RECT r);
                var moved = MoveRect(Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), areas[from], areas[to]);
                SetWindowPos(h, IntPtr.Zero, moved.X, moved.Y, moved.Width, moved.Height, SWP_NOZORDER | SWP_NOACTIVATE);
                if (zoomed) ShowWindow(h, SW_MAXIMIZE);
                return (true, "");
            }
        }
        return (false, "Unknown window action.");
    }

    static bool IsThis(string name) => Regex.IsMatch(name, @"^(?:this|that|it|the|current|window|this window|that window|the window|the current window|current window|this one|the active window|active window)$", RegexOptions.IgnoreCase);

    static bool IsShell(IntPtr h)
    {
        var cls = new StringBuilder(64); GetClassName(h, cls, 64);
        return cls.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    // Bring a window to the front. Windows only lets the program you last used do this, so a quick Alt tap (which Windows treats as
    // input from the user) comes first, then the thread-attach trick if that wasn't enough.
    static bool Focus(IntPtr h)
    {
        if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
        keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero);
        SetForegroundWindow(h);
        if (GetForegroundWindow() == h) return true;
        uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out _), me = GetCurrentThreadId();
        AttachThreadInput(me, fgThread, true);
        try { ShowWindow(h, SW_SHOW); SetForegroundWindow(h); }
        finally { AttachThreadInput(me, fgThread, false); }
        if (GetForegroundWindow() == h) return true;
        SwitchToThisWindow(h, true);
        Thread.Sleep(60);
        return GetForegroundWindow() == h;
    }

    // half of the screen the window is on (the invisible resize border Windows adds around a window is allowed for)
    static bool Snap(IntPtr h, bool left)
    {
        var scr = System.Windows.Forms.Screen.FromHandle(h).WorkingArea;
        if (IsZoomed(h) || IsIconic(h)) ShowWindow(h, SW_RESTORE);
        var half = new Rectangle(left ? scr.Left : scr.Left + scr.Width / 2, scr.Top, scr.Width / 2, scr.Height);
        GetWindowRect(h, out RECT r);
        int dl = 0, dt = 0, dr = 0, db = 0;
        if (DwmGetWindowAttribute(h, 9, out RECT f, Marshal.SizeOf<RECT>()) == 0) { dl = f.Left - r.Left; dt = f.Top - r.Top; dr = r.Right - f.Right; db = r.Bottom - f.Bottom; }
        return SetWindowPos(h, IntPtr.Zero, half.X - dl, half.Y - dt, half.Width + dl + dr, half.Height + dt + db, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    // ---------- the screen arithmetic (separate so it can be tested without a second monitor) ----------

    // Which screen does "the other one" / "left" / "monitor 2" mean? An index into the screens, or -1.
    public static int PickScreen(IReadOnlyList<Rectangle> bounds, int current, int primary, string which)
    {
        int n = bounds.Count;
        if (n < 2) return -1;
        which = which.ToLowerInvariant().Trim();
        var byX = Enumerable.Range(0, n).OrderBy(i => bounds[i].X).ThenBy(i => bounds[i].Y).ToList();
        switch (which)
        {
            case "other": case "next": case "another": case "opposite": return current < 0 ? 0 : n == 2 ? 1 - current : (current + 1) % n;
            case "left": return byX[0];
            case "right": return byX[^1];
            case "primary": case "main": case "first": case "laptop": return primary;
            case "second": case "secondary": case "external": return n == 2 ? (primary == 0 ? 1 : 0) : (n > 1 ? 1 : -1);
            case "third": return n > 2 ? 2 : -1;
        }
        return int.TryParse(which, out int k) && k >= 1 && k <= n ? k - 1 : -1;
    }

    // The same place on another screen: the window keeps its position and size relative to its screen's work area (and fits in the new one).
    public static Rectangle MoveRect(Rectangle win, Rectangle from, Rectangle to)
    {
        double fx = (win.Left - from.Left) / (double)Math.Max(1, from.Width), fy = (win.Top - from.Top) / (double)Math.Max(1, from.Height);
        int w = Math.Min(win.Width, to.Width), h = Math.Min(win.Height, to.Height);
        int x = to.Left + (int)Math.Round(fx * to.Width), y = to.Top + (int)Math.Round(fy * to.Height);
        x = Math.Clamp(x, to.Left, Math.Max(to.Left, to.Right - w)); y = Math.Clamp(y, to.Top, Math.Max(to.Top, to.Bottom - h));
        return new Rectangle(x, y, w, h);
    }

    // ---------- understanding the sentence ----------

    const string Polite = @"^\W*(?:(?:hey\s+)?(?:please\s+)?)(?:(?:can|could|would|will)\s+you\s+(?:please\s+)?|(?:i|we)\s+(?:want|need|wanna|would\s+like)\s+to\s+|let'?s\s+|go\s+ahead\s+and\s+)?";
    static readonly RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.Compiled;
    static readonly Regex MinAll = new(Polite + @"(?:(?:minimi[sz]e|hide|clear)\s+(?:all|everything|every\s+window|(?:all\s+)?(?:of\s+)?(?:the\s+|my\s+)?(?:open\s+)?windows|(?:the\s+|my\s+)?screen)|(?:show|go\s+to)\s+(?:the\s+|my\s+)?desktop)(?:\s+(?:please|now))?\W*$", Ci);
    static readonly Regex RestoreAll = new(Polite + @"(?:(?:restore|bring\s+back|unminimi[sz]e|undo\s+minimi[sz]e)\s+(?:all|everything|(?:all\s+)?(?:of\s+)?(?:the\s+|my\s+)?windows)(?:\s+(?:again|back))?|undo\s+(?:minimi[sz]e\s+all|that)|bring\s+(?:my\s+)?windows\s+back)(?:\s+(?:please|now))?\W*$", Ci);
    static readonly Regex Screens = new(Polite + @"(?:move|send|put|throw|push|shift|bring|drag|take)\s+(?<who>.+?)\s+(?:over\s+)?(?:to|onto|on|into)\s+(?:the\s+|my\s+)?(?<which>other|second|2nd|next|another|opposite|left|right|primary|main|first|1st|third|3rd|secondary|external|laptop)\s*(?:one\s+)?(?:monitor|screen|display)s?(?:\s+(?:please|now))?\W*$"
        + "|" + Polite + @"(?:move|send|put|throw|push|shift|bring|drag|take)\s+(?<who>.+?)\s+(?:over\s+)?(?:to|onto|on|into)\s+(?:the\s+|my\s+)?(?:monitor|screen|display)\s+(?<num>\d)\W*$", Ci);
    static readonly Regex SnapRx = new(Polite + @"(?:snap|dock|tile|put|move|send|push|shift|stick|pin)\s+(?:(?<who>.+?)\s+)?(?:window\s+)?(?:over\s+)?(?:to\s+|on\s+|at\s+)?(?:the\s+|my\s+)?(?<dir>left|right)(?:\s+(?:side|half|edge|of\s+(?:the|my)\s+screen|of\s+screen))?(?:\s+(?:please|now))?\W*$", Ci);
    static readonly Regex SizeRx = new(Polite + @"(?<v>minimi[sz]e|maximi[sz]e|restore)\s*(?<who>.*?)(?:\s+(?:window|please|now))*\W*$|" + Polite + @"hide\s+(?<who2>this|that|it|the\s+window|this\s+window|the\s+current\s+window)\W*$", Ci);
    static readonly Regex SwitchRx = new(Polite + @"(?:switch(?:\s+(?:over|back))?\s+to|jump\s+to|go\s+back\s+to|alt\s*-?\s*tab\s+to|focus(?:\s+on)?|bring\s+back|swap\s+to|change\s+to)\s+(?:the\s+|my\s+)?(?<name>.+?)(?:\s+(?:window|app|application|please|now))*\W*$", Ci);

    // tests replace "is there such a window open" with their own answer
    public static Func<string, bool>? ExistsOverride;

    // The window action for a sentence, or null when it isn't one (or names a window that isn't open).
    public static string? Parse(string raw, Func<string, bool>? windowExists = null)
    {
        raw = raw.Replace('’', '\'').Trim();
        if (raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 12) return null;
        windowExists ??= ExistsOverride ?? (n => Find(n) != null);
        Match m;
        if (MinAll.IsMatch(raw)) return "minimize-all";
        if (RestoreAll.IsMatch(raw)) return "restore-all";

        if ((m = Screens.Match(raw)).Success)
        {
            string? who = Who(m.Groups["who"].Value, windowExists);
            if (who == null) return null;
            string which = m.Groups["num"].Success ? m.Groups["num"].Value : Regex.Replace(m.Groups["which"].Value.ToLowerInvariant(), @"^(?:2nd)$", "second").Replace("1st", "first").Replace("3rd", "third");
            return $"monitor|{which}|{who}";
        }
        if ((m = SnapRx.Match(raw)).Success)
        {
            string? who = Who(m.Groups["who"].Value, windowExists);
            if (who == null) return null;
            return $"snap|{m.Groups["dir"].Value.ToLowerInvariant()}|{who}";
        }
        if ((m = SizeRx.Match(raw)).Success)
        {
            string v = m.Groups["v"].Success ? m.Groups["v"].Value.ToLowerInvariant() : "minimize";
            string? who = Who(m.Groups["v"].Success ? m.Groups["who"].Value : m.Groups["who2"].Value, windowExists);
            if (who == null) return null;
            v = v.StartsWith("minim") || v.StartsWith("hide") ? "minimize" : v.StartsWith("maxim") ? "maximize" : "restore";
            return $"{v}|{who}";
        }
        if ((m = SwitchRx.Match(raw)).Success)
        {
            string name = m.Groups["name"].Value.Trim(' ', '.', ',');
            if (name.Length == 0 || IsThis(name) || !windowExists(name)) return null;
            return "switch|" + name;
        }
        return null;
    }

    // who the action is about: "" for the window in front ("this", "it", nothing), a name when that window exists, null (= not for us) otherwise
    static string? Who(string said, Func<string, bool> exists)
    {
        said = Regex.Replace(said.Trim(' ', '.', ','), @"^(?:the|my)\s+", "", RegexOptions.IgnoreCase).Trim();
        if (said.Length == 0 || IsThis(said)) return "";
        said = Regex.Replace(said, @"\s+(?:window|app|application)$", "", RegexOptions.IgnoreCase).Trim();
        return exists(said) ? said : null;
    }
}
