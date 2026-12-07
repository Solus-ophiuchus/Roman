using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

// Timers, reminders, notes and a to-do list, all kept in plain files on this PC (%APPDATA%\Roman: reminders.json, todo.json, notes.txt) and
// shown on screen, never read aloud:
//   "set a timer for 10 minutes"            "remind me in 20 minutes to call mom"        "remind me tomorrow at 9 to send the report"
//   "note: buy milk"                        "add eggs to my list"                          "what's on my list"        "cross off eggs"
// The words of a note, a reminder or a list item are private: they are never written to Roman's log.

sealed class Alarm
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "reminder";     // timer | reminder
    public DateTime Due { get; set; }
    public string Text { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.Now;
}

sealed class TodoItem
{
    public string Text { get; set; } = "";
    public DateTime Added { get; set; } = DateTime.Now;
    public bool Done { get; set; }
}

static class Personal
{
    static readonly object gate = new();
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    const RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    // ROMAN_PERSONAL_DIR lets the tests use a scratch folder
    static string Dir => Environment.GetEnvironmentVariable("ROMAN_PERSONAL_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Roman");
    static string AlarmFile => Path.Combine(Dir, "reminders.json");
    static string TodoFile => Path.Combine(Dir, "todo.json");
    static string TodoBackup => Path.Combine(Dir, "todo.cleared.json");
    public static string NotesFile => Path.Combine(Dir, "notes.txt");

    static T LoadJson<T>(string file) where T : new()
    {
        try { return File.Exists(file) ? JsonSerializer.Deserialize<T>(File.ReadAllText(file)) ?? new T() : new T(); } catch { return new T(); }
    }
    static void SaveJson(string file, object data)
    {
        try { Directory.CreateDirectory(Dir); File.WriteAllText(file, JsonSerializer.Serialize(data, Json)); } catch { }
    }

    static List<Alarm> Alarms() => LoadJson<List<Alarm>>(AlarmFile);
    static List<TodoItem> Todo() => LoadJson<List<TodoItem>>(TodoFile);

    // ---------- alarms that have come due (the app asks once a second) ----------

    public static List<Alarm> TakeDue(DateTime now)
    {
        lock (gate)
        {
            if (!File.Exists(AlarmFile)) return new();
            var all = Alarms();
            var due = all.Where(a => a.Due <= now).OrderBy(a => a.Due).ToList();
            if (due.Count > 0) { all.RemoveAll(a => a.Due <= now); SaveJson(AlarmFile, all); }
            return due;
        }
    }

    public static int PendingCount { get { lock (gate) return File.Exists(AlarmFile) ? Alarms().Count : 0; } }

    // ---------- understanding the sentence ----------

    // The action for a sentence about timers, reminders, notes or the list ("kind|argument|text"), or null when it is none of them.
    // The words of a note stay as they were said (capital letters included).
    public static string? Parse(string raw, DateTime now)
    {
        string s = Regex.Replace(raw.Replace('’', '\''), @"\s+", " ").Trim().TrimEnd('.', '!', '?', ',', ' ');
        if (s.Length < 4 || s.Split(' ').Length > 60) return null;
        Match m;

        // ----- the list -----
        const string The = @"(?:my|the|our)\s+(?:to-?\s?do\s+|todo\s+|task\s+|shopping\s+|grocery\s+)?(?:list|to-?dos?|tasks)";
        if ((m = Regex.Match(s, @"^(?:please\s+)?(?:add|put|place|stick)\s+(?<t>.+?)\s+(?:to|on|onto|in|into)\s+" + The + "$", Ci)).Success ||
            (m = Regex.Match(s, @"^(?:please\s+)?(?:add\s+(?:a\s+|an\s+)?(?:task|to-?\s?do|item)|add\s+to\s+" + The + @"|to-?\s?do|todo)\s*[:,\-]?\s+(?<t>.+)$", Ci)).Success)
            return "todo-add||" + m.Groups["t"].Value.Trim();
        if (Regex.IsMatch(s, @"^(?:what(?:'s| is| are)?|show|read|open|display|list|tell me|give me)\s+(?:me\s+)?(?:(?:is|are)\s+)?(?:on\s+)?" + The + "$", Ci) ||
            Regex.IsMatch(s, @"^what (?:do|have) i (?:still |even )?(?:need|have|got) to do(?: today| now)?$", Ci)) return "todo-show";
        if ((m = Regex.Match(s, @"^(?:please\s+)?(?:(?:mark|tick|check|cross|strike|scratch)\s+(?:off\s+)?)(?<t>.+?)(?:\s+(?:as\s+)?(?:done|complete|completed|finished|off))?(?:\s+(?:on|from|in|off)\s+" + The + ")?$", Ci)).Success
            && !Regex.IsMatch(m.Groups["t"].Value, @"^(?:the\s+)?(?:screen|window|text|clipboard)$", Ci) && Regex.IsMatch(s, @"\b(?:off|done|complete|completed|finished)\b|list", Ci))
            return "todo-done||" + m.Groups["t"].Value.Trim();
        if ((m = Regex.Match(s, @"^(?:please\s+)?(?:remove|delete|take|drop|scratch)\s+(?<t>.+?)\s+(?:from|off|out of)\s+" + The + "$", Ci)).Success)
            return "todo-remove||" + m.Groups["t"].Value.Trim();
        if (Regex.IsMatch(s, @"^(?:please\s+)?(?:clear|empty|wipe|reset)\s+" + The + "$", Ci)) return "todo-clear";
        if (Regex.IsMatch(s, @"^(?:please\s+)?(?:restore|undo|bring back|get back)\s+(?:clearing\s+)?" + The + "$", Ci)) return "todo-restore";

        // ----- notes -----
        if (Regex.IsMatch(s, @"^(?:show|read|display|list|what(?:'s| are| is)?)\s+(?:me\s+)?(?:on\s+)?(?:my|the)\s+(?:last\s+|latest\s+|recent\s+)?notes?$", Ci)) return "notes-show";
        if (Regex.IsMatch(s, @"^(?:open|edit)\s+(?:my|the)\s+notes?(?:\s+file)?$", Ci)) return "notes-open";
        if ((m = Regex.Match(s, @"^(?:please\s+)?(?:(?:(?:take|make|write|jot|add|save|keep|create)\s+(?:a\s+|me\s+a\s+)?note(?:\s+(?:that|of|to\s+(?:self|myself)|saying|down))?)|(?:note(?:\s+(?:that|down|to\s+(?:self|myself)))?)|(?:(?:write|jot|note)\s+(?:this\s+)?down)|(?:remember\s+that))(?=\W|$)\s*[:,\-]?\s*(?<t>.*)$", Ci)).Success)
            return "note||" + m.Groups["t"].Value.Trim();

        // ----- what is running / cancel -----
        if (Regex.IsMatch(s, @"^(?:what|which)\s+(?:timers?|reminders?|alarms?)\s+(?:do i have|are (?:set|running|active)|have i (?:got|set))(?:\s+(?:running|set))?$|^(?:show|list|read|display|check)\s+(?:me\s+)?(?:(?:my|the|all)\s+)*(?:active\s+|running\s+)?(?:timers?|reminders?|alarms?)$|^(?:how much|how long)\s+(?:time\s+)?(?:is\s+)?(?:left|remaining)(?:\s+on\s+(?:my|the)\s+timer)?$|^how long (?:is|has)\s+(?:left\s+)?(?:on\s+)?(?:my|the)\s+timer(?:\s+(?:left|got|remaining))?$|^(?:when|what time)\s+(?:is|was)\s+(?:my\s+)?(?:next\s+)?(?:reminder|timer|alarm)(?:\s+(?:set|due))?$", Ci))
            return "alarms-show";
        if ((m = Regex.Match(s, @"^(?:please\s+)?(?:cancel|delete|stop|remove|clear|dismiss|turn off|kill|end)\s+(?<q>(?:(?:my|the|all|all of my|all my|every|any)\s+)*)(?<k>timers?|reminders?|alarms?)$", Ci)).Success)
        {
            string kind = m.Groups["k"].Value.ToLowerInvariant().StartsWith("timer") ? "timer" : "reminder";
            return (Regex.IsMatch(m.Groups["q"].Value, @"\b(?:all|every)\b", Ci) || m.Groups["k"].Value.EndsWith("s", StringComparison.OrdinalIgnoreCase) ? "alarms-cancel-all|" : "alarm-cancel|") + kind;
        }

        // ----- timers -----
        string conv = Calc.NumberWordsToDigits(s, keepCase: true);
        if (Regex.IsMatch(conv, @"\btimer\b", Ci) && Regex.IsMatch(conv, @"^(?:please\s+|(?:can|could|would|will)\s+you\s+(?:please\s+)?|i\s+(?:need|want)\s+(?:you\s+to\s+(?:set\s+)?)?)?(?:(?:set|start|create|make|begin|run|put|get|give)\b|timer\b|(?:a|an|\d)\b)", Ci))
        {
            string pre = PreDuration(conv);
            var span = FindDurationIn(pre);
            if (span != null)
            {
                string rest = pre.Remove(span.Value.Index, span.Value.Length);
                string label = CleanLabel(Regex.Replace(Regex.Replace(Regex.Replace(rest, @"\b(?:set|start|create|make|begin|run|put|get|give)\b", " ", Ci), @"\b(?:an?\s+)?timer\b", " ", Ci), @"\b(?:please|can you|could you|would you|will you|me|for me|i need|i want)\b", " ", Ci));
                return $"timer|{(int)Math.Round(span.Value.Seconds)}|{label}";
            }
            return null;
        }

        // ----- alarms and reminders -----
        bool alarm = Regex.IsMatch(conv, @"^(?:please\s+)?(?:(?:can|could|would|will)\s+you\s+)?(?:set|create|make|add)\s+(?:me\s+)?(?:an?\s+)?alarm\b", Ci);
        if (alarm || (m = Regex.Match(conv, @"^(?:please\s+)?(?:(?:can|could|would|will)\s+you\s+(?:please\s+)?)?(?:remind\s+me|set\s+(?:me\s+)?(?:an?\s+)?reminder|add\s+(?:an?\s+)?reminder|create\s+(?:an?\s+)?reminder|make\s+(?:an?\s+)?reminder|reminder)\b[\s,:]*(?<rest>.*)$", Ci)).Success)
        {
            string rest = alarm ? Regex.Replace(conv, @"^(?:please\s+)?(?:(?:can|could|would|will)\s+you\s+)?(?:set|create|make|add)\s+(?:me\s+)?(?:an?\s+)?alarm\b", "", Ci) : m!.Groups["rest"].Value;
            var when = ResolveWhen(rest, now, out string text, out string? error);
            if (when == null) return "need-time|" + (error ?? "") + "|" + (alarm ? "Alarm" : CleanLabel(rest));
            if (alarm && text.Length == 0) text = "Alarm";
            return $"remind|{when.Value:yyyy-MM-ddTHH:mm:ss}|{(text.Length > 0 ? text : "Reminder")}";
        }
        return null;
    }

    // ----- the time in a sentence -----

    const string Unit = @"(?:seconds?|secs?|minutes?|mins?|hours?|hrs?|days?|weeks?)";
    static readonly Regex DurationRx = new(@"(?<lead>\b(?:in|after|within|for)\s+)?(?<dur>(?:\d+(?:\.\d+)?\s*" + Unit + @"\b(?:\s*,?\s*(?:and\s+)?)?)+)(?<tail>\s+from now)?", Ci);
    static readonly Regex DurationPre = new(@"\b(?:an?|one)\s+hour\s+and\s+a\s+half\b|\bhalf\s+(?:an?\s+)?hour\b|\bquarter\s+of\s+an\s+hour\b|\b(?:an?|one)\s+(?=(?:second|minute|hour|day|week)\b)|\ba\s+couple\s+of\b|\bcouple\s+of\b", Ci);

    static string PreDuration(string c) =>
        DurationPre.Replace(c, m => m.Value.ToLowerInvariant() switch
        {
            var v when v.StartsWith("a couple") || v.StartsWith("couple") => "2 ",
            var v when v.Contains("hour and a half") => "90 minutes",
            var v when v.StartsWith("half") => "30 minutes",
            var v when v.StartsWith("quarter") => "15 minutes",
            _ => "1 ",
        });

    static readonly Regex AtRx = new(
        @"(?<pre>\b(?:at|by|around|for)\s+)?\b(?:(?<h>\d{1,2})[:.](?<m>\d{2})\s*(?<ap>a\.?\s?m\.?|p\.?\s?m\.?)?|(?<h2>\d{1,2})\s*(?<ap2>a\.?\s?m\.?|p\.?\s?m\.?)(?![a-z])|(?<nm>noon|midnight)|half past (?<hp>\d{1,2})|quarter past (?<qp>\d{1,2})|quarter to (?<qt>\d{1,2})|(?<h3>\d{1,2})\s*o'?clock)(?:\s+(?<dp>in the (?:morning|afternoon|evening)|at night|tonight))?", Ci);
    static readonly Regex AtBareRx = new(@"\b(?:at|by|around)\s+(?<h>\d{1,2})(?![\d:.])(?:\s+(?<dp>in the (?:morning|afternoon|evening)|at night))?", Ci);
    static readonly Regex DayRx = new(@"\b(?<day>today|tonight|tomorrow|day after tomorrow|this\s+(?:morning|afternoon|evening)|(?:(?:on|next|this)\s+)?(?<wd>monday|tuesday|wednesday|thursday|friday|saturday|sunday))\b(?:\s+(?<part>morning|afternoon|evening|night))?", Ci);

    // when a sentence says it should happen; also what is left of the sentence (the reminder's words). null + error when there is no usable time.
    static DateTime? ResolveWhen(string rest, DateTime now, out string text, out string? error)
    {
        error = null; text = "";
        string c = PreDuration(rest);
        string work = c;

        var dur = FindDurationIn(c);
        if (dur != null && (dur.Value.Lead || dur.Value.Tail))
        {
            text = CleanLabel(c.Remove(dur.Value.Index, dur.Value.Length));
            return now.AddSeconds(dur.Value.Seconds);
        }

        int? hour = null, minute = 0; bool? pm = null; int daysAhead = 0; bool dayGiven = false; string? partOfDay = null;
        // the day
        var dm = DayRx.Match(work);
        if (dm.Success)
        {
            dayGiven = true;
            string d = dm.Groups["day"].Value.ToLowerInvariant();
            if (d.StartsWith("tomorrow")) daysAhead = 1;
            else if (d.StartsWith("day after")) daysAhead = 2;
            else if (dm.Groups["wd"].Success)
            {
                var target = Enum.Parse<DayOfWeek>(dm.Groups["wd"].Value, true);
                daysAhead = ((int)target - (int)now.DayOfWeek + 7) % 7;
                if (daysAhead == 0 && d.StartsWith("next")) daysAhead = 7;
            }
            else if (d is "tonight") partOfDay = "night";
            else if (d.StartsWith("this")) partOfDay = d.Split(' ').Last();
            if (dm.Groups["part"].Success) partOfDay = dm.Groups["part"].Value.ToLowerInvariant();
            work = work.Remove(dm.Index, dm.Length);
        }
        // the clock time
        var tm = AtRx.Match(work);
        bool bare = false;
        if (!tm.Success) { tm = AtBareRx.Match(work); bare = tm.Success; }
        if (tm.Success)
        {
            if (bare) { hour = int.Parse(tm.Groups["h"].Value); if (tm.Groups["dp"].Success) partOfDay ??= PartOf(tm.Groups["dp"].Value); }
            else if (tm.Groups["nm"].Success) { hour = tm.Groups["nm"].Value.ToLowerInvariant() == "noon" ? 12 : 0; pm = hour == 12 ? true : false; if (hour == 0) pm = false; }
            else if (tm.Groups["hp"].Success) { hour = int.Parse(tm.Groups["hp"].Value); minute = 30; }
            else if (tm.Groups["qp"].Success) { hour = int.Parse(tm.Groups["qp"].Value); minute = 15; }
            else if (tm.Groups["qt"].Success) { hour = int.Parse(tm.Groups["qt"].Value) - 1; minute = 45; }
            else if (tm.Groups["h"].Success) { hour = int.Parse(tm.Groups["h"].Value); minute = int.Parse(tm.Groups["m"].Value); SetAp(tm.Groups["ap"], ref pm); }
            else if (tm.Groups["h2"].Success) { hour = int.Parse(tm.Groups["h2"].Value); SetAp(tm.Groups["ap2"], ref pm); }
            else if (tm.Groups["h3"].Success) hour = int.Parse(tm.Groups["h3"].Value);
            if (tm.Groups["dp"].Success) partOfDay ??= PartOf(tm.Groups["dp"].Value);
            work = work.Remove(tm.Index, tm.Length);
        }
        if (hour == null && partOfDay == null && !dayGiven) { error = "when"; return null; }
        if (hour == null && partOfDay == null && dayGiven && daysAhead == 0) { error = "when"; return null; }   // "today" alone
        if (hour is > 24 || minute is > 59) { error = "when"; return null; }

        DateTime due;
        if (hour == null)
        {
            int h = partOfDay switch { "morning" => 9, "afternoon" => 15, "evening" => 18, "night" => 20, _ => 9 };
            due = now.Date.AddDays(daysAhead).AddHours(h);
        }
        else
        {
            int h = hour.Value % 24;
            if (pm == true && h < 12) h += 12;
            else if (pm == false && h == 12) h = 0;
            else if (pm == null && h is >= 1 and <= 12)
            {
                if (partOfDay is "afternoon" or "evening" or "night") { if (h < 12) h += 12; }
                else if (partOfDay == "morning") { if (h == 12) h = 0; }
                else if (dayGiven) { h = h <= 6 ? h + 12 : h == 12 ? 12 : h; }                     // "tomorrow at 5" is the afternoon, "at 9" the morning
                else
                {
                    // no day, no am/pm: the next time that clock reading comes round
                    var am = now.Date.AddHours(h % 12).AddMinutes(minute ?? 0); var pmT = now.Date.AddHours(h % 12 + 12).AddMinutes(minute ?? 0);
                    var next = new[] { am, pmT }.Where(t => t > now).OrderBy(t => t).FirstOrDefault();
                    due = next == default ? am.AddDays(1) : next;
                    text = CleanLabel(work);
                    return due;
                }
            }
            due = now.Date.AddDays(daysAhead).AddHours(h).AddMinutes(minute ?? 0);
        }
        if (due <= now)
        {
            if (!dayGiven) due = due.AddDays(1);
            else { error = "past"; return null; }
        }
        text = CleanLabel(work);
        return due;
    }

    static void SetAp(Group g, ref bool? pm) { if (g.Success) pm = g.Value.ToLowerInvariant().StartsWith("p"); }
    static string PartOf(string s) { s = s.ToLowerInvariant(); return s.Contains("morning") ? "morning" : s.Contains("afternoon") ? "afternoon" : s.Contains("evening") ? "evening" : "night"; }

    static (int Index, int Length, double Seconds, bool Lead, bool Tail)? FindDurationIn(string c)
    {
        var m = DurationRx.Match(c);
        if (!m.Success) return null;
        double sec = 0;
        foreach (Match u in Regex.Matches(m.Groups["dur"].Value, @"(\d+(?:\.\d+)?)\s*(" + Unit + ")", Ci))
        {
            double n = double.Parse(u.Groups[1].Value, Inv); string w = u.Groups[2].Value.ToLowerInvariant();
            sec += n * (w.StartsWith("sec") ? 1 : w.StartsWith("min") ? 60 : w.StartsWith("h") ? 3600 : w.StartsWith("d") ? 86400 : 604800);
        }
        if (sec <= 0) return null;
        string lead = m.Groups["lead"].Value.Trim().ToLowerInvariant();
        return (m.Index, m.Length, sec, lead is "in" or "after" or "within", m.Groups["tail"].Success);
    }

    // what is left of a sentence once the time words are gone: the thing to be reminded of
    static string CleanLabel(string s)
    {
        s = Regex.Replace(s, @"\s+", " ").Trim(' ', ',', '.', ':', ';', '-');
        s = Regex.Replace(s, @"^(?:for|of|called|named|labeled|labelled|to|that says|saying|that|about|me to|me that)\s+", "", Ci);
        s = Regex.Replace(s, @"^(?:to|that|about)\s+", "", Ci);
        s = Regex.Replace(s, @"\s+(?:for|of|in|at|on|by|and|to|then|from now)$", "", Ci).Trim(' ', ',', '.');
        return s.Length == 0 ? "" : char.ToUpperInvariant(s[0]) + s[1..];
    }

    // ---------- doing it ----------

    public static QuickAnswer Execute(string op, DateTime now)
    {
        var p = op.Split('|', 3);
        string verb = p[0], a = p.Length > 1 ? p[1] : "", text = p.Length > 2 ? p[2] : "";
        switch (verb)
        {
            case "timer":
            {
                int secs = int.Parse(a, Inv);
                var due = now.AddSeconds(secs);
                AddAlarm("timer", due, text);
                return new QuickAnswer($"Timer set: {Span(secs)}", (text.Length > 0 ? text + "\n" : "") + "Rings at " + due.ToString("h:mm:ss tt", Inv));
            }
            case "remind":
            {
                var due = DateTime.ParseExact(a, "yyyy-MM-ddTHH:mm:ss", Inv);
                AddAlarm("reminder", due, text);
                return new QuickAnswer("Reminder set", text + "\n" + When(due, now));
            }
            case "need-time":
                return new QuickAnswer(a == "past" ? "That time has already passed" : "When should I remind you?",
                    "Say it with a time, for example \"remind me in 20 minutes to call mom\" or \"remind me tomorrow at 9 to send the report\".", false);
            case "note":
                if (text.Length == 0) return new QuickAnswer("What should the note say?", "Say it in one go: \"note: buy milk\".", false);
                text = Cap(text.Trim(' ', '"'));
                try { Directory.CreateDirectory(Dir); File.AppendAllText(NotesFile, $"{now:yyyy-MM-dd HH:mm}  {text}{Environment.NewLine}"); }
                catch (Exception ex) { return new QuickAnswer("Couldn't save the note", ex.Message, false); }
                return new QuickAnswer("Noted", text);
            case "notes-show":
            {
                var lines = File.Exists(NotesFile) ? File.ReadAllLines(NotesFile).Where(l => l.Trim().Length > 0).TakeLast(10).Reverse().ToList() : new();
                return lines.Count == 0 ? new QuickAnswer("No notes yet", "Say \"note: buy milk\" to write one.") : new QuickAnswer($"Your last {lines.Count} note{(lines.Count == 1 ? "" : "s")}", string.Join("\n", lines));
            }
            case "notes-open":
                if (!File.Exists(NotesFile)) return new QuickAnswer("No notes yet", "Say \"note: buy milk\" to write one.");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(NotesFile) { UseShellExecute = true });
                return new QuickAnswer("Opened your notes", NotesFile);

            case "todo-add":
            {
                var items = SplitItems(text);
                if (items.Count == 0) return new QuickAnswer("What should I add?", "Say \"add milk to my list\".", false);
                lock (gate)
                {
                    var list = Todo();
                    foreach (var it in items) if (!list.Any(x => !x.Done && x.Text.Equals(it, StringComparison.OrdinalIgnoreCase))) list.Add(new TodoItem { Text = it });
                    SaveJson(TodoFile, list);
                    return new QuickAnswer(items.Count == 1 ? "Added to your list" : $"Added {items.Count} items", string.Join("\n", items) + $"\n({list.Count(x => !x.Done)} on the list)");
                }
            }
            case "todo-show":
            {
                lock (gate)
                {
                    var open = Todo().Where(x => !x.Done).ToList();
                    return open.Count == 0 ? new QuickAnswer("Your list is empty", "Say \"add milk to my list\".")
                        : new QuickAnswer($"Your list ({open.Count})", string.Join("\n", open.Select((x, i) => $"{i + 1}. {x.Text}")));
                }
            }
            case "todo-done":
            case "todo-remove":
            {
                lock (gate)
                {
                    var list = Todo(); var open = list.Where(x => !x.Done).ToList();
                    var hit = FindItem(text, open);
                    if (hit == null) return new QuickAnswer("I couldn't find that on your list", open.Count == 0 ? "The list is empty." : string.Join("\n", open.Select(x => "- " + x.Text)), false);
                    if (verb == "todo-done") hit.Done = true; else list.Remove(hit);
                    SaveJson(TodoFile, list);
                    return new QuickAnswer(verb == "todo-done" ? "Crossed off" : "Removed", hit.Text + $"\n({list.Count(x => !x.Done)} left)");
                }
            }
            case "todo-clear":
            {
                lock (gate)
                {
                    var list = Todo();
                    if (list.Count == 0) return new QuickAnswer("Your list is already empty", "");
                    SaveJson(TodoBackup, list); SaveJson(TodoFile, new List<TodoItem>());
                    return new QuickAnswer("List cleared", $"{list.Count} item{(list.Count == 1 ? "" : "s")} removed. Say \"restore my list\" to bring them back.");
                }
            }
            case "todo-restore":
            {
                lock (gate)
                {
                    var back = LoadJson<List<TodoItem>>(TodoBackup);
                    if (back.Count == 0) return new QuickAnswer("Nothing to restore", "", false);
                    var list = Todo(); foreach (var it in back) if (!list.Any(x => x.Text.Equals(it.Text, StringComparison.OrdinalIgnoreCase))) list.Add(it);
                    SaveJson(TodoFile, list); try { File.Delete(TodoBackup); } catch { }
                    return new QuickAnswer("List restored", $"{list.Count(x => !x.Done)} items on the list.");
                }
            }

            case "alarms-show":
            {
                lock (gate)
                {
                    var all = Alarms().OrderBy(x => x.Due).ToList();
                    if (all.Count == 0) return new QuickAnswer("Nothing is set", "No timers or reminders are running.");
                    return new QuickAnswer($"{all.Count} running", string.Join("\n", all.Select(x =>
                        (x.Kind == "timer" ? "Timer " + Span((int)Math.Max(0, (x.Due - now).TotalSeconds)) + " left" : "Reminder " + When(x.Due, now)) + (x.Text.Length > 0 ? "  -  " + x.Text : ""))));
                }
            }
            case "alarm-cancel":
            case "alarms-cancel-all":
            {
                lock (gate)
                {
                    var all = Alarms(); var mine = all.Where(x => x.Kind == a).OrderBy(x => x.Due).ToList();
                    if (mine.Count == 0) return new QuickAnswer($"No {a}s are set", "", false);
                    var gone = verb == "alarm-cancel" ? new List<Alarm> { mine[0] } : mine;
                    all.RemoveAll(x => gone.Contains(x)); SaveJson(AlarmFile, all);
                    return new QuickAnswer(gone.Count == 1 ? $"{(a == "timer" ? "Timer" : "Reminder")} cancelled" : $"{gone.Count} {a}s cancelled",
                        mine.Count > gone.Count ? $"{mine.Count - gone.Count} more {a}(s) still set. Say \"cancel all {a}s\" to stop them all." : "");
                }
            }
        }
        return new QuickAnswer("I didn't understand that", "", false);
    }

    static void AddAlarm(string kind, DateTime due, string text)
    {
        lock (gate)
        {
            var all = Alarms();
            all.Add(new Alarm { Id = Guid.NewGuid().ToString("N")[..8], Kind = kind, Due = due, Text = text, Created = DateTime.Now });
            SaveJson(AlarmFile, all);
        }
    }

    // "milk, eggs and bread" -> three items; a single phrase stays one item
    static List<string> SplitItems(string text)
    {
        text = text.Trim(' ', '.', ',');
        var parts = Regex.Split(text, @"\s*,\s*(?:and\s+)?|\s+and\s+", RegexOptions.IgnoreCase).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        if (parts.Count >= 2 && parts.All(x => x.Split(' ').Length <= 4)) return parts.Select(Cap).ToList();
        return text.Length == 0 ? new() : new List<string> { Cap(text) };
    }
    static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    static TodoItem? FindItem(string said, List<TodoItem> open)
    {
        string n = CommandMatcher.Normalize(said);
        if (n.Length == 0) return null;
        TodoItem? best = null; double bs = 0;
        foreach (var it in open)
        {
            string x = CommandMatcher.Normalize(it.Text);
            double s = x == n ? 1 : x.Contains(n) || n.Contains(x) ? 0.9 : CommandMatcher.Similarity(n, x);
            if (s > bs) { bs = s; best = it; }
        }
        return bs >= 0.6 ? best : null;
    }

    public static string Span(int secs)
    {
        if (secs >= 86400) return $"{secs / 86400} d {secs % 86400 / 3600} h";
        if (secs >= 3600) return $"{secs / 3600} h {secs % 3600 / 60} min" + (secs % 60 > 0 ? $" {secs % 60} s" : "");
        if (secs >= 60) return $"{secs / 60} min" + (secs % 60 > 0 ? $" {secs % 60} s" : "");
        return $"{secs} s";
    }

    public static string When(DateTime due, DateTime now)
    {
        string t = due.ToString("h:mm tt", Inv);
        if (due.Date == now.Date) return $"today at {t}  (in {Span((int)Math.Max(0, (due - now).TotalSeconds))})";
        if (due.Date == now.Date.AddDays(1)) return $"tomorrow at {t}";
        return due.ToString("ddd d MMM", Inv) + " at " + t;
    }
}
