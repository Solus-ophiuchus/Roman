using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

// Two ways to do several things with one sentence:
//   * a chain, said in one breath:   "open Spotify, then set the volume to 30, then connect the Onyx"
//   * a routine you teach once:      "remember this as study mode: open Notion, set volume to 20 and connect the earbuds"
//     and run by name afterwards:    "study mode"   - "I'm done" puts back what it changed (volume, mute, Wi-Fi/Bluetooth, the devices it
//     connected, the music it started) and closes the windows it opened (politely: a window with unsaved work asks you first).
// Each step is an ordinary sentence that goes through the same understanding as anything else you say, so a routine keeps working when
// you add apps or rename things. Steps that lock, sleep or kill programs are never part of a chain or a routine.

static class Chain
{
    static readonly RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    // a piece of a chain has to start like a command ("open", "set", "volume", "connect"...)
    static readonly Regex Verb = new(@"^(?:please\s+)?(?:open|launch|start|run|play|pause|resume|stop|set|turn|switch|connect|disconnect|reconnect|mute|unmute|volume|lower|raise|increase|decrease|louder|quieter|minimi[sz]e|maximi[sz]e|restore|snap|move|show|go|close|cancel|clear|put|bring|pull|fire|hide|next|previous|skip|copy|fix|summari[sz]e|explain|rewrite|jump|focus|use|make|get|timer|read|empty|delete|remove|send)\b", Ci);

    // sentences that carry free text (the text may contain "and" or "then"): never split
    static readonly Regex FreeText = new(@"^(?:please\s+)?(?:(?:can|could|would|will)\s+you\s+)?(?:search|google|look\s+up|note|remember|remind|reminder|add|write|jot|translate|reply|type|dictate|answer|what|how|who|why|when|where|take\s+a\s+note|make\s+a\s+note|save|record|teach|learn|create|define|tell|call)\b", Ci);

    static readonly Regex Sep = new(@"\s*[,;]?\s*\b(?:and\s+then|then|after\s+that|afterwards|and\s+also|and)\b\s*[,;]?\s*|\s*[,;]\s*", Ci);

    // The pieces of a sentence that asks for several things ("open X, then set Y, then connect Z"), or null when it is one request.
    public static List<string>? Split(string said)
    {
        string s = said.Replace('’', '\'').Trim().TrimEnd('.', '!', '?', ' ');
        if (s.Length < 7 || s.Split(' ').Length > 40) return null;
        if (FreeText.IsMatch(s) || IntentParser.MusicRequest(said) != null) return null;
        var parts = Sep.Split(s).Select(p => p.Trim(' ', ',', ';', '.')).Where(p => p.Length > 0).ToList();
        if (parts.Count < 2) return null;
        // a piece that does not start like a command ("open task and manager": "manager") belongs to the one before it
        var groups = new List<string>();
        foreach (var p in parts)
        {
            if (groups.Count == 0 || Verb.IsMatch(p) || NumberAlone(p)) groups.Add(p);
            else groups[^1] += " and " + p;
        }
        return groups.Count >= 2 && groups.All(g => g.Length >= 3) ? groups : null;
    }

    static bool NumberAlone(string p) => false;

    // is this resolved piece allowed inside a chain or routine? (never: lock / sleep / kill rows, "forget that", the question on the screen,
    // or the text you have selected - those need you to be looking at the thing, not a script)
    public static bool Allowed(Intent i, IReadOnlyList<Cmd> table)
    {
        if (i.Kind is IntentKind.None or IntentKind.Cancel or IntentKind.Forget or IntentKind.Chain or IntentKind.Selection or IntentKind.Screen or IntentKind.Install or IntentKind.Ask) return false;
        if (i.Kind == IntentKind.Table)
        {
            var row = table.FirstOrDefault(c => c.Phrase.Trim().Equals(i.Arg, StringComparison.OrdinalIgnoreCase));
            if (row == null || IntentParser.IsDangerous(row)) return false;
        }
        return true;
    }
}

sealed class RoutineDef
{
    public string Name { get; set; } = "";
    public List<string> Steps { get; set; } = new();     // sentences, as they were said
    public DateTime Created { get; set; } = DateTime.Now;
    public int Runs { get; set; }
}

// What a running routine changed, so that "I'm done" can put it back
sealed class RoutineRun
{
    public string Name = "";
    public DateTime Started = DateTime.Now;
    public float? Volume; public bool? Muted;
    public bool? WifiWasOn, BluetoothWasOn;
    public readonly List<string> Connected = new(), Disconnected = new();
    public bool StartedMusic;
    public List<(IntPtr Hwnd, string Title, uint Pid)> NewWindows = new();
    public HashSet<IntPtr> WindowsBefore = new();   // the windows that were open when it started
    public bool WindowsKnown;                         // NewWindows has been worked out (a few seconds after the start)
}

static class Routines
{
    static readonly object gate = new();
    static readonly RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.Compiled;
    static string File_ => Path.Combine(Environment.GetEnvironmentVariable("ROMAN_PERSONAL_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Roman"), "routines.json");

    public static List<RoutineDef> All()
    {
        lock (gate)
        {
            try { return File.Exists(File_) ? JsonSerializer.Deserialize<List<RoutineDef>>(File.ReadAllText(File_)) ?? new() : new(); } catch { return new(); }
        }
    }

    static void Save(List<RoutineDef> all)
    {
        lock (gate)
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(File_)!); File.WriteAllText(File_, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true })); } catch { }
        }
    }

    public static void Upsert(RoutineDef def)
    {
        var all = All();
        all.RemoveAll(r => Same(r.Name, def.Name));
        all.Add(def);
        Save(all);
    }

    public static bool Remove(string name)
    {
        var all = All();
        int n = all.RemoveAll(r => Same(r.Name, name));
        if (n > 0) Save(all);
        return n > 0;
    }

    static string Key(string name) => CommandMatcher.Normalize(Regex.Replace(name.ToLowerInvariant(), @"\b(?:routine|macro)\b", " ")).Trim();
    static bool Same(string a, string b) => Key(a) == Key(b) || CommandMatcher.Similarity(Key(a), Key(b)) >= 0.9;

    // the routine you named ("study mode", "the gaming routine"), or null
    public static RoutineDef? Find(string spoken, List<RoutineDef>? all = null)
    {
        all ??= All();
        string k = Key(spoken);
        if (k.Length == 0) return null;
        RoutineDef? best = null; double bs = 0;
        foreach (var r in all)
        {
            string rk = Key(r.Name);
            double s = rk == k ? 1.0 : CommandMatcher.Similarity(rk, k);
            if (s > bs) { bs = s; best = r; }
        }
        return bs >= 0.86 ? best : null;
    }

    // the routine that is running right now ("I'm done" ends it); null when none
    public static RoutineRun? Active { get; set; }

    // ---------- understanding the sentence ----------

    // "remember this as study mode: ..." / "save that as a routine called study mode ..." / "create a routine called study mode: ..."
    static readonly Regex Teach = new(
        @"^\W*(?:please\s+)?(?:(?:remember|save|store|teach|learn|record|define|make|create|add)\s+(?:this|that)\s+as\s+(?:(?:a|an|the|new)\s+)*(?:(?:routine|macro)\s+)?(?:(?:called|named)\s+)?" +
        @"|(?:create|make|teach|learn|define|record|set\s+up|add|save)\s+(?:(?:a|an|the|new)\s+)*(?:routine|macro)\s+(?:(?:called|named)\s+)?)(?<rest>.+)$", Ci);
    static readonly Regex StepVerb = new(@"^(?:open|launch|start|run|play|pause|set|turn|switch|connect|disconnect|mute|unmute|volume|lower|raise|minimi[sz]e|maximi[sz]e|snap|move|show|go|close|put|bring|copy|search|remind|note|add|timer|next|previous|skip|hide|jump|focus|use|make|get)\b", Ci);
    static readonly Regex NotNames = new(@"^(?:open|launch|start|run|play|pause|set|turn|connect|disconnect|mute|unmute|volume|switch|close|remind|search)\b", Ci);
    static readonly Regex Done = new(@"^\W*(?:(?:i'?m|i\s+am|we'?re|we\s+are|im)\s+(?:all\s+)?(?:done|finished|through)(?:\s+(?:with|for\s+now|here|now|for\s+today))*(?:\s+(?<n>.+?))?|(?:all\s+)?done(?:\s+(?:with|for\s+now))?(?:\s+(?<n2>.+?))?|that'?s\s+(?:all|it|enough)\s+for\s+(?:now|today))\W*$", Ci);
    static readonly Regex EndNamed = new(@"^\W*(?:please\s+)?(?:end|stop|exit|finish|undo|leave|turn\s+off|disable|deactivate|cancel|quit|close)\s+(?:the\s+|my\s+)?(?<n>.+?)(?:\s+routine)?\W*$", Ci);
    static readonly Regex Run = new(@"^\W*(?:(?:hey\s+)?please\s+)?(?:(?:can|could|would|will)\s+you\s+)?(?:(?:start|run|activate|begin|launch|enable|turn\s+on|switch\s+(?:on|to)|go\s+(?:in)?to|enter|do|use|play|open|load|set\s+up|put\s+me\s+in)\s+)?(?:the\s+|my\s+)?(?<n>.+?)(?:\s+(?:routine|please|now))*\W*$", Ci);

    // The action for a sentence about routines, or null:
    //   teach|<name>|<steps>   teach-name|<name>   run|<name>   undo|<name or blank>   forget|<name>   list
    public static string? Parse(string raw)
    {
        raw = raw.Replace('’', '\'').Trim();
        Match m;
        if ((m = Teach.Match(raw)).Success)
        {
            string rest = m.Groups["rest"].Value.Trim();
            string name, steps = "";
            // "study mode: open notion, ..." / "study mode, open ..." / "study mode to open ..." / "study mode open ..."
            var sep = Regex.Match(rest, @"\s*[:;]\s*|\s*,\s*|\s+-\s+", RegexOptions.IgnoreCase);
            if (sep.Success && sep.Index > 0) { name = rest[..sep.Index]; steps = rest[(sep.Index + sep.Length)..]; }
            else
            {
                // no punctuation: the steps start at the first word that is a command ("... study mode open notion then set volume to 20")
                var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                int at = -1;
                for (int i = 1; i < words.Length; i++) if (StepVerb.IsMatch(string.Join(' ', words.Skip(i)))) { at = i; break; }
                if (at > 0) { name = string.Join(' ', words.Take(at)); steps = string.Join(' ', words.Skip(at)); }
                else
                {
                    var word = Regex.Match(rest, @"\s+(?:to|that|which|where|it should|should)\s+", RegexOptions.IgnoreCase);   // "study mode to open notion"
                    if (word.Success && word.Index > 0) { name = rest[..word.Index]; steps = rest[(word.Index + word.Length)..]; } else name = rest;
                }
            }
            name = Regex.Replace(name, @"\s+(?:to|that|which|where|should)$", "", RegexOptions.IgnoreCase);
            name = Regex.Replace(name.Trim(' ', '.', ',', '"', ':'), @"^(?:the|a|an|my|called|named)\s+", "", RegexOptions.IgnoreCase).Trim();
            name = Regex.Replace(name, @"\s+(?:routine|macro)$", "", RegexOptions.IgnoreCase).Trim();
            if (name.Length < 2 || name.Split(' ').Length > 4 || NotNames.IsMatch(name)) return null;
            steps = steps.Trim(' ', '.', ',');
            return steps.Length > 0 ? $"teach|{name}|{steps}" : $"teach-name|{name}|";
        }
        if (Regex.IsMatch(raw, @"^\W*(?:what|which|list|show)\s+(?:(?:are\s+)?(?:my\s+|the\s+)?)?(?:routines|macros)(?:\s+(?:do\s+i\s+have|are\s+there))?\W*$", Ci)) return "list||";
        if ((m = Regex.Match(raw, @"^\W*(?:please\s+)?(?:forget|delete|remove|drop)\s+(?:the\s+|my\s+)?(?:routine\s+)?(?<n>.+?)(?:\s+routine)?\W*$", Ci)).Success)
        {
            var r = Find(m.Groups["n"].Value);
            if (r != null) return "forget|" + r.Name + "|";
        }

        // "I'm done" / "done with study mode" / "end study mode"
        if ((m = Done.Match(raw)).Success)
        {
            string n = (m.Groups["n"].Success ? m.Groups["n"].Value : m.Groups["n2"].Value).Trim();
            if (n.Length == 0) return Active != null ? "undo|" + Active.Name + "|" : null;
            var r = Find(n);
            return r != null ? "undo|" + r.Name + "|" : null;
        }
        if ((m = EndNamed.Match(raw)).Success)
        {
            var r = Find(m.Groups["n"].Value);
            if (r != null && (Active != null && Same(Active.Name, r.Name))) return "undo|" + r.Name + "|";
            if (r != null && Regex.IsMatch(raw, @"\b(?:end|stop|exit|finish|undo|leave|quit)\b", Ci)) return "undo|" + r.Name + "|";
        }

        // "study mode" / "start study mode" / "run my gaming routine"
        var all = All();
        if (all.Count == 0) return null;
        if ((m = Run.Match(raw)).Success)
        {
            var r = Find(m.Groups["n"].Value, all);
            if (r != null) return "run|" + r.Name + "|";
        }
        return null;
    }

    // ---------- doing it ----------

    // Runs the steps of a routine. resolve: sentence -> what Roman would do; perform: do it. Returns the summary shown on screen.
    public static async Task<(bool Ok, string Title, string Body)> RunAsync(RoutineDef def, IReadOnlyList<Cmd> table, Func<string, Task<Resolved>> resolve, Func<Intent, Task<bool>> perform)
    {
        if (Active != null) await UndoAsync(perform, quiet: true);   // one routine at a time: finish the old one first
        var run = new RoutineRun { Name = def.Name };
        var before = WindowControl.TopWindows().Select(w => w.Hwnd).ToHashSet();
        run.WindowsBefore = before;
        var done = new List<string>(); var failed = new List<string>();
        foreach (var step in def.Steps)
        {
            var res = await resolve(step);
            var intent = res.Intent;
            if (!Chain.Allowed(intent, table) || intent.Kind == IntentKind.Routine) { failed.Add(step + (intent.Kind == IntentKind.None ? " (not understood)" : " (not allowed in a routine)")); continue; }
            await SnapshotAsync(run, intent);
            bool ok;
            try { ok = await perform(intent); } catch (Exception ex) { ok = false; Log.Write("        routine step failed: " + ex.Message); }
            (ok ? done : failed).Add(step);
            if (ok && intent.Kind is IntentKind.App or IntentKind.Table or IntentKind.Folder or IntentKind.Window) await Task.Delay(1200);   // let the window appear before the next step
        }
        Active = run;
        lock (gate) { var all = All(); var d = all.FirstOrDefault(r => Same(r.Name, def.Name)); if (d != null) { d.Runs++; Save(all); } }
        // programs take a while to show their window: look again a few seconds later, so that "I'm done" knows which ones were opened by this routine
        _ = Task.Run(async () =>
        {
            await Task.Delay(7000);
            try { if (!run.WindowsKnown) { run.NewWindows = WindowControl.TopWindows().Where(w => !before.Contains(w.Hwnd)).Select(w => (w.Hwnd, w.Title, w.Pid)).ToList(); run.WindowsKnown = true; } } catch { }
        });
        string body = string.Join("\n", done.Select(s => "✓ " + s).Concat(failed.Select(s => "✗ " + s))) + "\n\nSay \"I'm done\" when you are finished.";
        return (failed.Count == 0, (char.ToUpperInvariant(def.Name[0]) + def.Name[1..]) + " is on", body);
    }

    static async Task SnapshotAsync(RoutineRun run, Intent i)
    {
        try
        {
            if (i.Kind == IntentKind.Window || i.Kind == IntentKind.App) return;
            if (i.Kind != IntentKind.System) return;
            string a = i.Arg, verb = a.Split(' ')[0];
            switch (verb)
            {
                case "volume-set": case "volume-by": case "volume-up": case "volume-down":
                    run.Volume ??= SystemControl.GetVolume(); run.Muted ??= SystemControl.GetMute(); break;
                case "mute": case "unmute": case "mute-toggle": run.Muted ??= SystemControl.GetMute(); break;
                case "wifi-on": case "wifi-off": run.WifiWasOn ??= await SystemControl.IsRadioOnAsync(Windows.Devices.Radios.RadioKind.WiFi); break;
                case "bluetooth-on": case "bluetooth-off": run.BluetoothWasOn ??= await SystemControl.IsRadioOnAsync(Windows.Devices.Radios.RadioKind.Bluetooth); break;
                case "bt-connect":
                {
                    string name = a[(a.IndexOf(' ') + 1)..]; var d = BluetoothDevices.ByName(name);
                    if (d != null && !d.Connected) run.Connected.Add(d.Name);
                    break;
                }
                case "bt-disconnect":
                {
                    string name = a[(a.IndexOf(' ') + 1)..]; var d = BluetoothDevices.ByName(name);
                    if (d != null && d.Connected) run.Disconnected.Add(d.Name);
                    break;
                }
                case "media-play": case "music-play": run.StartedMusic = true; break;
            }
        }
        catch (Exception ex) { Log.Write("        routine: couldn't note the old state: " + ex.Message); }
    }

    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    // Puts back what the routine changed. Windows get a polite close request (WM_CLOSE): one with unsaved work asks you first.
    public static async Task<(bool Ok, string Title, string Body)> UndoAsync(Func<Intent, Task<bool>> perform, bool quiet = false)
    {
        var run = Active;
        if (run == null) return (false, "No routine is running", "Nothing to undo.");
        Active = null;
        var notes = new List<string>();
        if (!run.WindowsKnown)   // asked to finish before the programs had shown their windows: look now
        {
            try { run.NewWindows = WindowControl.TopWindows().Where(w => !run.WindowsBefore.Contains(w.Hwnd)).Select(w => (w.Hwnd, w.Title, w.Pid)).ToList(); run.WindowsKnown = true; } catch { }
        }
        try
        {
            foreach (var (hwnd, title, pid) in run.NewWindows)
            {
                if (!IsWindow(hwnd)) continue;
                GetWindowThreadProcessId(hwnd, out uint now);
                if (now != pid || !WindowControl.TopWindows().Any(w => w.Hwnd == hwnd)) continue;
                PostMessage(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                notes.Add("closed " + (title.Length > 40 ? title[..40] + "..." : title));
            }
            if (run.StartedMusic) { await perform(new Intent(IntentKind.System, "media-pause")); notes.Add("paused the music"); }
            foreach (var d in run.Connected) { try { await perform(new Intent(IntentKind.System, "bt-disconnect " + d)); notes.Add("disconnected " + d); } catch { notes.Add("couldn't disconnect " + d); } }
            foreach (var d in run.Disconnected) { try { await perform(new Intent(IntentKind.System, "bt-connect " + d)); notes.Add("reconnected " + d); } catch { notes.Add("couldn't reconnect " + d); } }
            if (run.WifiWasOn is bool w) { await perform(new Intent(IntentKind.System, w ? "wifi-on" : "wifi-off")); notes.Add("Wi-Fi back " + (w ? "on" : "off")); }
            if (run.BluetoothWasOn is bool b) { await perform(new Intent(IntentKind.System, b ? "bluetooth-on" : "bluetooth-off")); notes.Add("Bluetooth back " + (b ? "on" : "off")); }
            if (run.Volume is float v) { SystemControl.SetVolume(v); notes.Add($"volume back to {Math.Round(v * 100)}%"); }
            if (run.Muted is bool mu) { SystemControl.SetMute(mu); if (mu) notes.Add("muted again"); }
        }
        catch (Exception ex) { notes.Add("(something couldn't be undone: " + ex.Message + ")"); }
        Log.Write($"        routine ended: {notes.Count} thing(s) put back");
        string name = char.ToUpperInvariant(run.Name[0]) + run.Name[1..];
        return (true, name + " is over", notes.Count == 0 ? "Nothing needed putting back." : string.Join("\n", notes));
    }
}
