using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

// "Roman, install Discord": Roman looks for the app in the Microsoft Store first, then in the Windows Package Manager's community
// catalog (winget: the vendor's own installer, whose download address and checksum are recorded in the catalog and checked before it
// runs), tells you exactly what it found, and installs it when you say yes. It uses Windows' own winget program for all of it. It does not
// browse web pages or run files from them: a page that looks like the vendor's can be a fake one, and a voice command cannot check that.
// If neither catalog has the app, Roman opens a web search so that you can choose a download yourself.
// This is the only thing Roman does on the internet, and only when you ask for it. Nothing is written to the log except the package name.

sealed record PackageHit(string Name, string Id, string Version, string Source);

static class PackageInstaller
{
    static readonly Regex SafeId = new(@"^[A-Za-z0-9][A-Za-z0-9._+-]{2,99}$", RegexOptions.Compiled);

    // ----- running winget -----

    static string? WingetPath()
    {
        string alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
        if (File.Exists(alias)) return alias;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { string p = Path.Combine(dir.Trim(), "winget.exe"); if (File.Exists(p)) return p; } catch { }
        }
        return null;
    }

    public static bool Available => WingetPath() != null;

    // runs winget with these arguments (never through a shell); returns its exit code and what it printed
    static async Task<(int Code, string Output)> RunAsync(IEnumerable<string> args, TimeSpan timeout, CancellationToken ct = default)
    {
        string? exe = WingetPath() ?? throw new InvalidOperationException("Windows' package manager (winget) isn't available on this PC. It comes with the App Installer from the Microsoft Store.");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("winget did not start.");
        var sb = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(timeout);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw new TimeoutException("winget took too long."); }
        string text; lock (sb) text = sb.ToString();
        return (p.ExitCode, text);
    }

    // ----- finding the app -----

    // winget prints a table: a header line, a line of dashes, then one row per package with the columns separated by two or more spaces
    public static List<PackageHit> ParseTable(string output, string source)
    {
        var hits = new List<PackageHit>();
        var lines = output.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        int dashes = lines.FindIndex(l => Regex.IsMatch(l, @"^-{10,}\s*$"));
        if (dashes < 1) return hits;
        // where each column starts, from the header line ("Name    Id    Version    Match"); a column can be exactly as wide as its widest
        // entry, leaving a single space before the next one, so the columns are cut by position and not by gaps
        var starts = Regex.Matches(lines[dashes - 1], @"\S+").Select(m => m.Index).ToList();
        for (int i = dashes + 1; i < lines.Count; i++)
        {
            string line = lines[i];
            if (line.Trim().Length == 0) continue;
            string Col(int c) => c < starts.Count && starts[c] < line.Length ? line[starts[c]..Math.Min(line.Length, c + 1 < starts.Count ? starts[c + 1] : line.Length)].Trim() : "";
            string name = Col(0), id = Col(1), version = Col(2);
            if (!SafeId.IsMatch(id))   // wide characters in a name shift the columns: fall back to cutting at gaps
            {
                var cols = Regex.Split(line.Trim(), @"\s{2,}");
                if (cols.Length < 3 || !SafeId.IsMatch(cols[1])) continue;
                name = cols[0].Trim(); id = cols[1].Trim(); version = cols[2].Trim();
            }
            hits.Add(new PackageHit(name, id, version, source));
        }
        return hits;
    }

    static string Key(string s) => CommandMatcher.Normalize(Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9 ]+", " "));

    // The package you named: its name must be what you said (a spoken "Discord" is not "Equibop" or "Discord (arm64)"); one extra word such as
    // "Microsoft" or "Desktop" is allowed when nothing is called exactly that.
    public static PackageHit? Pick(string spoken, IReadOnlyList<PackageHit> hits)
    {
        string k = Key(spoken);
        if (k.Length == 0) return null;
        var exact = hits.FirstOrDefault(h => Key(h.Name) == k);
        if (exact != null) return exact;
        var kt = k.Split(' ');
        var near = hits.Where(h =>
        {
            if (Regex.IsMatch(h.Name, @"\((?:arm64|x86|x64|beta|preview|canary|insider)\)", RegexOptions.IgnoreCase)) return false;
            var nt = Key(h.Name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return nt.Length <= kt.Length + 1 && kt.All(t => nt.Contains(t));
        }).ToList();
        return near.Count == 1 ? near[0] : null;   // several that fit equally well: Roman lists them instead of guessing
    }

    static string Query(string spoken)
    {
        string q = Regex.Replace(spoken, @"[^\p{L}\p{N} .+#-]", " ");
        q = Regex.Replace(q, @"\s+", " ").Trim();
        return q[..Math.Min(60, q.Length)];
    }

    // Microsoft Store first, then the winget catalog. Hit = the package to install; Others = names that came close (when there is no hit).
    public static async Task<(PackageHit? Hit, List<PackageHit> Others)> FindAsync(string spoken)
    {
        string q = Query(spoken);
        if (q.Length < 2) return (null, new());
        var others = new List<PackageHit>();
        foreach (var source in new[] { "msstore", "winget" })
        {
            (int code, string output) r;
            try { r = await RunAsync(new[] { "search", q, "--source", source, "--accept-source-agreements", "--disable-interactivity" }, TimeSpan.FromSeconds(60)); }
            catch (TimeoutException) { continue; }
            var hits = ParseTable(r.output, source);
            var pick = Pick(spoken, hits);
            if (pick != null) return (pick, others);
            others.AddRange(hits.Take(3));
        }
        return (null, others);
    }

    // ----- installing -----

    // winget's exit codes that mean "nothing to do" rather than "it failed"
    static readonly HashSet<int> AlreadyThere = new() { unchecked((int)0x8A15002B), unchecked((int)0x8A150061) };

    // Installs the package. progress gets a short status for the screen. Returns what to tell you.
    public static async Task<(bool Ok, string Message)> InstallAsync(PackageHit hit, CancellationToken ct = default)
    {
        if (!SafeId.IsMatch(hit.Id) || hit.Source is not ("msstore" or "winget")) return (false, "That package name doesn't look right, so Roman won't install it.");
        var args = new List<string> { "install", "--id", hit.Id, "--exact", "--source", hit.Source, "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity" };
        if (hit.Source == "winget") args.Add("--silent");   // the Store's own installer shows progress in the Store; silent mode isn't offered there
        try
        {
            var (code, output) = await RunAsync(args, TimeSpan.FromMinutes(25), ct);
            Log.Write($"        install {hit.Id} ({hit.Source}): winget exit {code}");
            if (code == 0) return (true, "");
            if (AlreadyThere.Contains(code) || output.Contains("already installed", StringComparison.OrdinalIgnoreCase)) return (true, "It was already installed.");
            string last = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 3 && !Regex.IsMatch(l, @"^[-\\|/ ]+$")).LastOrDefault() ?? "";
            if (Regex.IsMatch(output, @"hash|checksum", RegexOptions.IgnoreCase) && Regex.IsMatch(output, @"mismatch|does not match|failed", RegexOptions.IgnoreCase))
                return (false, "The download did not match the checksum in the catalog, so Windows refused to run it. Nothing was installed.");
            if (Regex.IsMatch(output, @"internet|network|connection|download.*fail|0x8a15000f|0x80072ee7|0x80072efd", RegexOptions.IgnoreCase)) return (false, "Roman couldn't reach the internet.");
            return (false, $"The installer stopped (code {code}). " + (last.Length > 0 ? last[..Math.Min(160, last.Length)] : ""));
        }
        catch (TimeoutException) { return (false, "The installation took longer than 25 minutes, so Roman stopped waiting."); }
        catch (Exception ex) { return (false, ex.Message); }
    }

    // what to say about where it comes from
    public static string Describe(PackageHit h) => h.Source == "msstore"
        ? $"{h.Name}  -  from the Microsoft Store  (id {h.Id})"
        : $"{h.Name}  -  from the Windows Package Manager catalog (id {h.Id}, version {h.Version}): the vendor's own installer, checked against the catalog's checksum";

    // the web search Roman opens when no catalog has the app
    public static string SearchUrl(string spoken) => "https://www.bing.com/search?q=" + Uri.EscapeDataString(Query(spoken) + " official download");
}
