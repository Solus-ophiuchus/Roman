using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

// "Hey Roman, voice typing": everything you say is typed into the window that has the keyboard focus, until you say "Roman stop".
// Windows' dictation grammar cuts your speech into phrases, Whisper writes each phrase down, and this file turns that text into
// keystrokes. The typed words are never written to Roman's log (you may be dictating something private).

// What came out of one phrase: the text to type, whether it ended with the stop phrase, whether it was "delete that"
// (take back what the last phrase typed), and, for "reply to this", what the reply should say ("" = just reply).
readonly record struct TypedPiece(string Text, bool Stop, bool Delete = false, string? Reply = null);

static class VoiceText
{
    // "x x", "xx", "ex ex", "hey", "okay": the sounds in front of "Roman stop" that are part of the stop phrase, not of the text
    static readonly Regex PrefixSound = new(@"^(?:x+|(?:ex)+|exes|hey|ok|okay|and|uh|um)$", RegexOptions.Compiled);
    static readonly HashSet<string> NotRoman = new() { "norman", "german", "woman", "human", "roma", "romano", "ramona", "roman's" };
    // what may follow "Roman stop" without being text: "Roman stop typing", "Roman stop. Thank you."
    static readonly HashSet<string> After = new()
        { "typing", "type", "dictation", "dictating", "listening", "voice", "now", "please", "it", "this", "the", "mode", "that",
          "thanks", "thank", "you", "bye", "goodbye", "ok", "okay", "and", "x", "xx" };

    static string Core(string token) => Regex.Replace(token.ToLowerInvariant(), @"[^a-z]", "");

    // Whisper's spellings of "Roman": "Roman", "Romain", "Ramon", "XXRoman" ...
    static bool IsRoman(string core) =>
        core.Length >= 4 && !NotRoman.Contains(core) &&
        (Regex.IsMatch(core, @"^[a-z]{0,4}r[oa]m[aeoi]?n$") || CommandMatcher.Similarity(core, "roman") >= 0.8);   // up to 4 letters glued on in front: "XXRoman", "Thromon"

    static bool IsStop(string core) => core.Length >= 3 && CommandMatcher.Similarity(core, "stop") >= 0.75;

    // "stop typing" / "end voice typing" on their own (a whole phrase), without the name
    static readonly Regex WholePhrase = new(
        @"^(?:please\s+)?(?:stop|end|finish|exit|quit)\s+(?:the\s+)?(?:voice\s+typing|voice\s+type|typing|dictation|dictating)(?:\s+(?:now|please))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Whisper's text for one phrase -> what to type. Annotations like "(keyboard clicking)" are dropped; "Roman stop" at any
    // place ends the typing, and whatever came before it in the same phrase is still typed.
    public static TypedPiece Process(string heard)
    {
        string s = Regex.Replace(heard ?? "", @"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        if (!s.Any(char.IsLetterOrDigit)) return new("", false);

        string plain = Regex.Replace(s, @"[^\w\s']", "").Trim();
        if (WholePhrase.IsMatch(plain)) return new("", true);
        if (DeleteThat.IsMatch(plain)) return new("", false, Delete: true);
        var reply = ReplyTo.Match(s);
        if (reply.Success) return new("", false, Reply: Regex.Replace(reply.Groups["rest"].Value, @"(?:^|\s+)(?:and|then)\s+(?:type|paste|write|put)\s+(?:it|that|this)(?:\s+(?:in|here|out))?$", "", RegexOptions.IgnoreCase).Trim(' ', ',', '.'));

        var toks = Regex.Matches(s, @"\S+").Cast<Match>().ToList();
        for (int i = 0; i < toks.Count - 1; i++)
        {
            if (!IsRoman(Core(toks[i].Value))) continue;
            if (!IsStop(Core(toks[i + 1].Value))) continue;
            // "Roman stop sign ..." is text; the stop phrase has nothing but filler after it
            if (toks.Skip(i + 2).Any(t => { var c = Core(t.Value); return c.Length > 0 && !After.Contains(c) && !IsRoman(c) && !IsStop(c); })) continue;

            // the stop phrase starts at the sounds just before "Roman" ("x x Roman stop", "hey Roman stop")
            int start = i;
            for (int back = 0; back < 3 && start > 0 && PrefixSound.IsMatch(Core(toks[start - 1].Value)); back++) start--;
            // ... but the words before it that were really part of the text stay ("... and Roman stop" keeps nothing extra)
            string before = start == 0 ? "" : s[..toks[start].Index].Trim();
            return new(Tidy(Commands(before)), true);
        }
        return new(Commands(s), false);
    }

    // ---------- spoken punctuation and "delete that" ----------

    // "delete that", "scratch that", "undo that": take back what the last phrase typed (a whole phrase, nothing else in it)
    static readonly Regex DeleteThat = new(
        @"^(?:please\s+)?(?:(?:delete|scratch|strike|erase|undo|remove)\s+(?:that|it|this|the last (?:phrase|sentence|thing|one|bit|part)))$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "reply to this" / "write a reply to this saying I'll be late": a reply to the message on the clipboard, typed here
    static readonly Regex ReplyTo = new(
        @"^(?:please\s+)?(?:(?:write|draft|compose|type|make|give me)\s+)?(?:a\s+|me\s+a\s+)?(?:reply|response)(?:\s+back)?\s+(?:to|for)\s+(?:(?:the|this|that)\s+(?:message|email|mail|text|comment|post|question)|this|that|it|what i copied|the clipboard)\b[\s,.]*(?<rest>.*?)[.!?\s]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // a spoken mark replaces the punctuation Whisper wrote around the word; a line break keeps the full stop that ended the sentence before it
    static readonly Regex SpokenSymbol = new(
        @"(?:[\s,;:.!?\-]*\b(?<c>full\s?stop|period|comma|question\s?mark|exclamation\s?(?:mark|point)|semi-?\s?colon|colon)|[\s,;\-]*\b(?<c>new\s?-?paragraph|new\s?-?line))\b[,;:.!?\-]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // a word in front that makes "period" / "comma" / "new line" an ordinary word ("a period of time", "a new line of products")
    static readonly HashSet<string> Ordinary = new()
        { "a", "an", "the", "this", "that", "one", "same", "last", "first", "second", "grace", "trial", "probation", "whole", "entire", "any", "every", "each",
          "some", "their", "his", "her", "our", "your", "my", "its", "no", "cooling", "that's", "whose", "which", "new", "of" };

    static string Word(string s, bool last)
    {
        var ws = Regex.Matches(s, @"[A-Za-z']+");
        return ws.Count == 0 ? "" : (last ? ws[^1] : ws[0]).Value.ToLowerInvariant();
    }

    // Whisper writes "Hello there, comma, how are you? Question mark." for "hello there comma how are you question mark":
    // the spoken names of punctuation become the marks themselves ("Hello there, how are you?"), "new line" a line break.
    public static string Commands(string s)
    {
        if (s.Length < 3) return s;
        bool applied = false;
        string r = SpokenSymbol.Replace(s, m =>
        {
            string c = Regex.Replace(m.Groups["c"].Value.ToLowerInvariant(), @"[\s\-]+", " ");
            string prev = Word(s[..m.Index], true), next = Word(s[(m.Index + m.Length)..], false);
            bool line = c.StartsWith("new");
            if (Ordinary.Contains(prev) || next == "of" || (line && next is "line" or "lines")) return m.Value;   // an ordinary word, not a command
            applied = true;
            return c switch
            {
                "new paragraph" => "\n\n",
                "new line" => "\n",
                "period" or "full stop" => ".",
                "comma" => ",",
                "question mark" => "?",
                "colon" => ":",
                "semi colon" or "semicolon" => ";",
                _ => "!",   // exclamation mark / point
            };
        });
        if (!applied) return s;
        r = Regex.Replace(r, @"[ \t]+([.,;:!?])", "$1");
        r = Regex.Replace(r, @"[ \t]*\n[ \t]*", "\n");
        r = Regex.Replace(r, @"([.!?])(\s+)([a-z])", m => m.Groups[1].Value + m.Groups[2].Value + char.ToUpperInvariant(m.Groups[3].Value[0]));
        r = Regex.Replace(r, @"(\n)([a-z])", m => m.Groups[1].Value + char.ToUpperInvariant(m.Groups[2].Value[0]));
        return r.Trim(' ', '\t');
    }

    // "that's all for today, " + stop phrase -> "that's all for today."
    static string Tidy(string t)
    {
        t = t.TrimEnd();
        while (t.Length > 0 && (t[^1] is ',' or ';' or ':' or '-' or '–' or '—')) t = t[..^1].TrimEnd();
        if (t.Length > 0 && !(t[^1] is '.' or '?' or '!' or '"' or '\'' or ')' or '”' or '’')) t += ".";
        return t;
    }

    // Longer than Whisper's 30 second window: split into pieces of at most 25 s, each cut at the quietest moment near its end
    public static List<float[]> Chunks(float[] samples)
    {
        const int Max = 16000 * 28, Piece = 16000 * 25, Look = 16000 * 3, Win = 1600;
        var list = new List<float[]>();
        int pos = 0;
        while (samples.Length - pos > Max)
        {
            int from = pos + Piece - Look, best = pos + Piece; double bestE = double.MaxValue;
            for (int w = from; w + Win <= pos + Piece; w += Win)
            {
                double e = 0; for (int k = w; k < w + Win; k++) e += samples[k] * samples[k];
                if (e < bestE) { bestE = e; best = w + Win / 2; }
            }
            list.Add(samples[pos..best]); pos = best;
        }
        list.Add(samples[pos..]);
        return list;
    }
}

// Typing into whichever window has the focus, one Unicode character at a time (works in almost every program, leaves the
// clipboard alone). Windows does not let a normal program type into one that runs as administrator: that is detected, not guessed.
static class TextInput
{
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public UIntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public UIntPtr extra; }
    [StructLayout(LayoutKind.Explicit)] struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public InputUnion u; }

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr token, int cls, out int value, int len, out int returned);

    const uint KEYEVENTF_KEYUP = 0x2, KEYEVENTF_UNICODE = 0x4, VK_RETURN = 0x0D;

    // Is the window with the focus running as administrator while Roman is not? (then Windows silently drops our keystrokes)
    public static bool ForegroundIsElevated()
    {
        try
        {
            if (IsElevated(System.Diagnostics.Process.GetCurrentProcess().Id)) return false;   // Roman itself is elevated: it can type anywhere
            GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
            return pid != 0 && IsElevated((int)pid);
        }
        catch { return false; }
    }

    static bool IsElevated(int pid)
    {
        IntPtr proc = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, (uint)pid);
        if (proc == IntPtr.Zero) return Marshal.GetLastWin32Error() == 5;   // access denied: a higher-privileged process
        try
        {
            if (!OpenProcessToken(proc, 0x8 /* TOKEN_QUERY */, out IntPtr token)) return Marshal.GetLastWin32Error() == 5;
            try { return GetTokenInformation(token, 20 /* TokenElevation */, out int elevated, 4, out _) && elevated != 0; }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(proc); }
    }

    public static int LastError { get; private set; }

    // Holds a modifier key while pressing another: Chord(0x11, 0x43) is Ctrl+C. True when Windows accepted all four key events.
    public static bool Chord(ushort modifier, ushort key)
    {
        INPUT K(ushort vk, uint flags) => new() { type = 1, u = new InputUnion { ki = new KEYBDINPUT { vk = vk, scan = (ushort)MapVirtualKey(vk, 0), flags = flags } } };
        // one key event at a time with a short pause between them: many programs read the modifier key's state when they get to the
        // key press, and a chord sent in one gulp can arrive with the modifier already released
        var keys = new[] { K(modifier, 0), K(key, 0), K(key, KEYEVENTF_KEYUP), K(modifier, KEYEVENTF_KEYUP) };
        bool all = true;
        foreach (var k in keys)
        {
            if (SendInput(1, new[] { k }, Marshal.SizeOf<INPUT>()) != 1) { all = false; LastError = Marshal.GetLastWin32Error(); }
            Thread.Sleep(15);
        }
        return all;
    }

    // Presses Backspace n times ("delete that"). Returns how many presses Windows accepted.
    public static int Backspace(int n)
    {
        int done = 0;
        while (n > 0)
        {
            int batch = Math.Min(n, 40);
            var keys = new INPUT[batch * 2];
            for (int i = 0; i < batch; i++)
            {
                keys[2 * i] = new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { vk = 0x08 } } };
                keys[2 * i + 1] = new INPUT { type = 1, u = new InputUnion { ki = new KEYBDINPUT { vk = 0x08, flags = KEYEVENTF_KEYUP } } };
            }
            uint accepted = SendInput((uint)keys.Length, keys, Marshal.SizeOf<INPUT>());
            if (accepted != keys.Length) LastError = Marshal.GetLastWin32Error();
            done += (int)accepted / 2; n -= batch;
            Thread.Sleep(10);
        }
        return done;
    }

    // Types the text. A line break in the text presses Enter. Returns how many characters Windows accepted (0 = it refused them all;
    // LastError says why).
    public static int Type(string text)
    {
        int sent = 0, refused = 0;
        var batch = new List<INPUT>();
        void Flush()
        {
            if (batch.Count == 0) return;
            uint accepted = SendInput((uint)batch.Count, batch.ToArray(), Marshal.SizeOf<INPUT>());
            if (accepted != batch.Count) { refused += (int)(batch.Count - accepted) / 2; LastError = Marshal.GetLastWin32Error(); }
            batch.Clear();
            Thread.Sleep(8);   // some programs lose characters that arrive in one gulp
        }
        INPUT Key(ushort vk, ushort scan, uint flags) => new() { type = 1, u = new InputUnion { ki = new KEYBDINPUT { vk = vk, scan = scan, flags = flags } } };

        foreach (char c in text)
        {
            if (c == '\r') continue;
            if (c == '\n') { batch.Add(Key((ushort)VK_RETURN, 0, 0)); batch.Add(Key((ushort)VK_RETURN, 0, KEYEVENTF_KEYUP)); }
            else { batch.Add(Key(0, c, KEYEVENTF_UNICODE)); batch.Add(Key(0, c, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP)); }
            sent++;
            if (batch.Count >= 60) Flush();
        }
        Flush();
        return Math.Max(0, sent - refused);
    }
}

// The typing session: phrases go in (as audio), text comes out of the keyboard, in the order they were spoken.
// Besides plain text a phrase can be "delete that" (takes back what the last phrase typed, up to 20 phrases back), spoken punctuation
// ("period", "new line"...: see VoiceText.Commands) or "reply to this" (a reply to the message on the clipboard, typed here).
sealed class VoiceTyper
{
    readonly Func<float[], Task<string>> transcribe;
    readonly Func<string, int> type;
    readonly Func<int, int>? erase;
    readonly Func<string, Task<string?>>? reply;   // the text of a reply to the clipboard message, or null (the caller already told the user why)
    readonly Func<bool> windowRefuses;    // true when the window with the focus can't be typed into
    readonly Action<string> stopped;      // called once, with why ("you said stop", ...)
    readonly Action<string> problem;      // something the user should hear about (once)
    readonly Channel<float[]> queue = Channel.CreateUnbounded<float[]>();
    readonly Task loop;
    volatile bool cancelled;
    char lastChar = ' ';
    bool capNext;                          // the next word starts a sentence
    readonly List<string> typedHistory = new();   // what each phrase typed, newest last (for "delete that"); text stays in memory only
    bool warnedElevated, warnedRefused, warnedNothingToDelete;

    public int Characters { get; private set; }
    public int Phrases { get; private set; }
    public event Action? Activity;        // a phrase was handled (the idle timer restarts)

    public VoiceTyper(Func<float[], Task<string>> transcribe, Func<string, int> type, Func<bool> windowRefuses, Action<string> stopped, Action<string> problem,
                      Func<int, int>? erase = null, Func<string, Task<string?>>? reply = null)
    {
        this.transcribe = transcribe; this.type = type; this.windowRefuses = windowRefuses; this.stopped = stopped; this.problem = problem;
        this.erase = erase; this.reply = reply;
        loop = Task.Run(Loop);
    }

    public void Add(float[] samples) => queue.Writer.TryWrite(samples);

    public void Cancel() { cancelled = true; queue.Writer.TryComplete(); }

    async Task Loop()
    {
        try
        {
            await foreach (var samples in queue.Reader.ReadAllAsync())
            {
                if (cancelled) return;
                var sb = new StringBuilder(); bool stop = false, delete = false; string? replyTo = null;
                foreach (var chunk in VoiceText.Chunks(samples))
                {
                    string heard = await transcribe(chunk);
                    var piece = VoiceText.Process(heard);
                    if (piece.Delete) { delete = true; break; }
                    if (piece.Reply != null) { replyTo = piece.Reply; break; }
                    if (piece.Text.Length > 0) sb.Append(sb.Length > 0 && !piece.Text.StartsWith('\n') ? " " : "").Append(piece.Text);
                    if (piece.Stop) { stop = true; break; }
                }
                if (cancelled) return;
                Phrases++;
                if (sb.Length > 0) Emit(sb.ToString());
                if (delete) Delete();
                if (replyTo != null) await Reply(replyTo);
                if (cancelled) return;
                Log.Write($"        voice typing: phrase {Phrases} ({samples.Length / 16000.0:0.0} s of speech, {sb.Length} characters{(stop ? ", then the stop phrase" : delete ? ", delete that" : replyTo != null ? ", a reply to the clipboard" : "")})");   // never the words themselves
                Activity?.Invoke();
                if (stop) { cancelled = true; queue.Writer.TryComplete(); stopped("you said stop"); return; }
            }
        }
        catch (Exception ex)
        {
            Log.Write("        voice typing failed: " + ex.Message);
            if (!cancelled) { cancelled = true; stopped("voice typing stopped: " + ex.Message); }
        }
    }

    void Emit(string text)
    {
        if (windowRefuses())
        {
            if (!warnedElevated) { warnedElevated = true; problem("This window runs as administrator, so Windows won't let Roman type into it. Click another window and keep talking."); }
            return;
        }
        if (capNext) { int k = text.TakeWhile(c => !char.IsLetter(c) && !char.IsWhiteSpace(c) && c != '.').Count(); if (k < text.Length && char.IsLower(text[k])) text = text[..k] + char.ToUpperInvariant(text[k]) + text[(k + 1)..]; }
        bool glue = text.Length > 0 && (char.IsWhiteSpace(text[0]) || text[0] is '.' or ',' or ';' or ':' or '!' or '?' or ')');   // punctuation and line breaks attach to what is there
        string toType = (typedHistory.Count > 0 && !char.IsWhiteSpace(lastChar) && lastChar != '(' && !glue ? " " : "") + text;
        int n = type(toType);
        if (n > 0)
        {
            lastChar = toType[^1]; Characters += n; capNext = EndsSentence(toType);
            typedHistory.Add(toType); if (typedHistory.Count > 20) typedHistory.RemoveAt(0);
        }
        else
        {
            Log.Write($"        voice typing: Windows refused the keystrokes (error {TextInput.LastError})");
            if (!warnedRefused) { warnedRefused = true; problem("Windows wouldn't let Roman type into this window. Click into a text box in a normal program and keep talking."); }
        }
    }

    static bool EndsSentence(string t)
    {
        t = t.TrimEnd(' ', '"', '\'', ')', '”', '’');
        return t.Length > 0 && (t[^1] is '.' or '?' or '!' or '\n');
    }

    // "delete that": press Backspace once for every character the last phrase typed
    void Delete()
    {
        if (typedHistory.Count == 0 || erase == null)
        {
            if (!warnedNothingToDelete) { warnedNothingToDelete = true; problem("There is nothing left that Roman typed in this session to delete."); }
            return;
        }
        if (windowRefuses()) return;
        string last = typedHistory[^1];
        int n = last.EnumerateRunes().Count();
        int done = erase(n);
        if (done <= 0) return;
        typedHistory.RemoveAt(typedHistory.Count - 1);
        Characters = Math.Max(0, Characters - n);
        string prev = typedHistory.Count > 0 ? typedHistory[^1] : "";
        lastChar = prev.Length > 0 ? prev[^1] : ' ';
        capNext = prev.Length > 0 && EndsSentence(prev);
    }

    // "reply to this": the model writes a reply to what is on the clipboard, and it is typed like everything else
    async Task Reply(string instruction)
    {
        if (reply == null) { problem("Replies need Roman Brain (the language model)."); return; }
        string? text = await reply(instruction);
        if (cancelled || string.IsNullOrWhiteSpace(text)) return;
        Emit(text.Trim());
    }
}
