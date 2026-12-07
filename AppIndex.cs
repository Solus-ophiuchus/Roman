using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

readonly record struct AppEntry(string Name, string Launch);

// Every app in the Start menu (Win32 programs and Store apps), so "open <anything installed>" works without a table row.
// Windows itself lists them (Get-StartApps); the list is cached in %APPDATA%\Roman\apps.json and refreshed in the background.
static class AppIndex
{
    static List<AppEntry> apps = new();
    static readonly object sync = new();
    static readonly string CacheFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Roman", "apps.json");

    static readonly Regex Skip = new(@"uninstall|read ?me|release notes|licen[cs]e|documentation|user guide|\bmanual\b|\bhelp\b|web ?site|\bsupport\b|changelog",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
        { "the", "a", "an", "my", "app", "application", "program", "please", "software", "for", "windows" };

    public static int Count { get { lock (sync) return apps.Count; } }

    public static bool Contains(string launch) { lock (sync) return apps.Any(a => a.Launch.Equals(launch, StringComparison.OrdinalIgnoreCase)); }

    public static string? NameOf(string launch) { lock (sync) return apps.FirstOrDefault(a => a.Launch.Equals(launch, StringComparison.OrdinalIgnoreCase)).Name; }

    public static void LoadCache()
    {
        try
        {
            if (!File.Exists(CacheFile)) return;
            var list = JsonSerializer.Deserialize<List<AppEntry>>(File.ReadAllText(CacheFile));
            if (list != null) lock (sync) apps = list;
        }
        catch { }
    }

    // Ask Windows for the Start-menu app list (about a second), keep it, and save it for the next start.
    public static Task RefreshAsync() => Task.Run(() =>
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"[Console]::OutputEncoding=[Text.Encoding]::UTF8; Get-StartApps | Select-Object Name,AppID | ConvertTo-Json -Compress\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi);
            if (p == null) return;
            string json = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(30000)) { try { p.Kill(); } catch { } return; }
            if (string.IsNullOrWhiteSpace(json)) return;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;   // a single app comes back as an object, not an array
            var items = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToList() : new List<JsonElement> { root };
            var list = new List<AppEntry>();
            foreach (var e in items)
            {
                string name = e.TryGetProperty("Name", out var n) ? n.GetString() ?? "" : "";
                string id = e.TryGetProperty("AppID", out var a) ? a.GetString() ?? "" : "";
                if (name.Length == 0 || id.Length == 0 || Skip.IsMatch(name)) continue;
                list.Add(new AppEntry(name.Trim(), @"shell:AppsFolder\" + id));
            }
            list = list.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            if (list.Count == 0) return;
            lock (sync) apps = list;
            Directory.CreateDirectory(Path.GetDirectoryName(CacheFile)!);
            File.WriteAllText(CacheFile, JsonSerializer.Serialize(list));
        }
        catch (Exception ex) { Log.Write("app list refresh failed: " + ex.Message); }
    });

    static List<string> Tokens(string s) =>
        Regex.Split(s.ToLowerInvariant(), @"[^a-z0-9]+").Where(t => t.Length > 0 && !Stop.Contains(t)).ToList();

    static double Score(List<string> said, string saidJoined, AppEntry app)
    {
        var have = Tokens(app.Name);
        if (have.Count == 0 || said.Count == 0) return 0;
        string haveJoined = string.Concat(have);
        if (haveJoined == saidJoined) return 1.0;
        double best = CommandMatcher.Similarity(saidJoined, haveJoined);          // spelling: "crome" ~ "chrome", "photo shop" ~ "photoshop"
        if (said.All(have.Contains)) best = Math.Max(best, 0.80 + 0.15 * said.Count / have.Count);   // "chrome" in "Google Chrome"
        if (have.All(said.Contains)) best = Math.Max(best, 0.85 * have.Count / said.Count);          // "file explorer" in "open file explorer app"
        return best;
    }

    // best installed app for what was said, its score, and the lead over the runner-up
    public static (AppEntry? App, double Score, double Margin) Best(string spoken)
    {
        var said = Tokens(spoken);
        string joined = string.Concat(said);
        AppEntry[] snapshot; lock (sync) snapshot = apps.ToArray();
        AppEntry? best = null; double s1 = 0, s2 = 0;
        foreach (var a in snapshot)
        {
            double s = Score(said, joined, a);
            if (s > s1) { s2 = s1; s1 = s; best = a; } else if (s > s2) s2 = s;
        }
        return (best, s1, s1 - s2);
    }

    public static AppEntry? Find(string spoken, double minScore)
    {
        var (app, score, margin) = Best(spoken);
        return app != null && score >= minScore && (score >= 0.999 || margin >= 0.02) ? app : null;
    }
}
