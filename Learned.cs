using System.Text.Json;
using System.Text.RegularExpressions;

// What Roman has learned from using it, kept in %APPDATA%\Roman\learned.json (plain text; edit or delete it any time):
//  * Sentences the language model had to work out ("I want to play valorant", "it's too loud in here") are remembered once
//    they worked, so saying the same thing again is instant and doesn't use the model at all.
//  * How often each app is opened. An app you open often becomes a row in your command table (marked Auto), which also
//    helps Roman spell its name when it listens.
// Only harmless results are remembered (volume/music/Wi-Fi/Bluetooth, your own non-dangerous rows, installed apps).
// "Forget that" removes the last thing Roman learned or reused.
sealed class LearnedEntry
{
    public string Say { get; set; } = "";       // what was said, in simplified form
    public string Kind { get; set; } = "";      // Table | App | System
    public string Arg { get; set; } = "";       // the row phrase, the app's launch id, or the built-in action
    public int Uses { get; set; } = 1;
    public DateTime Last { get; set; } = DateTime.Now;
}

sealed class AppUse
{
    public string Launch { get; set; } = "";
    public int Uses { get; set; }
    public bool Promoted { get; set; }          // already added to the table
}

sealed class LearnedFile
{
    public List<LearnedEntry> Phrases { get; set; } = new();
    public Dictionary<string, AppUse> Apps { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

static class Learned
{
    public const int PromoteAfterUses = 3;      // opened this many times -> becomes a row in the table
    const int MaxPhrases = 400;
    static readonly object sync = new();
    static LearnedFile data = new();
    static LearnedEntry? last;                   // the entry most recently learned or reused ("forget that" removes it)
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    // ROMAN_LEARNED lets tests use a scratch file
    static string FilePath => Environment.GetEnvironmentVariable("ROMAN_LEARNED")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Roman", "learned.json");

    static readonly Regex SafeSystem = new(
        @"^(volume-set \d{1,3}|volume-by -?\d{1,3}|volume-up|volume-down|mute|unmute|media-(play|pause|next|previous)|wifi-(on|off)|bluetooth-(on|off)|bt-(connect|disconnect) .{2,80}|music-play .{2,100})$");

    public static void Load()
    {
        lock (sync)
        {
            try
            {
                if (File.Exists(FilePath))
                    data = JsonSerializer.Deserialize<LearnedFile>(File.ReadAllText(FilePath)) ?? new LearnedFile();
            }
            catch { data = new LearnedFile(); }
        }
    }

    static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(data, Json));
        }
        catch { }
    }

    // simplified form of a sentence: lowercase words only, small filler words dropped, numbers spelled out
    public static string Key(string said) => CommandMatcher.Normalize(said);

    static bool HasNumber(string key) =>
        Regex.IsMatch(key, @"\b(zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen|twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety|hundred|half|full|max)\b|\d");

    // Is this remembered answer still valid today (the row still exists, the app is still installed)?
    static bool StillValid(LearnedEntry e, IReadOnlyList<Cmd> table)
    {
        switch (e.Kind)
        {
            case "Table":
                var row = table.FirstOrDefault(c => c.Phrase.Trim().Equals(e.Arg, StringComparison.OrdinalIgnoreCase));
                return row != null && !IntentParser.IsDangerous(row);
            case "App": return AppIndex.Contains(e.Arg);
            case "System": return SafeSystem.IsMatch(e.Arg);
            case "Folder": return FolderIndex.Resolve(e.Arg) != null;   // Arg is the folder's NAME: which folder that is today is decided by the folder list
            default: return false;
        }
    }

    static IntentKind KindOf(string k) => k switch { "Table" => IntentKind.Table, "App" => IntentKind.App, "Folder" => IntentKind.Folder, _ => IntentKind.System };

    // Something you've said before and Roman worked out then. Sentences with a number in them only match exactly
    // ("volume 30" is not "volume 40"); others may differ by a slip of the speech recognizer.
    public static Intent? Lookup(string said, IReadOnlyList<Cmd> table)
    {
        string key = Key(said);
        if (key.Length < 3) return null;
        lock (sync)
        {
            LearnedEntry? best = null; double s1 = 0, s2 = 0;
            bool exactOnly = HasNumber(key);
            foreach (var e in data.Phrases)
            {
                double s = e.Say == key ? 1.0 : exactOnly || e.Say.Length < 8 || key.Length < 8 ? 0 : CommandMatcher.Similarity(key, e.Say);
                if (s > s1) { s2 = s1; s1 = s; best = e; } else if (s > s2) s2 = s;
            }
            if (best == null || s1 < 0.92 || (s1 < 0.999 && s1 - s2 < 0.03)) return null;
            if (!StillValid(best, table)) return null;
            best.Uses++; best.Last = DateTime.Now; last = best;
            Save();
            string arg = best.Arg;
            // a remembered folder request is the folder's name: the folder list picks the folder again, so what you have since
            // taught Roman about which "Documents" you mean applies to old sentences too
            if (best.Kind == "Folder") arg = FolderIndex.Resolve(best.Arg)?.Path ?? best.Arg;
            return new Intent(KindOf(best.Kind), arg, $"learned: '{best.Say}' ({best.Uses} uses)");
        }
    }

    // Remember what the language model decided, once it has actually worked.
    public static void Add(string said, Intent intent)
    {
        string kind = intent.Kind.ToString();
        if (intent.Kind is not (IntentKind.Table or IntentKind.App or IntentKind.System or IntentKind.Folder)) return;
        if (intent.Kind == IntentKind.System && !SafeSystem.IsMatch(intent.Arg)) return;
        if (intent.Kind == IntentKind.Folder)
        {
            string name = Path.GetFileName(intent.Arg.TrimEnd('\\'));   // remember the name, not the path
            if (name.Length < 3) return;
            intent = new Intent(IntentKind.Folder, name, intent.Why);
        }
        string key = Key(said);
        if (key.Length < 3) return;
        lock (sync)
        {
            var existing = data.Phrases.FirstOrDefault(e => e.Say == key);
            if (existing != null) { existing.Kind = kind; existing.Arg = intent.Arg; existing.Uses++; existing.Last = DateTime.Now; last = existing; }
            else
            {
                var e = new LearnedEntry { Say = key, Kind = kind, Arg = intent.Arg };
                data.Phrases.Add(e); last = e;
                if (data.Phrases.Count > MaxPhrases)
                    data.Phrases = data.Phrases.OrderByDescending(x => x.Last).Take(MaxPhrases).ToList();
            }
            Save();
        }
    }

    // "forget that": drop the last remembered sentence. Returns what was dropped, or null.
    public static string? ForgetLast()
    {
        lock (sync)
        {
            if (last == null) return null;
            data.Phrases.Remove(last);
            string said = last.Say; last = null;
            Save();
            return said;
        }
    }

    public static void ClearLast() { lock (sync) last = null; }

    // An app was opened. After PromoteAfterUses times (and not yet in the table) tells the caller to add a row.
    public static bool NoteAppUse(string name, string launch)
    {
        lock (sync)
        {
            if (!data.Apps.TryGetValue(name, out var use)) data.Apps[name] = use = new AppUse { Launch = launch };
            use.Launch = launch; use.Uses++;
            bool promote = use.Uses >= PromoteAfterUses && !use.Promoted;
            if (promote) use.Promoted = true;
            Save();
            return promote;
        }
    }

    public static int PhraseCount { get { lock (sync) return data.Phrases.Count; } }
}
