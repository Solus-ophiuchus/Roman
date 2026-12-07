using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// "Open documents": every folder on the fixed drives is listed once (in the background, cheapest way possible), so a spoken folder
// name is looked up here instead of asking the language model. When several folders share the name (C:\Users\you\Documents and
// OneDrive\Documents), the one you actually use wins:
//   * the folder Windows itself calls Documents / Downloads / Desktop / Pictures / Music / Videos,
//   * folders you open in File Explorer (Roman notices which ones you stay in) and folders in your Windows "Recent" list,
//   * the choice you make after Roman opened the wrong one: if you open the other one yourself within two minutes, Roman prefers
//     that one from then on (%APPDATA%\Roman\folderuse.json, plain text - edit or delete it any time).
// Nothing is sent anywhere; the list lives in %APPDATA%\Roman\folders.idx.gz.

sealed record FolderHit(string Path, string Name, double Score, int Candidates, double Margin, bool Confirmed);

static class FolderIndex
{
    public static bool Enabled = true;
    public static Func<bool> Busy = () => false;   // true while a game or video is full screen: the listing waits

    // ---------- the list ----------
    sealed class Snapshot
    {
        public string[] Paths = Array.Empty<string>();
        public Dictionary<string, List<int>> ByKey = new();
        public string[] Keys = Array.Empty<string>();
        public DateTime BuiltAt;
    }
    static volatile Snapshot snap = new();

    public static int Count => snap.Paths.Length;
    public static DateTime BuiltAt => snap.BuiltAt;
    public static bool Ready => snap.Paths.Length > 0;
    public static bool Crawling { get; private set; }
    public static TimeSpan RefreshEvery = TimeSpan.FromHours(6);

    // %APPDATA%\Roman, or the folder in ROMAN_FOLDERS_DIR (tests)
    static string Dir => Environment.GetEnvironmentVariable("ROMAN_FOLDERS_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Roman");
    static string IndexFile => Path.Combine(Dir, "folders.idx.gz");
    static string UseFile => Path.Combine(Dir, "folderuse.json");

    // ---------- what the user does ----------
    sealed class Use { public int Visits { get; set; } public DateTime Last { get; set; } }
    sealed class UseData
    {
        public Dictionary<string, Use> Visits { get; set; } = new(StringComparer.OrdinalIgnoreCase);                   // folders you were seen in
        public Dictionary<string, Dictionary<string, double>> Prefer { get; set; } = new();                             // folder name -> folder -> how much you want it
    }
    static UseData use = new();
    static Dictionary<string, int> recentSeed = new(StringComparer.OrdinalIgnoreCase);   // folders behind your Windows "Recent" list
    static readonly object sync = new();
    static System.Threading.Timer? saveTimer;
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    // Windows' own Documents, Downloads, ... (they may be redirected to OneDrive); looked up the first time it is needed
    static Dictionary<string, string>? knownFolders;
    static Dictionary<string, string> Known => knownFolders ??= KnownFolders();

    [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, [MarshalAs(UnmanagedType.LPWStr)] out string path);

    static Dictionary<string, string> KnownFolders()
    {
        var d = new Dictionary<string, string>();
        void Add(string path) { if (!string.IsNullOrEmpty(path)) d[Key(Path.GetFileName(path.TrimEnd('\\')))] = path.TrimEnd('\\'); }
        try
        {
            Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
            if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out string downloads) == 0) Add(downloads);
        }
        catch { }
        return d;
    }

    // ---------- names ----------
    static readonly Dictionary<string, string> NumberWords = new()
    {
        ["zero"] = "0", ["one"] = "1", ["two"] = "2", ["three"] = "3", ["four"] = "4", ["five"] = "5", ["six"] = "6", ["seven"] = "7", ["eight"] = "8",
        ["nine"] = "9", ["ten"] = "10", ["eleven"] = "11", ["twelve"] = "12", ["thirteen"] = "13", ["fourteen"] = "14", ["fifteen"] = "15",
        ["sixteen"] = "16", ["seventeen"] = "17", ["eighteen"] = "18", ["nineteen"] = "19", ["twenty"] = "20",
    };
    static readonly HashSet<string> Small = new() { "the", "a", "an", "my", "folder", "folders", "directory", "please" };

    // Name of a folder, or what was said, in a form that can be compared: "Claude-Code" ~ "claude code" ~ "Claude Code folder"
    public static string Key(string s)
    {
        string Build(bool dropSmall)
        {
            var sb = new StringBuilder();
            foreach (var t in Regex.Split(s.ToLowerInvariant(), @"[^\p{L}\p{N}]+"))
            {
                if (t.Length == 0 || (dropSmall && Small.Contains(t))) continue;
                sb.Append(NumberWords.TryGetValue(t, out var digit) ? digit : t);
            }
            return sb.ToString();
        }
        string k = Build(true);
        return k.Length > 0 ? k : Build(false);   // a folder really called "Folder" or "My"
    }

    // things people say that are never a folder name
    static readonly HashSet<string> NotAName = new()
        { "it", "this", "that", "here", "there", "something", "anything", "everything", "stuff", "file", "files", "computer", "pc", "window", "windows", "one", "some", "up", "app" };

    // ---------- loading and saving ----------
    public static void Load()
    {
        try
        {
            if (File.Exists(IndexFile))
            {
                using var gz = new GZipStream(File.OpenRead(IndexFile), CompressionMode.Decompress);
                using var rd = new StreamReader(gz, Encoding.UTF8);
                string head = rd.ReadLine() ?? "";
                var paths = new List<string>(100_000);
                for (string? line; (line = rd.ReadLine()) != null;) if (line.Length > 2) paths.Add(line);
                var built = DateTime.TryParse(head, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t : File.GetLastWriteTime(IndexFile);
                Publish(paths, built);
            }
        }
        catch { }
        lock (sync)
        {
            try { if (File.Exists(UseFile)) use = JsonSerializer.Deserialize<UseData>(File.ReadAllText(UseFile)) ?? new UseData(); }
            catch { use = new UseData(); }
        }
    }

    static void SaveIndex(List<string> paths, DateTime built)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            string tmp = IndexFile + ".tmp";
            using (var gz = new GZipStream(File.Create(tmp), CompressionLevel.Fastest))
            using (var wr = new StreamWriter(gz, new UTF8Encoding(false)))
            {
                wr.WriteLine(built.ToString("o"));
                foreach (var p in paths) wr.WriteLine(p);
            }
            File.Move(tmp, IndexFile, true);
        }
        catch { }
    }

    // saved a few seconds after the last change
    static void SaveUseSoon()
    {
        lock (sync)
        {
            saveTimer?.Dispose();
            saveTimer = new System.Threading.Timer(_ =>
            {
                try
                {
                    string json; lock (sync) json = JsonSerializer.Serialize(use, Json);
                    Directory.CreateDirectory(Dir);
                    File.WriteAllText(UseFile, json);
                }
                catch { }
            }, null, 4000, Timeout.Infinite);
        }
    }

    static void Publish(List<string> paths, DateTime built)
    {
        var byKey = new Dictionary<string, List<int>>(paths.Count / 2);
        var arr = paths.ToArray();
        for (int i = 0; i < arr.Length; i++)
        {
            string k = Key(Path.GetFileName(arr[i]));
            if (k.Length == 0) continue;
            if (!byKey.TryGetValue(k, out var list)) byKey[k] = list = new List<int>(1);
            list.Add(i);
        }
        snap = new Snapshot { Paths = arr, ByKey = byKey, Keys = byKey.Keys.ToArray(), BuiltAt = built };
    }

    // For tests: use this list of folders instead of listing the disks.
    public static void SetForTest(IEnumerable<string> paths, Dictionary<string, string>? windowsFolders = null)
    {
        Publish(paths.ToList(), DateTime.Now);
        knownFolders = windowsFolders != null ? windowsFolders.ToDictionary(kv => Key(kv.Key), kv => kv.Value) : new();
        lock (sync) { use = new UseData(); recentSeed = new(StringComparer.OrdinalIgnoreCase); }
    }

    // ---------- listing the disks ----------
    const int MaxFolders = 600_000, MaxDepth = 12;
    static readonly TimeSpan MaxTime = TimeSpan.FromMinutes(8);

    // names skipped wherever they appear (tools' caches, source-control internals) ...
    static readonly HashSet<string> SkipAnywhere = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", ".svn", ".hg", "__pycache__", ".venv", "venv", "site-packages", "dist-packages", ".nuget", ".gradle", ".cache",
        ".vscode", ".vs", ".idea", ".docker", ".npm", ".cargo", ".rustup", ".m2", ".tox", ".mypy_cache", ".pytest_cache", "$recycle.bin",
        "system volume information", "winsxs", "msocache", "config.msi",
    };
    // ... and these only directly under a drive (Windows, Program Files, ...)
    static readonly HashSet<string> SkipAtRoot = new(StringComparer.OrdinalIgnoreCase)
        { "windows", "program files", "program files (x86)", "programdata", "recovery", "perflogs", "windows.old", "$windows.~bt", "$windows.~ws", "$sysreset", "boot" };

    static readonly HashSet<string> ListedAtTheTop = new(StringComparer.OrdinalIgnoreCase)
        { "windows", "program files", "program files (x86)" };

    static IEnumerable<string> Roots()
    {
        var forced = Environment.GetEnvironmentVariable("ROMAN_FOLDER_ROOTS");
        if (!string.IsNullOrEmpty(forced)) { foreach (var r in forced.Split(';', StringSplitOptions.RemoveEmptyEntries)) yield return r; yield break; }
        // your own folders first, so "open documents" works within seconds of the very first start
        yield return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var d in DriveInfo.GetDrives())
        {
            bool ok = false;
            try { ok = d.DriveType == DriveType.Fixed && d.IsReady; } catch { }
            if (ok) yield return d.RootDirectory.FullName;
        }
    }

    // Lists the folders (in the background, at low priority) and replaces the list when done. Does nothing if the list is fresh.
    public static Task RefreshAsync(bool force = false)
    {
        if (!Enabled || Crawling) return Task.CompletedTask;
        if (!force && Ready && DateTime.Now - BuiltAt < RefreshEvery) return Task.CompletedTask;
        Crawling = true;
        var done = new TaskCompletionSource();
        var worker = new Thread(() =>
        {
            try { Crawl(); }
            catch (Exception ex) { Log.Write("        folder index: listing failed: " + ex.Message); }
            finally { Crawling = false; done.TrySetResult(); }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "folder index" };
        worker.SetApartmentState(ApartmentState.STA);   // for reading the Recent list through Windows' shortcut object
        worker.Start();
        return done.Task;
    }

    static void Crawl()
    {
        var sw = Stopwatch.StartNew();
        var found = new List<string>(150_000);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true, RecurseSubdirectories = false, ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        };
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        int n = 0, rootIndex = 0;
        foreach (var root in Roots())
        {
            bool firstRoot = rootIndex++ == 0;
            if (!Directory.Exists(root)) continue;
            bool isProfile = root.TrimEnd('\\').Equals(profile.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            var stack = new Stack<(string Dir, int Depth)>();
            stack.Push((root, 0));
            while (stack.Count > 0 && found.Count < MaxFolders && sw.Elapsed < MaxTime)
            {
                var (dir, depth) = stack.Pop();
                IEnumerable<string> subs;
                try { subs = Directory.EnumerateDirectories(dir, "*", opts); } catch { continue; }
                // (depth counted from the drive for the profile too, so the AppData rule below sees "C:\Users\name\AppData")
                int baseDepth = isProfile ? profile.TrimEnd('\\').Split('\\').Length - 1 : 0;
                int level = baseDepth + depth + 1;
                try
                {
                    foreach (var sub in subs)
                    {
                        string leaf = Path.GetFileName(sub);
                        if (leaf.Length == 0 || SkipAnywhere.Contains(leaf)) continue;
                        // Windows, Program Files...: the folder itself can be opened by name, but not the thousands inside it
                        if (level == 1 && SkipAtRoot.Contains(leaf))
                        {
                            if (ListedAtTheTop.Contains(leaf) && seen.Add(sub)) found.Add(sub);
                            continue;
                        }
                        if (level == 3 && leaf.Equals("AppData", StringComparison.OrdinalIgnoreCase)) continue;   // handled below
                        if (!seen.Add(sub)) continue;                                                              // (the profile is also under C:\)
                        found.Add(sub);
                        if (depth + 1 < MaxDepth) stack.Push((sub, depth + 1));
                    }
                }
                catch { }
                if (++n % 400 == 0)
                {
                    Thread.Sleep(1);                                    // stay out of the way
                    while (Busy() && sw.Elapsed < MaxTime) Thread.Sleep(20000);   // a game or video is full screen: wait for it to end
                }
            }
            // hidden by Windows, so not listed above, but people do say "open AppData" and "open ProgramData": just these, not what is inside
            void AddTop(string p) { if (Directory.Exists(p) && seen.Add(p)) found.Add(p); }
            if (isProfile)
            {
                string appData = Path.Combine(root, "AppData");
                AddTop(appData);
                foreach (var inner in new[] { "Local", "Roaming", "LocalLow" }) AddTop(Path.Combine(appData, inner));
            }
            else if (root.Length <= 3) AddTop(Path.Combine(root, "ProgramData"));
            if (firstRoot && found.Count > 0 && !Ready) Publish(found, DateTime.Now);   // your own folders are usable straight away
        }
        Publish(found, DateTime.Now);
        SaveIndex(found, DateTime.Now);
        try { SeedFromRecent(); } catch (Exception ex) { Log.Write("        folder index: couldn't read the Recent list: " + ex.Message); }
        Log.Write($"        folder index: {found.Count:N0} folders listed in {sw.Elapsed.TotalSeconds:0.0} s");
    }

    // The folders behind the files and folders Windows lists as "Recent": a first idea of where you work, before Roman has watched anything.
    static void SeedFromRecent()
    {
        string recent = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
        if (string.IsNullOrEmpty(recent) || !Directory.Exists(recent)) return;
        var type = Type.GetTypeFromProgID("WScript.Shell");
        if (type == null) return;
        dynamic shell = Activator.CreateInstance(type)!;
        var seed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var files = new DirectoryInfo(recent).GetFiles("*.lnk").OrderByDescending(f => f.LastWriteTime).Take(300);
        foreach (var f in files)
        {
            try
            {
                string target = shell.CreateShortcut(f.FullName).TargetPath;
                if (string.IsNullOrEmpty(target)) continue;
                string folder = Directory.Exists(target) ? target : (Path.GetDirectoryName(target) ?? "");
                if (folder.Length > 3 && Directory.Exists(folder)) seed[folder.TrimEnd('\\')] = seed.GetValueOrDefault(folder.TrimEnd('\\')) + 1;
            }
            catch { }
        }
        lock (sync) recentSeed = seed;
    }

    // ---------- asking ----------
    static int Depth(string path) => path.Count(c => c == '\\');

    // "documents", "the documents folder", "reports in documents", "downloads on the d drive"
    public static FolderHit? Resolve(string spoken)
    {
        var all = Candidates(spoken, 1);
        return all.Count == 0 ? null : all[0];
    }

    public static List<FolderHit> Candidates(string spoken, int max = 5)
    {
        var result = new List<FolderHit>();
        if (!Enabled) return result;
        var s = snap;
        if (s.Paths.Length == 0) return result;

        string whole = Key(spoken);
        if (whole.Length < 3 || NotAName.Contains(whole)) return result;

        string nameKey = whole; string? hint = null;
        var found = Find(s, nameKey);
        if (found.Count == 0)
        {
            // "<name> in <where>"
            var m = Regex.Match(spoken.Trim(), @"^(?<n>.+?)\s+(?:in|inside|under|within|on)\s+(?:the\s+|my\s+)?(?<h>.+)$", RegexOptions.IgnoreCase);
            if (!m.Success) return result;
            nameKey = Key(m.Groups["n"].Value); hint = m.Groups["h"].Value.Trim();
            if (nameKey.Length < 3 || NotAName.Contains(nameKey)) return result;
            found = Find(s, nameKey);
        }
        if (found.Count == 0) return result;
        if (hint != null) found = found.Where(f => HintMatches(s.Paths[f.Index], hint)).ToList();
        if (found.Count == 0) return result;

        var scored = new List<(int Index, double Score, bool Confirmed)>();
        foreach (var (idx, sim) in found)
        {
            var (score, confirmed) = ScorePath(s.Paths[idx], sim);
            scored.Add((idx, score, confirmed));
        }
        scored.Sort((a, b) => b.Score.CompareTo(a.Score));
        double margin = scored.Count > 1 ? scored[0].Score - scored[1].Score : 99;
        foreach (var c in scored.Take(max))
            result.Add(new FolderHit(s.Paths[c.Index], Path.GetFileName(s.Paths[c.Index]), c.Score, scored.Count, c == scored[0] ? margin : 0, c.Confirmed));
        return result;
    }

    // "open documents on the d drive" when there is no Documents on D: the language model only names "documents", so the place it
    // dropped must not turn into a different folder. True when the sentence names a place (a drive, or a folder that exists)
    // and no folder with this name is there.
    public static bool PlaceAskedButNotFound(string said, string name)
    {
        var m = Regex.Match(said, @"\b(?:in|inside|under|within|on)\s+(?:the\s+|my\s+)?(?<h>[\p{L}\p{N}\s]+?)\W*$", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        string hint = Regex.Replace(m.Groups["h"].Value, @"\s+(folder|directory)$", "", RegexOptions.IgnoreCase).Trim();
        var s = snap;
        bool isDrive = Regex.IsMatch(hint, @"^(?:the\s+)?[a-z]\s*drive$|^drive\s+[a-z]$", RegexOptions.IgnoreCase);
        if (!isDrive && !s.ByKey.ContainsKey(Key(hint))) return false;   // "in a hurry" is not a place
        var found = Find(s, Key(name));
        return found.Count > 0 && !found.Any(f => HintMatches(s.Paths[f.Index], hint));
    }

    // (index, how well the name matches) of the folders called this, or something very close to it
    static List<(int Index, double Sim)> Find(Snapshot s, string key)
    {
        var list = new List<(int, double)>();
        if (s.ByKey.TryGetValue(key, out var exact)) { foreach (var i in exact) list.Add((i, 1.0)); return list; }
        if (key.Length < 5) return list;   // short names must match exactly: "door" must not become "doors"
        double best = 0; var close = new List<(string Key, double Sim)>();
        foreach (var k in s.Keys)
        {
            if (Math.Abs(k.Length - key.Length) > 3) continue;
            double sim = CommandMatcher.Similarity(key, k);
            if (sim < 0.88) continue;
            close.Add((k, sim)); if (sim > best) best = sim;
        }
        foreach (var (k, sim) in close)
            if (sim >= best - 0.03) foreach (var i in s.ByKey[k]) list.Add((i, sim));
        return list;
    }

    static bool HintMatches(string path, string hint)
    {
        var drive = Regex.Match(hint.Trim(), @"^(?:the\s+)?([a-z])(?:\s*drive)?$", RegexOptions.IgnoreCase);
        if (drive.Success && path.Length > 1 && char.ToLowerInvariant(path[0]) == char.ToLowerInvariant(drive.Groups[1].Value[0]) && path[1] == ':') return true;
        string hk = Key(hint);
        if (hk.Length < 2) return false;
        var parts = path.Split('\\');
        for (int i = 0; i < parts.Length - 1; i++)   // every folder above the one asked for
        {
            string pk = Key(parts[i]);
            if (pk.Length == 0) continue;
            if (pk == hk || CommandMatcher.Similarity(pk, hk) >= 0.82 || (hk.Length >= 4 && pk.Contains(hk))) return true;
        }
        return false;
    }

    // How much does this folder deserve to be "the" one? Name match first, then what you use, then where Windows keeps things.
    static (double Score, bool Confirmed) ScorePath(string path, double sim)
    {
        string leafKey = Key(Path.GetFileName(path));
        double score = sim * 20;
        bool confirmed = false;
        lock (sync)
        {
            if (use.Prefer.TryGetValue(leafKey, out var pref) && pref.TryGetValue(path, out double p)) { score += p * 10; confirmed = p >= 2; }
            if (use.Visits.TryGetValue(path, out var u))
            {
                double age = Math.Max(0, (DateTime.Now - u.Last).TotalDays);
                score += Math.Log2(1 + u.Visits * Math.Pow(0.5, age / 45)) * 3;   // used often, and lately
            }
            if (recentSeed.TryGetValue(path, out int seeded)) score += Math.Log2(1 + seeded) * 1.5;
        }
        if (Known.TryGetValue(leafKey, out var kp) && kp.Equals(path, StringComparison.OrdinalIgnoreCase)) score += 15;   // Windows' own Documents, Downloads...
        score += Math.Max(0, 7 - Depth(path)) * 0.8;                                                                       // nearer the top of the drive
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 3 && path.StartsWith(profile, StringComparison.OrdinalIgnoreCase)) score += 3;               // yours, not a program's
        try { if ((DateTime.Now - Directory.GetLastWriteTime(path)).TotalDays < 30) score += 2; } catch { }
        return (score, confirmed);
    }

    // ---------- learning ----------
    sealed record Pending(string Key, string Path, DateTime At);
    static Pending? pending;

    // How many folders carry this folder's name
    public static int SameNameCount(string path) =>
        snap.ByKey.TryGetValue(Key(Path.GetFileName(path.TrimEnd('\\'))), out var l) ? l.Count : 1;

    // Roman opened this folder because you asked for it by name.
    public static void NoteOpenedByVoice(string path)
    {
        path = path.TrimEnd('\\');
        lock (sync)
        {
            AddVisit(path, 1);
            pending = new Pending(Key(Path.GetFileName(path)), path, DateTime.Now);
        }
        SaveUseSoon();
    }

    // You were seen in this folder in File Explorer (and stayed a few seconds). If it is the folder you meant when Roman opened
    // another one with the same name a moment ago, Roman remembers that.
    // Returns a sentence for the log when it learned a preference.
    public static string? NoteVisit(string path)
    {
        path = path.TrimEnd('\\');
        if (path.Length < 3) return null;
        string? learned = null;
        lock (sync)
        {
            var p = pending;
            if (p != null && DateTime.Now - p.At < TimeSpan.FromSeconds(8) && path.Equals(p.Path, StringComparison.OrdinalIgnoreCase))
                return null;   // that is the window Roman just opened
            AddVisit(path, 1);
            if (p != null && DateTime.Now - p.At < TimeSpan.FromMinutes(2) && !path.Equals(p.Path, StringComparison.OrdinalIgnoreCase) &&
                CommandMatcher.Similarity(Key(Path.GetFileName(path)), p.Key) >= 0.85)
            {
                Prefer(p.Key, path, p.Path);
                pending = null;
                learned = $"you opened {path} yourself after Roman opened {p.Path}: preferring it for '{p.Key}' from now on";
            }
        }
        AddToIndex(path);   // a folder made since the last listing
        SaveUseSoon();
        return learned;
    }

    // Call now and then: when you let Roman's choice stand for a minute and a half, that counts as a "yes".
    public static void Tick()
    {
        lock (sync)
        {
            var p = pending;
            if (p == null || DateTime.Now - p.At < TimeSpan.FromSeconds(90)) return;
            Bump(p.Key, p.Path, 1);
            pending = null;
        }
        SaveUseSoon();
    }

    static void AddVisit(string path, int n)
    {
        if (!use.Visits.TryGetValue(path, out var u)) use.Visits[path] = u = new Use();
        u.Visits += n; u.Last = DateTime.Now;
        if (use.Visits.Count > 5000)   // keep the file small: drop the oldest
            foreach (var old in use.Visits.OrderBy(kv => kv.Value.Last).Take(1000).Select(kv => kv.Key).ToList()) use.Visits.Remove(old);
    }

    static void Bump(string key, string path, double by)
    {
        if (!use.Prefer.TryGetValue(key, out var d)) use.Prefer[key] = d = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        d[path] = Math.Clamp(d.GetValueOrDefault(path) + by, -3, 12);
    }

    static void Prefer(string key, string chosen, string over)
    {
        Bump(key, chosen, 3);
        Bump(key, over, -1);
    }

    // For tests and for "the other one": make this folder the choice for its name.
    public static void PreferForTest(string chosen, string over) { lock (sync) Prefer(Key(Path.GetFileName(chosen)), chosen, over); }
    public static void VisitForTest(string path, int times) { lock (sync) AddVisit(path, times); }

    // a folder that exists but wasn't in the last listing
    static void AddToIndex(string path)
    {
        var s = snap;
        string leaf = Path.GetFileName(path);
        string k = Key(leaf);
        if (k.Length == 0 || SkipAnywhere.Contains(leaf)) return;
        if (s.ByKey.TryGetValue(k, out var list) && list.Any(i => s.Paths[i].Equals(path, StringComparison.OrdinalIgnoreCase))) return;
        try { if (!Directory.Exists(path)) return; } catch { return; }
        var all = s.Paths.ToList(); all.Add(path);
        Publish(all, s.BuiltAt == default ? DateTime.Now : s.BuiltAt);
    }

    // the names of the folders you use most (they help Whisper spell what you say)
    public static List<string> TopNames(int n)
    {
        lock (sync)
        {
            return use.Visits.Where(kv => kv.Value.Visits >= 2)
                .OrderByDescending(kv => kv.Value.Visits * Math.Pow(0.5, Math.Max(0, (DateTime.Now - kv.Value.Last).TotalDays) / 45))
                .Select(kv => Path.GetFileName(kv.Key)).Where(x => x.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).Take(n).ToList();
        }
    }
}
