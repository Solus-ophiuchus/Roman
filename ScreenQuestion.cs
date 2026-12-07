using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

// "What's the answer to this question?": Roman looks at the window you are in, reads its text with Windows' own offline text
// recognition (OCR), and the local language model works out the multiple-choice question and picks an option. The answer is shown in a
// small window that never takes the keyboard focus (nothing is read aloud). Nothing is clicked for you, nothing leaves this PC, the picture of
// your screen is never saved, and the question text is never written to the log.
// It reads text only: a question that depends on a picture or diagram cannot be answered.

sealed record McqAnswer(bool Found, string Label, string OptionText, string Reasoning, string Message, int CharsRead, long Ms);

static class ScreenReader
{
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);

    // The window that has the focus (what you are looking at), or the whole screen when that is the desktop or nothing sensible.
    public static Bitmap Capture(bool wholeScreen, out string what)
    {
        var fg = GetForegroundWindow();
        Rectangle area = Rectangle.Empty; what = "screen";
        if (!wholeScreen && fg != IntPtr.Zero && !IsIconic(fg))
        {
            var cls = new StringBuilder(64); GetClassName(fg, cls, 64);
            GetWindowThreadProcessId(fg, out uint pid);
            bool desktop = cls.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
            if (!desktop && pid != Environment.ProcessId)
            {
                RECT r;
                if (DwmGetWindowAttribute(fg, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out r, Marshal.SizeOf<RECT>()) != 0) GetWindowRect(fg, out r);
                var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                var screen = System.Windows.Forms.Screen.FromHandle(fg).Bounds;
                rect.Intersect(screen);
                if (rect.Width >= 200 && rect.Height >= 150) { area = rect; what = "window"; }
            }
        }
        if (area.IsEmpty)
        {
            var screen = fg != IntPtr.Zero ? System.Windows.Forms.Screen.FromHandle(fg) : System.Windows.Forms.Screen.PrimaryScreen!;
            area = screen.Bounds;
        }
        var bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(area.Location, Point.Empty, area.Size);
        return bmp;
    }

    // The text on the picture, in reading order (see ScreenOcr: Windows' recognizer plus a second look at what it skipped).
    public static Task<string> ReadTextAsync(Bitmap bmp) => ScreenOcr.ReadTextAsync(bmp);
}

static class Mcq
{
    const string SystemPrompt =
        "You answer multiple-choice questions. The text below was read from the user's screen by OCR, so it may also contain browser menus, " +
        "buttons, timers, page titles and spelling mistakes made by the OCR; ignore all of that. OCR also garbles maths symbols: a percent sign " +
        "often comes out as \"0/0\" or \"/0\" (15% becomes \"150/0\"), a power such as 2^5 may come out as \"2A5\" or \"25\", a letter x may come out as K, " +
        "and +, -, x, / and = may be missing or changed, and \"[?]\" marks writing the OCR could not read; use the options and common sense to " +
        "restore what was meant. Find the multiple-choice question and its options (if several questions are visible, take the first complete " +
        "one). Think it through in at most six short lines: for a calculation or an equation, test the options by putting them back into the " +
        "question instead of solving it from scratch, and check every step of arithmetic; watch for words like NOT, EXCEPT and LEAST. If an " +
        "approach leads nowhere (an answer that is not among the options), do not repeat it: pick the option that fits best. " +
        "Then write the last line exactly as\n" +
        "ANSWER: <the option's label as shown on the screen> | <the option's text>\n" +
        "If more than one option is correct (\"select all that apply\"), give the labels separated by commas. " +
        "If the text ends with exact calculator results, they were worked out by a computer from the numbers on the screen: trust them over your own " +
        "arithmetic, but use them only when they belong to the question, and pick the option that equals them. " +
        "If there is no multiple-choice question on the screen, write: ANSWER: NONE";

    // true once the model has finished its last line (so there is no need to wait for it to stop by itself)
    static bool Finished(string text) => Regex.IsMatch(text, @"ANSWER\s*:[^\r\n]+\n");

    public static async Task<McqAnswer> AnswerAsync(Config cfg)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string text, what = "test picture";
        // ROMAN_TEST_SCREEN=<picture>: read that picture instead of the real screen (tests)
        string? test = TestHooks.Active ? Environment.GetEnvironmentVariable("ROMAN_TEST_SCREEN") : null;
        AnswerOverlay.Dismiss();   // an earlier answer must not be read as part of the screen
        using (var bmp = test != null ? new Bitmap(test) : ScreenReader.Capture(cfg.McqWholeScreen, out what))
            text = await ScreenReader.ReadTextAsync(bmp);
        long readMs = sw.ElapsedMilliseconds;
        var answer = await AnswerFromTextAsync(text, cfg, sw);
        Log.Write($"        screen question: read {answer.CharsRead} characters from the {what} in {readMs} ms; " +
                  (answer.Found ? $"the model chose '{answer.Label}'" : "no answer: " + answer.Message) + $" ({answer.Ms} ms in all)");   // never the question itself
        return answer;
    }

    public static async Task<McqAnswer> AnswerFromTextAsync(string text, Config cfg, System.Diagnostics.Stopwatch? sw = null)
    {
        sw ??= System.Diagnostics.Stopwatch.StartNew();
        text = Regex.Replace(text, @"[ \t]{3,}", "   ").Trim();
        // a radio button in front of an option is read as a stray letter or digit ("O C) Carbon dioxide"): drop it
        text = Regex.Replace(text, @"(?m)^[ \t]*[O0o○●◯©@][ \t]+(?=[\(\[]?[A-Za-z0-9]{1,3}[\)\]\.:])", "");
        if (text.Length < 25) return new McqAnswer(false, "", "", "", "I couldn't read any text on the screen.", text.Length, sw.ElapsedMilliseconds);
        if (text.Length > 4000) text = text[..4000];
        string user = "Screen text:\n---\n" + text + "\n---" + CalculatorNotes(text);
        var phrases = LlmRouter.SafePhrases(cfg.Commands);
        string raw = await LlmRouter.GenerateAsync(SystemPrompt, user, 450, phrases, cfg.LlmModel, Finished);
        if (!Regex.IsMatch(raw, @"ANSWER\s*:", RegexOptions.IgnoreCase))
        {
            // It was still thinking when it ran out of room. When the screen really has labelled options, make it pick the one that fits
            // best; otherwise it may still say there is no question.
            string push = HasLabelledOptions(text)
                ? "\n\nI have to stop here and choose the option that fits best.\nANSWER:"
                : "\n\nI have to stop here. If there is no multiple-choice question on the screen I will say so.\nANSWER:";
            string end = await LlmRouter.GenerateAsync(SystemPrompt, user, 30, phrases, cfg.LlmModel, t => t.Contains('\n'), default, raw + push);
            raw = raw + "\n\nANSWER:" + end;
        }
        var a = ParseAnswer(raw) with { CharsRead = text.Length, Ms = sw.ElapsedMilliseconds };
        if (a.Found && a.OptionText.Length == 0) a = a with { OptionText = OptionText(text, a.Label) };   // only the label was given: add the option's words
        return a;
    }

    // Arithmetic on the screen ("What is 15% of 240?", "3 + 4 x 2", "square root of 144") is worked out exactly in code, because a small
    // language model slips on sums. The results go after the screen text, and an option whose number equals a result is pointed out.
    public static string CalculatorNotes(string text)
    {
        var found = Calc.FindIn(text);
        if (found.Count == 0) return "";
        var options = Regex.Matches(text, @"(?<![A-Za-z0-9])\(?(?<l>[A-Ha-h]|[1-9])[\)\.:]\s*(?<n>-?\d[\d,]*(?:\.\d+)?)")
            .Select(m => (Label: m.Groups["l"].Value, Value: double.TryParse(m.Groups["n"].Value.Replace(",", ""), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : double.NaN))
            .Where(o => !double.IsNaN(o.Value)).ToList();
        var sb = new StringBuilder("\nExact calculator results:");
        foreach (var (note, value) in found)
        {
            sb.Append("\n- ").Append(note);
            var hit = options.Where(o => Math.Abs(o.Value - value) <= 1e-9 * Math.Max(1, Math.Abs(value)) + 1e-9).Select(o => o.Label).Distinct().ToList();
            if (hit.Count == 1) sb.Append("   (option ").Append(hit[0]).Append(" has this value)");
        }
        return sb.ToString();
    }

    // two or more lines that start like an option: "A.", "(b)", "C)", "3."
    static bool HasLabelledOptions(string text) =>
        Regex.Matches(text, @"(?m)^[ \t]*[\(\[]?(?:[A-Ha-h]|[1-9])[\)\]\.:][ \t]+\S").Count >= 2;

    // The model's last "ANSWER: B | Paris" line (and what it said before, as the reasoning)
    public static McqAnswer ParseAnswer(string raw)
    {
        var all = Regex.Matches(raw, @"ANSWER\s*:\s*(?<a>[^\r\n]+)", RegexOptions.IgnoreCase);
        if (all.Count == 0) return new McqAnswer(false, "", "", Clip(raw), "The model didn't give an answer.", 0, 0);
        var m = all[^1];
        string reasoning = Clip(raw[..m.Index].Trim());
        string a = m.Groups["a"].Value.Trim().Trim('*', '`', ' ');
        if (a.StartsWith("NONE", StringComparison.OrdinalIgnoreCase) || a.Length == 0)
            return new McqAnswer(false, "", "", reasoning, "I can't see a multiple-choice question on the screen.", 0, 0);
        a = Regex.Replace(a, @"^(?:option|choice|answer)\s+", "", RegexOptions.IgnoreCase);
        string label, option = "";
        int bar = a.IndexOf('|');
        if (bar >= 0) { label = a[..bar].Trim(); option = a[(bar + 1)..].Trim(); }
        else
        {
            // "D) Pacific Ocean", "B. Paris", "(a) Mars", "C"
            var lm = Regex.Match(a, @"^\(?(?<l>[A-Za-z]|\d{1,2}|[ivxIVX]{1,4})(?:[\)\.:]|\s|$)\s*(?<o>.*)$");
            if (lm.Success && !(a.Length > 1 && char.IsLetter(a[0]) && char.IsLetter(a[1]) && lm.Groups["l"].Length == 1)) { label = lm.Groups["l"].Value; option = lm.Groups["o"].Value; }
            else { label = ""; option = a; }   // the model wrote the option's text without its label
        }
        label = label.Trim('(', ')', '.', ':', ' ', '*', '`');
        if (label.Length > 24 || (label.Length == 0 && option.Trim().Length == 0)) return new McqAnswer(false, "", "", reasoning, "The model's answer wasn't clear.", 0, 0);
        // the label as it is on the screen: capital letters and numbers as they are; "(a)" style quizzes also read fine as "A"
        if (label.Length > 0 && !label.Any(char.IsDigit)) label = label.ToUpperInvariant();
        return new McqAnswer(true, label, option.Trim('*', '`', ' '), reasoning, "", 0, 0);
    }

    // the option's text as written on the screen for this label ("C." / "(c)" / "3)" at the start of a line)
    static string OptionText(string screen, string label)
    {
        if (label.Length == 0 || label.Contains(',')) return "";
        var m = Regex.Match(screen, @"(?m)^[ \t]*[\(\[]?" + Regex.Escape(label) + @"[\)\]\.:][ \t]+(?<o>\S.*?)\s*$", RegexOptions.IgnoreCase);
        return m.Success ? Regex.Replace(m.Groups["o"].Value, @"\s{3,}.*$", "").Trim() : "";
    }

    static string Clip(string s)
    {
        s = Regex.Replace(s.Trim(), @"[ \t]+", " ");
        return s.Length > 600 ? s[..600] + "..." : s;
    }
}

// The answer in a small window at the top right that never takes the keyboard focus (so the quiz page keeps it). Click it to close.
sealed class AnswerOverlay : Form
{
    static AnswerOverlay? current;

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x08000000 /* NOACTIVATE */ | 0x80 /* TOOLWINDOW */ | 0x8 /* TOPMOST */; return cp; }
    }

    // big: a one-line headline in large type (an answer); otherwise a smaller title with the text below it (a clipboard result)
    // seconds: how long it stays before closing by itself (0 = until you click it)
    AnswerOverlay(string head, string body, bool good, bool big, int seconds = 25)
    {
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; TopMost = true; ShowInTaskbar = false;
        BackColor = Color.FromArgb(28, 32, 40); Padding = new Padding(18, 14, 18, 14); Width = 520; Opacity = 0.97;
        var title = new Label { Text = head, ForeColor = good ? Color.FromArgb(120, 230, 150) : Color.FromArgb(255, 190, 120), Font = new Font("Segoe UI", big ? 20f : 13f, FontStyle.Bold), Dock = DockStyle.Top, AutoSize = false, Height = big ? 72 : 36 };
        var why = new Label { Text = body, ForeColor = Color.FromArgb(big ? 190 : 225, big ? 196 : 228, big ? 208 : 236), Font = new Font("Segoe UI", big ? 10f : 11f), Dock = DockStyle.Fill, AutoSize = false };
        var foot = new Label { Text = "Roman  -  click to close", ForeColor = Color.FromArgb(120, 128, 142), Font = new Font("Segoe UI", 8f), Dock = DockStyle.Bottom, Height = 18 };
        Controls.Add(why); Controls.Add(foot); Controls.Add(title);
        int lines = body.Split('\n').Sum(l => l.Length / (big ? 52 : 48) + 1);
        Height = body.Length == 0 ? 120 : Math.Min(560, (big ? 120 : 90) + lines * (big ? 18 : 21));
        foreach (Control c in new Control[] { this, title, why, foot }) c.Click += (_, _) => Close();
        var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(wa.Right - Width - 16, wa.Top + 16);
        var timer = new System.Windows.Forms.Timer { Interval = Math.Max(1, seconds) * 1000 };
        timer.Tick += (_, _) => { timer.Stop(); Close(); };
        if (seconds > 0) timer.Start();
        FormClosed += (_, _) => { timer.Dispose(); if (current == this) current = null; };
    }

    public static void Present(McqAnswer a) =>
        Show(new AnswerOverlay(a.Found ? "Answer: " + a.Label + (a.OptionText.Length > 0 ? "  -  " + a.OptionText : "") : a.Message, a.Reasoning, a.Found, true));

    // a result with a title and text under it (clipboard tools)
    public static void PresentText(string title, string body, bool good, int seconds = 25) => Show(new AnswerOverlay(title, body, good, false, seconds));

    // a short answer in large type with a line of explanation under it (quick answers)
    public static void PresentBig(string head, string body, bool good, int seconds = 25) => Show(new AnswerOverlay(head, body, good, true, seconds));

    // close the window that is showing now (so that it isn't part of a picture of the screen)
    public static void Dismiss() { current?.Close(); current = null; }

    static void Show(AnswerOverlay overlay)
    {
        current?.Close();
        current = overlay;
        current.Show();
    }
}
