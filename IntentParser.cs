using System.Text.RegularExpressions;

enum IntentKind { None, Cancel, Search, System, Table, App, Forget, Dictate, Folder, Screen, Clipboard, Quick, Selection, Window, ScreenText, Memo, Routine, Chain, Install, Ask }

readonly record struct Intent(IntentKind Kind, string Arg = "", string Why = "");

// Turns what Whisper heard ("Volume 50", "turn the wifi off", "open Valorant") into an action.
// Built-in controls are understood in natural wording; everything else is matched against the user's own phrase table.
static class IntentParser
{
    static readonly HashSet<string> Fillers = new(StringComparer.OrdinalIgnoreCase)
        { "please", "the", "a", "an", "my", "hey", "roman", "can", "you", "could", "would", "kindly", "now", "just",
          "ok", "okay", "um", "uh", "me", "i", "want", "need", "wanna", "lets", "let's", "thanks", "thank" };

    static readonly Dictionary<string, int> Words = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7,
        ["eight"] = 8, ["nine"] = 9, ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14,
        ["fifteen"] = 15, ["sixteen"] = 16, ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19,
        ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50, ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90,
    };

    // lowercase, punctuation/fillers removed, number words -> digits ("twenty five" -> "25"), "Wi-Fi" -> "wifi"
    public static string Prep(string raw)
    {
        string s = raw.ToLowerInvariant();
        s = Regex.Replace(s, @"wi\s*-?\s*fi", "wifi");
        s = Regex.Replace(s, @"blue\s*-?\s*tooth", "bluetooth");
        s = Regex.Replace(s, @"\bun\s*-?\s*mute", "unmute");
        s = Regex.Replace(s, @"\bvol\b", "volume");   // Whisper often writes "Vol. 50"
        s = Regex.Replace(s, @"%", " percent ");
        s = Regex.Replace(s, @"[^a-z0-9 ]+", " ");
        var toks = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var outp = new List<string>();
        for (int i = 0; i < toks.Length; i++)
        {
            string t = toks[i];
            if (t == "percent" || Fillers.Contains(t)) continue;
            if (Words.TryGetValue(t, out int n))
            {
                if (n >= 20 && n % 10 == 0 && i + 1 < toks.Length && Words.TryGetValue(toks[i + 1], out int u) && u is >= 1 and <= 9) { n += u; i++; }
                else if (n is >= 1 and <= 9 && i + 1 < toks.Length && toks[i + 1] == "hundred") { n *= 100; i++; }
                outp.Add(n.ToString());
            }
            else if (t == "hundred") outp.Add("100");
            else outp.Add(t);
        }
        return string.Join(' ', outp);
    }

    static bool Has(string t, string pattern) => Regex.IsMatch(t, pattern);

    // rows that lock, sleep, kill, shut down or run scripts: only ever run on a (near) exact hearing of their own phrase
    public static bool IsDangerous(Cmd c)
    {
        string t = (c.Target ?? "").ToLowerInvariant();
        return t.Contains("rundll32") || t.Contains("taskkill") || t.Contains("shutdown") || t.Contains("powershell") || t.StartsWith("cmd");
    }

    // Keyword rules are reliable for short commands ("volume 50", "turn it down") but misfire inside long sentences
    // ("what's next on my calendar" is not "next track"). When a language model is ready, long sentences are left to it.
    const int KeywordRuleMaxWords = 4;

    public static Intent Parse(string heard, IReadOnlyList<Cmd> table, bool searchEnabled, double minScore, bool llmReady = false)
    {
        var intent = ParseRules(heard, table, searchEnabled, minScore);
        if (llmReady && intent.Kind == IntentKind.System && !intent.Arg.StartsWith("bt-", StringComparison.Ordinal) && !intent.Arg.StartsWith("music-play ", StringComparison.Ordinal) &&
            heard.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length > KeywordRuleMaxWords)
            return new(IntentKind.None, "", $"long sentence ({intent.Why}), left to the language model");
        return intent;
    }

    public static Intent ParseRules(string heard, IReadOnlyList<Cmd> table, bool searchEnabled, double minScore)
    {
        string raw = heard.Trim();
        string t = Prep(raw);
        if (t.Length == 0) return default;

        // cancel
        if (Has(t, @"^(never ?mind|cancel|forget it|stop listening)$")) return new(IntentKind.Cancel, "", "cancel");

        // "forget that": un-learn the last thing Roman worked out by itself
        if (Has(t, @"^(forget|unlearn) (that|this)$|^that (was|is) wrong$|^wrong one$")) return new(IntentKind.Forget, "", "forget that");

        // voice typing: "voice typing", "start dictation", "type what I say" (a whole short request, so a sentence that merely
        // mentions typing never switches it on - it would type whatever is said next into the focused window)
        if (DictationStart.IsMatch(t)) return new(IntentKind.Dictate, "", "voice typing");

        // "answer this question": the multiple-choice question on the screen (a whole short request that points at the screen or "this")
        if (ScreenQuestionRule.IsMatch(t)) return new(IntentKind.Screen, "mcq", "answer the question on the screen");

        // the clipboard: "summarize the clipboard", "translate what I copied to Hindi", "make the clipboard plain text"
        var clip = ClipboardOp(t);
        if (clip != null) return new(IntentKind.Clipboard, clip, "clipboard: " + clip);

        // "reply to this (saying ...)": a reply to the message on the clipboard
        var reply = ReplyRx.Match(raw);
        if (reply.Success)
        {
            string instr = reply.Groups["rest"].Value.Trim(' ', ',', '.');
            var paste = Regex.Match(instr, @"(?:^|\s+)(?:and|then)\s+(?:type|paste|put|write)\s+(?:it|that|this)(?:\s+(?:in|here|out|for me))?$", RegexOptions.IgnoreCase);
            if (paste.Success) instr = instr[..paste.Index].Trim(' ', ',');
            return new(IntentKind.Clipboard, (paste.Success ? "reply+paste:" : "reply:") + instr, "reply to the message on the clipboard");
        }

        // "copy the text from my screen"
        var shot = ScreenCopyOp(raw);
        if (shot != null) return new(IntentKind.ScreenText, shot, "copy the text on the screen: " + shot);

        // "fix this", "translate this to Hindi", "make this formal": the text you have selected
        var sel = SelectionOp(t);
        if (sel != null) return new(IntentKind.Selection, sel, "selected text: " + sel);

        // routines you taught ("remember this as study mode: ...", "study mode", "I'm done")
        var routine = Routines.Parse(raw);
        if (routine != null) return new(IntentKind.Routine, routine, "routine: " + routine.Split('|')[0]);

        // what's 15% of 240, convert 5 miles to km, what time is it, battery, disk space
        var quick = QuickAnswers.Try(raw);
        if (quick != null) return new(IntentKind.Quick, quick.Title + "\u001f" + quick.Body + "\u001f" + (quick.Ok ? "1" : "0"), "quick answer");

        // timers, reminders, notes, the to-do list
        var memo = Personal.Parse(raw, DateTime.Now);
        if (memo != null) return new(IntentKind.Memo, memo, "timers, reminders, notes and the list: " + memo.Split('|')[0]);

        // "install Discord": find it in the Microsoft Store or the Windows package catalog and install it (after you say yes)
        var install = InstallName(raw);
        if (install != null) return new(IntentKind.Install, install, "install " + install);

        // "switch to Discord", "minimize everything", "snap Chrome to the left", "move this to the other monitor"
        var window = WindowControl.Parse(raw);
        if (window != null) return new(IntentKind.Window, window, "window: " + window.Split('|')[0]);

        // search ("search X", "search for X", "look up X"); keep the original spelling/punctuation of the query
        if (searchEnabled)
        {
            var m = Regex.Match(raw, @"^\W*(?:search(?:\s+for)?|look\s+up|google)\b[\s,:]*(.+?)[\s.,?!]*$", RegexOptions.IgnoreCase);
            if (m.Success && m.Groups[1].Value.Trim().Length > 0) return new(IntentKind.Search, m.Groups[1].Value.Trim(), "search");
        }

        // "connect to HK Onyx Studio 5" / "disconnect my speaker": a verb plus the name of a device paired with this PC.
        // This comes before the Bluetooth on/off rule below, which would otherwise take "connect bluetooth to ..." for "turn on".
        var device = BluetoothDevices.Interpret(raw);
        if (device != null)
            return new(IntentKind.System, $"bt-{(device.Value.Connect ? "connect" : "disconnect")} {device.Value.Device.Name}",
                       $"{(device.Value.Connect ? "connect" : "disconnect")} Bluetooth device '{device.Value.Device.Name}'");

        // "open Apple Music and play Michael Jackson" / "play Billie Jean on Apple Music". Before the media-key rules below,
        // which would take a title such as "Next Level" for "next track".
        string? tune = MusicRequest(raw);
        if (tune != null) return new(IntentKind.System, "music-play " + tune, $"play '{tune}' in Apple Music");

        // mute / unmute
        if (Has(t, @"\bunmute\b")) return new(IntentKind.System, "unmute", "unmute");
        if (Has(t, @"\bmute\b")) return new(IntentKind.System, "mute", "mute");

        // Wi-Fi / Bluetooth
        foreach (var radio in new[] { "wifi", "bluetooth" })
        {
            if (!Has(t, $@"\b{radio}\b")) continue;
            bool on = Has(t, @"\b(on|enable|enabled|connect|start|activate)\b");
            bool off = Has(t, @"\b(off|disable|disabled|disconnect|stop|deactivate)\b");
            if (on ^ off) return new(IntentKind.System, $"{radio}-{(on ? "on" : "off")}", $"{radio} {(on ? "on" : "off")}");
            return default;   // "wifi" on its own: don't guess
        }

        // volume
        bool volumeWord = Has(t, @"\b(volume|sound|audio|louder|quieter|softer)\b") || Has(t, @"\bturn it (up|down)\b");
        if (volumeWord)
        {
            if (Has(t, @"\b(max|maximum|full)\b")) return new(IntentKind.System, "volume-set 100", "volume max");
            bool up = Has(t, @"\b(up|increase|raise|higher|louder|more)\b");
            bool down = Has(t, @"\b(down|decrease|lower|reduce|quieter|softer|less)\b");
            var num = Regex.Match(t, @"\b(\d{1,3})\b");
            if (num.Success)
            {
                int n = Math.Clamp(int.Parse(num.Value), 0, 100);
                bool relative = !Has(t, @"\bto\b") && (up ^ down);
                if (relative) return new(IntentKind.System, $"volume-by {(up ? n : -n)}", $"volume {(up ? "+" : "-")}{n}");
                return new(IntentKind.System, $"volume-set {n}", $"volume to {n}");
            }
            if (up ^ down) return new(IntentKind.System, up ? "volume-up" : "volume-down", up ? "volume up" : "volume down");
        }

        // music
        if (Has(t, @"\bnext\b|\bskip\b")) return new(IntentKind.System, "media-next", "next track");
        if (Has(t, @"\bprevious\b|\bprev\b|\brewind\b|\blast (song|track)\b|^(go )?back( a)?( (song|track))?$"))
            return new(IntentKind.System, "media-previous", "previous track");
        if (Has(t, @"^(pause|stop|hold)( (music|song|media|playback|video|it|playing))?$|\bmusic off\b|\b(pause|stop) (the )?(music|song|video|playback)\b"))
            return new(IntentKind.System, "media-pause", "pause");
        if (Has(t, @"^(play|resume|continue|unpause|start)( (music|song|media|playback|video|it|again|playing))?$|\bmusic on\b"))
            return new(IntentKind.System, "media-play", "play");

        // the user's own phrase table: "open <app>", lock, sleep, custom commands...
        string forMatch = Regex.Replace(raw, @"^\W*(launch|start|run|load)\b", "open", RegexOptions.IgnoreCase);
        var phrases = table.Select(c => c.Phrase.Trim()).Where(p => p.Length > 0).ToList();
        var (best, score, margin) = CommandMatcher.Best(forMatch, phrases);

        // "open <anything>": the request may be worded loosely ("I want to play valorant", "take me to youtube", "can you pull up
        // the calculator for me"). Your own rows win when they match closely, then any app in the Start menu,
        // then your rows again with the looser spelling tolerance below. None of this needs the language model.
        var openApp = Regex.Match(forMatch, @"^\W*open\s*(.+?)\W*$", RegexOptions.IgnoreCase);   // \s*: Whisper sometimes glues "OpenSpotify"
        var (launchSubject, launchVerb) = LaunchSubjectAndVerb(raw);
        string? subject = launchSubject ?? (openApp.Success ? openApp.Groups[1].Value : null);
        if (launchSubject == null && openApp.Success) launchVerb = "open";
        if (subject != null && (best == null || score < 0.9))
        {
            // "open the Documents folder" says folder; "open the Claude app" says app; otherwise whichever exists (apps first)
            bool saidFolder = Regex.IsMatch(raw, @"\b(folder|directory)\b", RegexOptions.IgnoreCase);
            bool saidApp = Regex.IsMatch(raw, @"\b(app|application)\b|\bprogram\s*\W*$", RegexOptions.IgnoreCase);   // ("program files" is a folder)
            bool folderVerb = FolderVerbs.IsMatch(launchVerb);   // "play X" and "use X" never mean a folder

            var (row, rowScore, rowMargin) = RowBySubject(subject, table);
            if (row != null && rowScore >= 0.8 && rowMargin >= 0.1)
                return new(IntentKind.Table, row.Phrase.Trim(), $"'{subject}' is your row '{row.Phrase.Trim()}' {rowScore:0.00}/{rowMargin:0.00}");
            var hit = folderVerb && !saidApp ? FolderIndex.Resolve(subject) : null;
            if (hit != null && saidFolder) return FolderIntent(hit, subject);
            var (app, appScore, appMargin) = AppIndex.Best(subject);
            if (app != null && appScore >= 0.85 && (appScore >= 0.999 || appMargin >= 0.02))
            {
                // an app that only partly matches ("Telegram Desktop" for "desktop") loses to a folder that is clearly the one:
                // Windows' own Desktop/Documents/Downloads, or one you use
                if (hit != null && appScore < 0.95 && hit.Score >= StrongFolder) return FolderIntent(hit, subject);
                return new(IntentKind.App, app.Value.Launch, $"app '{subject}' -> {app.Value.Name} {appScore:0.00}/{appMargin:0.00}");
            }
            if (hit != null) return FolderIntent(hit, subject);
        }

        if (best == null) return default;
        var cmd = table.First(c => c.Phrase.Trim().Equals(best, StringComparison.OrdinalIgnoreCase));
        bool dangerous = IsDangerous(cmd);
        bool opening = Regex.IsMatch(best, @"^open\b", RegexOptions.IgnoreCase) && Regex.IsMatch(forMatch, @"^\W*open", RegexOptions.IgnoreCase);   // no \b: Whisper sometimes glues "OpenSpotify"
        double need = dangerous ? Math.Max(minScore, 0.9) : opening ? 0.6 : minScore;      // opening an app is low-stakes; sleeping/killing is not
        double needMargin = dangerous ? 0.1 : opening ? 0.15 : 0.08;
        bool ok = score >= need && (score >= 0.999 || margin >= needMargin);
        return ok ? new(IntentKind.Table, best, $"matched '{best}' {score:0.00}/{margin:0.00}")
                  : new(IntentKind.None, "", $"closest '{best}' {score:0.00}/{margin:0.00} not close enough");
    }

    // ---------- the clipboard ----------

    // What the clipboard is called ("what I copied": Prep() drops the "I"). A request has to name it, so ordinary sentences never match.
    const string Clip = @"(?:clipboard|(?:what )?copied(?: text| stuff)?|text copied)";

    static readonly (Regex Rx, string Op)[] ClipboardRules =
    {
        (new(@"^(?:summarize|summarise|sum up|summary of)\s+" + Clip + "$", RegexOptions.Compiled), "summarize"),
        (new(@"^(?:explain|simplify)\s+" + Clip + "$", RegexOptions.Compiled), "explain"),
        (new(@"^(?:fix|correct|proofread|polish|clean up|check)\s+(?:(?:grammar|spelling|typos|grammar and spelling|spelling and grammar)\s+(?:in|of|on)\s+)?" + Clip + "$", RegexOptions.Compiled), "grammar"),
        (new(@"^(?:rewrite|reword|rephrase)\s+" + Clip + "$", RegexOptions.Compiled), "rewrite:clearer"),
        (new(@"^(?:what s on|what is on|show|display|read|view)\s+(?:on\s+)?" + Clip + "$", RegexOptions.Compiled), "show"),
        (new(@"^(?:clear|empty|wipe)\s+" + Clip + "$", RegexOptions.Compiled), "clear"),
        (new(@"^(?:restore|undo|bring back|revert)\s+(?:previous\s+|last\s+)?" + Clip + "$", RegexOptions.Compiled), "restore"),
        (new(@"^(?:(?:make|convert|change)\s+" + Clip + @"\s+(?:to\s+)?plain text|(?:strip|remove)\s+formatting\s+(?:from|in|of)\s+" + Clip + "|" + Clip + @"\s+(?:to\s+)?plain text)$", RegexOptions.Compiled), "plain"),
        (new(@"^(?:(?:make|convert|change)\s+" + Clip + @"\s+(?:to\s+)?(?:upper ?case|capital letters|all caps)|upper ?case\s+" + Clip + ")$", RegexOptions.Compiled), "upper"),
        (new(@"^(?:(?:make|convert|change)\s+" + Clip + @"\s+(?:to\s+)?(?:lower ?case|small letters)|lower ?case\s+" + Clip + ")$", RegexOptions.Compiled), "lower"),
        (new(@"^(?:(?:remove|strip|delete)\s+(?:line breaks|newlines|line feeds)\s+(?:from|in|of)\s+|join lines\s+(?:in|of|on)\s+)" + Clip + "$", RegexOptions.Compiled), "unwrap"),
        (new(@"^(?:count|how many)\s+words?\s+(?:are\s+)?(?:in|on|of)?\s*" + Clip + "$", RegexOptions.Compiled), "count"),
    };
    static readonly Regex ClipTranslate = new(@"^translate\s+" + Clip + @"\s+(?:to|into|in)\s+(?<l>[a-z ]{3,20})$", RegexOptions.Compiled);
    static readonly Regex ClipStyle = new(@"^(?:rewrite|reword|rephrase|make)\s+" + Clip + @"\s+(?:more\s+)?(?<s>formal|professional|casual|friendly|polite|simple|simpler|shorter|longer|concise|clearer)$", RegexOptions.Compiled);

    static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["english"] = "English", ["malayalam"] = "Malayalam", ["hindi"] = "Hindi", ["tamil"] = "Tamil", ["telugu"] = "Telugu", ["kannada"] = "Kannada",
        ["marathi"] = "Marathi", ["bengali"] = "Bengali", ["gujarati"] = "Gujarati", ["punjabi"] = "Punjabi", ["urdu"] = "Urdu", ["spanish"] = "Spanish",
        ["french"] = "French", ["german"] = "German", ["italian"] = "Italian", ["portuguese"] = "Portuguese", ["arabic"] = "Arabic", ["chinese"] = "Chinese",
        ["japanese"] = "Japanese", ["korean"] = "Korean", ["russian"] = "Russian", ["dutch"] = "Dutch", ["turkish"] = "Turkish", ["indonesian"] = "Indonesian",
    };

    // the clipboard action in Prep()'d text, or null: summarize | explain | grammar | translate:<language> | rewrite:<style> | show | clear | restore | plain | upper | lower | unwrap | count
    public static string? ClipboardOp(string t)
    {
        if (!t.Contains("clipboard") && !t.Contains("copied")) return null;
        foreach (var (rx, op) in ClipboardRules) if (rx.IsMatch(t)) return op;
        var m = ClipTranslate.Match(t);
        if (m.Success) return Languages.TryGetValue(m.Groups["l"].Value.Trim(), out var lang) ? "translate:" + lang : null;
        m = ClipStyle.Match(t);
        return m.Success ? "rewrite:" + m.Groups["s"].Value : null;
    }

    // ---------- questions: answered by the built-in model, not by a web search ----------

    // A spoken question ("who wrote Hamlet", "what is the capital of Australia", "explain photosynthesis") -> the question; otherwise null.
    // Polite requests ("can you open youtube") are not questions, and "search for ..." / "google ..." are handled before this (they open the browser).
    static readonly Regex QuestionRx = new(
        @"^\W*(?:hey\s+)?(?:roman[\s,]+)?(?:please\s+)?(?:(?:tell|show)\s+me\s+)?" +
        @"(?:(?:who|whom|whose|what|whats|what's|when|where|why|how|which)\b|(?:define|explain|describe|meaning\s+of|translate)\b|(?:tell\s+me\s+(?:about|what|how|why|who|when|where))\b|(?:is|are|was|were|do|does|did|can|could|will|would|should|has|have)\s+\w+\s+\w+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string? QuestionText(string raw)
    {
        string s = raw.Replace('’', '\'').Trim();
        int words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (words < 3 || words > 40 || !QuestionRx.IsMatch(s)) return null;
        // commands that happen to start like a question: "can you ..." / "could you ..." / "will you ..." / "would you ..." and "do it"
        if (Regex.IsMatch(s, @"^\W*(?:hey\s+)?(?:roman[\s,]+)?(?:please\s+)?(?:can|could|will|would)\s+you\b", RegexOptions.IgnoreCase)) return null;
        if (Regex.IsMatch(s, @"\b(?:the\s+screen|this\s+screen|my\s+screen|selected|highlighted|clipboard)\b", RegexOptions.IgnoreCase)) return null;
        return s.TrimEnd();
    }

    // ---------- "install Discord" ----------

    static readonly Regex InstallRx = new(
        @"^\W*(?:please\s+)?(?:(?:can|could|would|will)\s+you\s+(?:please\s+)?|(?:i|we)\s+(?:want|need|wanna|would\s+like)\s+to\s+|let'?s\s+|go\s+ahead\s+and\s+)?" +
        @"(?:(?:install|download\s+and\s+install)\s+(?:the\s+|a\s+|an\s+)?(?<n>[^,;.?!]{2,50}?)|download\s+(?:the\s+|a\s+|an\s+)?(?<n>[^,;.?!]{2,50}?)\s+(?:app|application|program|software|installer))" +
        @"(?:\s+(?:app|application|program|software|for\s+me|please|now|on\s+(?:my|this)\s+(?:pc|computer|laptop)|from\s+the\s+(?:microsoft\s+)?store))*\W*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // the program to install ("install Discord" -> "Discord"), or null; updates, "everything" and long sentences are not program names
    public static string? InstallName(string raw)
    {
        var m = InstallRx.Match(raw.Replace('’', '\''));
        if (!m.Success) return null;
        string n = m.Groups["n"].Value.Trim();
        if (n.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 5) return null;
        if (Regex.IsMatch(n, @"^(?:it|this|that|them|these|those|everything|all|updates?|windows updates?|the updates?|an update|drivers?|something|anything|more|now|again)$|\b(?:update|updates|upgrade|how|what|why|which)\b", RegexOptions.IgnoreCase)) return null;
        return n;
    }

    // ---------- "reply to this" ----------

    static readonly Regex ReplyRx = new(
        @"^\W*(?:please\s+)?(?:(?:can|could|would|will)\s+you\s+(?:please\s+)?)?(?:(?:write|draft|compose|make|give\s+me|type)\s+)?(?:a\s+|me\s+a\s+)?(?:reply|response)(?:\s+back)?\s+(?:to|for)\s+" +
        @"(?:(?:the|this|that)\s+(?:message|email|mail|text|comment|post|question)|this|that|it|what\s+i\s+copied|the\s+clipboard|my\s+clipboard)\b[\s,.]*(?<rest>.*?)[.!?\s]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ---------- "copy the text from my screen" ----------

    // "paragraphs;window" | "lines;screen" | "flat;window": how to keep the line breaks, and which part of the screen; null when it isn't this request
    public static string? ScreenCopyOp(string raw)
    {
        string s = raw.ToLowerInvariant().Replace('’', '\'');
        if (!Regex.IsMatch(s, @"^\W*(?:please\s+)?(?:(?:can|could|would|will)\s+you\s+(?:please\s+)?)?(?:copy|grab|get|take|extract|capture|pull|read|scan|ocr)\b")) return null;
        if (!Regex.IsMatch(s, @"\b(?:screen|window|page|display)\b")) return null;
        if (!Regex.IsMatch(s, @"\b(?:text|words|writing|content)\b|what(?:'s| is)\s+(?:on|in)\b|\bocr\b")) return null;
        if (Regex.IsMatch(s, @"\b(?:clipboard|selected|selection|highlighted)\b") || s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 18) return null;
        string mode = Regex.IsMatch(s, @"\b(?:one line|single line|1 line|no line breaks|without (?:any )?(?:line )?breaks|without new ?lines|as (?:one|a|1) (?:paragraph|line)|flat|joined|on one line|in one line)\b") ? "flat"
                    : Regex.IsMatch(s, @"\b(?:with (?:the )?(?:line|new ?line)s?(?: breaks)?|keep (?:the )?(?:line|lines|line breaks|new ?lines)|(?:exactly|just) as (?:it is|shown|it appears|it looks)|as it is|line by line|every line|same lines|as shown)\b") ? "lines"
                    : "paragraphs";
        bool whole = Regex.IsMatch(s, @"\b(?:whole|entire|full|all of the|everything on (?:my|the)) screen\b|\ball screens\b");
        return mode + ";" + (whole ? "screen" : "window");
    }

    // ---------- "fix this" and friends: the text you have selected ----------

    const string SelWord = @"(?:this|that|it|selection|selected(?: text| part)?|highlighted(?: text| part)?|what selected|what highlighted)";
    static readonly (Regex Rx, string Op)[] SelectionRules =
    {
        (new(@"^(?:fix|correct|proofread|polish|clean up|edit|check)\s+" + SelWord + "$", RegexOptions.Compiled), "grammar"),
        (new(@"^(?:fix|correct|proofread|check)\s+(?:grammar|spelling|typos|mistakes|errors|grammar and spelling|spelling and grammar)(?:\s+(?:in|of|on|for)\s+" + SelWord + ")?$", RegexOptions.Compiled), "grammar"),
        (new(@"^(?:rewrite|reword|rephrase|paraphrase)\s+" + SelWord + "$", RegexOptions.Compiled), "rewrite:clearer"),
        (new(@"^(?:(?:make|convert|change)\s+" + SelWord + @"\s+(?:to\s+)?(?:upper ?case|capital letters|all caps)|upper ?case\s+" + SelWord + ")$", RegexOptions.Compiled), "upper"),
        (new(@"^(?:(?:make|convert|change)\s+" + SelWord + @"\s+(?:to\s+)?(?:lower ?case|small letters)|lower ?case\s+" + SelWord + ")$", RegexOptions.Compiled), "lower"),
        (new(@"^(?:remove|strip)\s+(?:line breaks|newlines)\s+(?:from|in|of)\s+" + SelWord + "$", RegexOptions.Compiled), "unwrap"),
        (new(@"^(?:summarize|summarise|sum up)\s+" + SelWord + "$", RegexOptions.Compiled), "summarize"),
        (new(@"^explain\s+" + SelWord + "$", RegexOptions.Compiled), "explain"),
    };
    static readonly Regex SelTranslate = new(@"^translate\s+" + SelWord + @"\s+(?:to|into|in)\s+(?<l>[a-z ]{3,20})$", RegexOptions.Compiled);
    static readonly Regex SelStyle = new(@"^(?:rewrite|reword|rephrase|make)\s+" + SelWord + @"\s+(?:sound\s+)?(?:more\s+)?(?<s>formal|professional|casual|friendly|polite|simple|simpler|shorter|longer|concise|clearer)$", RegexOptions.Compiled);

    // the action on the selected text in Prep()'d text, or null: grammar | translate:<language> | rewrite:<style> | upper | lower | unwrap | summarize | explain
    public static string? SelectionOp(string t)
    {
        if (t.Contains("clipboard") || t.Contains("copied")) return null;   // those are the clipboard rules
        foreach (var (rx, op) in SelectionRules) if (rx.IsMatch(t)) return op;
        var m = SelTranslate.Match(t);
        if (m.Success) return Languages.TryGetValue(m.Groups["l"].Value.Trim(), out var lang) ? "translate:" + lang : null;
        m = SelStyle.Match(t);
        return m.Success ? "rewrite:" + m.Groups["s"].Value : null;
    }

    // ---------- the question on the screen ----------

    // Written for Prep()'d text ("can you solve this mcq for me" arrives as "solve this mcq for"). A bare "what's the answer" is NOT
    // matched: it may be a spoken question. The request has to point at the screen, at "this", or ask for the "correct" option.
    static readonly Regex ScreenQuestionRule = new(
        @"^(?:(?:check|look at|read|scan)\s+(?:screen|question)\s+and\s+)?(?:answer|solve|do|complete)\s+(?:this\s+|that\s+|current\s+|visible\s+)?(?:question|mcq|quiz question|quiz|problem|multiple choice(?:\s+question)?)(?:\s+(?:on|from|in)\s+(?:this\s+)?screen)?(?:\s+(?:for|it|now))*$" +
        @"|^(?:answer|solve)\s+(?:this|it)$" +
        @"|^(?:what is|what s|whats|which is|which (?:one|1) is|which option is|tell|give)\s+(?:correct\s+|right\s+)?(?:answer|option|choice|one|1)(?:\s+is)?\s+(?:to|for)\s+this(?:\s+(?:question|mcq|quiz|problem))?$" +   // (Prep turns "one" into "1")
        @"|^(?:what is|what s|whats|which is|which (?:one|1) is|tell)\s+(?:correct|right)\s+(?:answer|option|choice|one|1)$" +
        @"|^which\s+(?:option|one|1|choice|answer)\s+is\s+(?:correct|right)(?:\s+(?:one|1))?$" +
        @"|^(?:check|read|look at|scan)\s+(?:screen|question)(?:\s+and)?\s+(?:tell\s+)?(?:answer|solve)(?:\s+(?:this|it|question|mcq|answer))?$" +
        // how Whisper really writes it (from the log): "answer this MCQ" -> "On to this MCQ", "Order the empty", "Answer the M"; "look at my screen and answer the MCQ" -> "... answer the M"
        @"|^(?:answer|answers|answered|solve|do|on to|onto|order|ensure|and so|and sir)\s+(?:this\s+|that\s+|current\s+)?(?:mcqs?|m c qs?|m q|mcu|mcq s|emcee|m|empty|queue|quiz|question|problem)$" +
        @"|^(?:this is|here is)\s+(?:an?\s+)?(?:mcqs?|m c q)$" +
        @"|^(?:look at|check|read|scan|watch|welcome|see)\s+(?:screen|question)\s+(?:and|then)\s+(?:answer|answers|solve|order|on to|ensure|and so)\s*(?:this\s+|that\s+)?(?:\w{1,12})?$",
        RegexOptions.Compiled);

    // ---------- voice typing ----------

    // Written for Prep()'d text (lowercase, fillers such as "please/can/you/i/want/me/my/the/a" removed): "can you do voice typing for me"
    // arrives as "do voice typing for"
    static readonly Regex DictationStart = new(
        @"^(?:(?:to|let|lets|do|start|begin|enable|activate|turn on|switch on|use|open|launch|go into|go to|enter|resume|try|put on|get)\s+)*" +
        @"(?:voice typing|voice type|voice dictation|dictation(?: mode)?|dictating|dictate|speech to text)" +
        @"(?:\s+(?:on|mode|now|for|please|again))*$" +
        @"|^(?:to\s+)?type (?:what (?:(?:i|we|m|am)\s+)*(?:say|speak|saying)|for|by voice|with voice|using voice|using my voice)(?:\s+(?:now|for|please))*$",   // Prep drops the \"I\" of \"what I say\" and splits \"I'm\"
        RegexOptions.Compiled);

    // ---------- "play <something> in Apple Music" ----------

    const string Polite = @"(?:(?:hey\s+)?(?:please\s+)?(?:(?:can|could|would|will)\s+you\s+(?:please\s+)?|(?:i|we)\s+(?:want|need|wanna|would\s+like|gotta)\s+to\s+|i'?d\s+like\s+to\s+|let'?s\s+|let\s+me\s+)?)";
    const string AppleName = @"apple\s*-?\s*music";
    static readonly RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    static readonly Regex[] MusicForms =
    {
        // open Apple Music and play X  /  launch Apple Music, then play X
        new(@"^\W*" + Polite + @"(?:open|launch|start|run|fire\s+up)\s+(?:the\s+)?" + AppleName + @"(?:\s+app)?\s*[,.]?\s*(?:and\s+|then\s+|and\s+then\s+)?(?:please\s+)?(?:play|put\s+on)\s+(?<q>.+?)\W*$", Ci),
        // play X on / in / using Apple Music
        new(@"^\W*" + Polite + @"(?:play|put\s+on)\s+(?<q>.+?)\s+(?:on|in|using|with|from|through|via)\s+(?:the\s+)?" + AppleName + @"(?:\s+app)?\W*$", Ci),
        // Apple Music, play X
        new(@"^\W*" + AppleName + @"\s*[,:.]?\s*(?:please\s+)?play\s+(?<q>.+?)\W*$", Ci),
    };

    // "Open Apple Music and play Michael Jackson" -> "Michael Jackson"; null when the sentence is not such a request
    public static string? MusicRequest(string raw)
    {
        raw = raw.Replace('’', '\'');
        foreach (var form in MusicForms)
        {
            var m = form.Match(raw);
            if (!m.Success) continue;
            string q = m.Groups["q"].Value.Trim(' ', '.', ',', '"');
            q = Regex.Replace(q, @"\s+(?:please|for me|now)$", "", RegexOptions.IgnoreCase).Trim();
            if (q.Length >= 2 && q.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 12) return q;
        }
        return null;
    }

    // ---------- loosely worded "open ..." requests ----------

    static readonly Regex Launching = new(
        @"^\W*(?:(?:hey\s+)?(?:please\s+)?)" +
        @"(?:(?:can|could|would|will)\s+you\s+(?:please\s+)?|(?:i|we)\s+(?:want|need|wanna|would\s+like|gotta)\s+to\s+|i'?d\s+like\s+to\s+|let'?s\s+|let\s+me\s+|go\s+ahead\s+and\s+)?" +
        @"(?<verb>open|launch|start|run|load|play|fire\s+up|pull\s+up|bring\s+up|show\s+me|take\s+me\s+to|go\s+to|switch\s+to|browse|use)\s+" +
        @"(?:up\s+)?(?:the\s+|my\s+|a\s+)?(.+?)" +
        @"(?:\s+(?:app|application|program|folder|directory|website|site|page|please|for\s+me|now|again))*\W*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // negations and questions are not requests: "I don't want to play valorant", "how do I open youtube", "what is valorant"
    static readonly Regex NotARequest = new(
        @"\b(not|never|no|why|how|what|who|when|where|which|if|whether|should|tell|explain|mean|means|don'?t|doesn'?t|didn'?t|can'?t|won'?t|isn'?t|wasn'?t|shouldn'?t|couldn'?t)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "I want to play valorant" / "take me to youtube" / "can you launch the calculator for me" -> "valorant" / "youtube" / "calculator"
    public static string? LaunchSubject(string raw) => LaunchSubjectAndVerb(raw).Subject;

    // ... and which verb it was ("play", "take me to", "open"...)
    public static (string? Subject, string Verb) LaunchSubjectAndVerb(string raw)
    {
        raw = raw.Replace('’', '\'');
        if (raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length > 10 || NotARequest.IsMatch(raw)) return (null, "");
        var m = Launching.Match(raw);
        if (!m.Success) return (null, "");
        string subject = m.Groups[1].Value.Trim();
        string verb = Regex.Replace(m.Groups["verb"].Value.ToLowerInvariant(), @"\s+", " ");
        return subject.Length > 0 && subject.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 5 ? (subject, verb) : (null, "");
    }

    // ---------- folders ----------

    // verbs that can mean "show me this folder" (not "play" or "use")
    static readonly Regex FolderVerbs = new(@"^(open|launch|show me|go to|take me to|pull up|bring up|switch to|browse)$", RegexOptions.Compiled);

    // how well a folder has to score to beat an app that only partly matches the name
    public const double StrongFolder = 35;

    // A folder found in the folder list. Nothing to do with the language model: the same list-and-rank every time.
    static Intent FolderIntent(FolderHit hit, string subject)
    {
        string others = hit.Candidates > 1 ? $", {hit.Candidates - 1} other folder(s) have this name" : "";
        return new Intent(IntentKind.Folder, hit.Path, $"folder '{subject}' -> {hit.Path} (score {hit.Score:0.0}{others}{(hit.Confirmed ? ", confirmed by you" : "")})");
    }

    // which of your "open ..." rows is this subject? ("downloads" -> "open downloads")
    static (Cmd? Row, double Score, double Margin) RowBySubject(string subject, IReadOnlyList<Cmd> table)
    {
        string said = CommandMatcher.Normalize(subject);
        Cmd? best = null; double s1 = 0, s2 = 0;
        foreach (var c in table)
        {
            var m = Regex.Match(c.Phrase.Trim(), @"^open\s+(.+)$", RegexOptions.IgnoreCase);
            if (!m.Success || IsDangerous(c)) continue;
            double s = CommandMatcher.Similarity(said, CommandMatcher.Normalize(m.Groups[1].Value));
            if (s > s1) { s2 = s1; s1 = s; best = c; } else if (s > s2) s2 = s;
        }
        return (best, s1, s1 - s2);
    }
}
