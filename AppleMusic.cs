using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Automation;

sealed record MusicResult(bool Ok, string Message);

// One entry of Apple Music's search suggestions / results ("Billie Jean Song · Michael Jackson", "Michael Jackson Artist")
sealed record MusicItem(string Label, string Kind, string Title, string Sub);

// "Open Apple Music and play Michael Jackson": drives the Apple Music app for Windows through the same accessibility interface a
// screen reader uses. Apple Music has no command-line or API for playing something, but its search box, result lists and
// Play buttons are all exposed, so nothing needs the mouse or simulated typing.
static class AppleMusic
{
    const string DefaultLaunch = @"shell:AppsFolder\AppleInc.AppleMusicWin_nzyj5cx40ttqa!App";

    static string? launch; static DateTime checkedAt;

    // the Start-menu entry of the Apple Music app (looked up once a minute at most; the index can change when apps are installed)
    public static string? LaunchTarget()
    {
        if (checkedAt != default && DateTime.UtcNow - checkedAt < TimeSpan.FromMinutes(1)) return launch;
        var (app, score, _) = AppIndex.Best("Apple Music");
        launch = app != null && score >= 0.95 ? app.Value.Launch : null;
        checkedAt = DateTime.UtcNow;
        return launch;
    }

    public static bool Installed => LaunchTarget() != null;

    // for --selftest: is the app there, and can this copy of Roman operate it? (reads the desktop root only; touches no window)
    public static string SelfCheck()
    {
        if (!Installed) return "the Apple Music app is not installed (the play commands will say so)";
        try
        {
            var kind = AutomationElement.RootElement.Current.ControlType;   // starts the UI Automation client
            return $"installed, UI Automation ready, app {(AppProcess() != null ? "running" : "not running")}";
        }
        catch (Exception ex) { return "installed, but UI Automation could not start: " + ex.Message; }
    }

    // ---------- understanding the labels ----------

    static readonly Regex Typed = new(@"^(?<t>.+?) (?<k>Song|Album|Music Video|Playlist|Station|Radio Station|Podcast|Episode) · (?<s>.+?)(?: Explicit)?$", RegexOptions.Compiled);
    static readonly Regex ArtistLabel = new(@"^(?<t>.+?) Artist$", RegexOptions.Compiled);

    public static MusicItem? ParseLabel(string label)
    {
        label = Regex.Replace(label, @"[\p{Zs}​]+", " ").Trim();   // the results tiles put narrow no-break spaces (U+202F) around the dot
        var m = Typed.Match(label);
        if (m.Success) return new MusicItem(label, m.Groups["k"].Value.Replace("Radio ", ""), m.Groups["t"].Value.Trim(), m.Groups["s"].Value.Trim());
        m = ArtistLabel.Match(label);
        return m.Success ? new MusicItem(label, "Artist", m.Groups["t"].Value.Trim(), "") : null;
    }

    static string Norm(string s) => CommandMatcher.Normalize(Regex.Replace(s, @"\([^)]*\)|\[[^\]]*\]", " "));   // "Thriller (25th Anniversary)" ~ "Thriller"

    // What was asked for, split into a title and (when said "X by Y") an artist, plus a kind if one was named ("the album ...")
    public sealed record Request(string Text, string Title, string Artist, string Kind);

    public static Request ParseRequest(string query)
    {
        // "some" / "any" / "my" are filler; "the" and "a" are kept because they are part of names ("The Weeknd", "A-ha") -
        // they are only dropped in front of a kind word ("the album thriller")
        string q = Regex.Replace(query.Trim(), @"^(?:some|any|my)\s+", "", RegexOptions.IgnoreCase);
        string kind = "";
        var k = Regex.Match(q, @"^(?:(?:the|a)\s+)?(album|playlist|song|track|artist|station|radio)\s+(?:called\s+|named\s+)?(?<rest>.+)$", RegexOptions.IgnoreCase);
        if (k.Success) { kind = k.Groups[1].Value.ToLowerInvariant() switch { "track" => "Song", "radio" => "Station", var x => char.ToUpperInvariant(x[0]) + x[1..] }; q = k.Groups["rest"].Value; }
        q = Regex.Replace(q, @"\s+(?:please|for me|now)$", "", RegexOptions.IgnoreCase).Trim(' ', '.', ',', '?', '!');
        string title = q, artist = "";
        var by = Regex.Match(q, @"^(?<t>.+?)\s+by\s+(?<a>.+)$", RegexOptions.IgnoreCase);
        if (by.Success) { title = by.Groups["t"].Value.Trim(); artist = by.Groups["a"].Value.Trim(); }
        // "michael jackson songs" / "some taylor swift music" -> the name
        string bare = Regex.Replace(title, @"\s+(?:songs|music|hits|tracks|albums)$", "", RegexOptions.IgnoreCase);
        if (bare.Length >= 3 && artist.Length == 0) title = bare;
        return new Request(q, title, artist, kind);
    }

    // Which of the listed items is what the user asked for? Null if nothing is close enough.
    // An artist name beats the playlists named after them; a song title beats the album of the same name (say "the album ..." for the album).
    public static MusicItem? Pick(Request req, IEnumerable<MusicItem> items)
    {
        MusicItem? best = null; double bestScore = 0;
        string wantTitle = Norm(req.Title), wantArtist = Norm(req.Artist);
        foreach (var it in items)
        {
            if (it.Kind is "Music Video" or "Podcast" or "Episode") continue;   // not something to put on
            double s = CommandMatcher.Similarity(wantTitle.Replace(" ", ""), Norm(it.Title).Replace(" ", ""));
            // "thriller by michael jackson": the artist must fit too; "blinding lights the weeknd" (no "by"): the artist may be in the words
            if (wantArtist.Length > 0 && it.Sub.Length > 0)
            {
                double a = CommandMatcher.Similarity(wantArtist.Replace(" ", ""), Norm(it.Sub.Split('&', ',')[0]).Replace(" ", ""));
                if (a < 0.6) s *= 0.5;
            }
            else if (wantArtist.Length == 0 && it.Sub.Length > 0 && s < 0.85)
            {
                // the words may be "title artist": see if both parts are in what was asked for
                string both = Norm(it.Title + " " + it.Sub.Split('&', ',')[0]).Replace(" ", "");
                s = Math.Max(s, CommandMatcher.Similarity(wantTitle.Replace(" ", ""), both));
            }
            // preferences when two items match equally well
            double bias = it.Kind switch { "Artist" => 0.03, "Song" => 0.02, "Album" => 0.01, "Playlist" => 0.0, _ => -0.01 };
            if (req.Kind.Length > 0) bias += string.Equals(req.Kind, it.Kind, StringComparison.OrdinalIgnoreCase) ? 0.1 : -0.1;
            if (s + bias > bestScore) { bestScore = s + bias; best = it; }
        }
        // a weak match is better reported than played: playing the wrong music is worse than saying "not found"
        return best != null && bestScore >= 0.8 ? best : null;
    }

    // ---------- the window ----------

    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    static Process? AppProcess() =>
        Process.GetProcessesByName("AppleMusic").FirstOrDefault(p => { try { return p.MainWindowHandle != IntPtr.Zero; } catch { return false; } });

    static void BringToFront(IntPtr hwnd)
    {
        if (IsIconic(hwnd)) ShowWindow(hwnd, 9);   // restore
        keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero);   // an Alt tap lets this process take the foreground
        SetForegroundWindow(hwnd);
    }

    static Condition ById(string id) => new PropertyCondition(AutomationElement.AutomationIdProperty, id);
    static Condition ByName(string name) => new PropertyCondition(AutomationElement.NameProperty, name);
    static Condition ByType(ControlType t) => new PropertyCondition(AutomationElement.ControlTypeProperty, t);

    static AutomationElement? Find(AutomationElement root, Condition c) { try { return root.FindFirst(TreeScope.Descendants, c); } catch { return null; } }
    static IEnumerable<AutomationElement> FindAll(AutomationElement root, Condition c)
    {
        try { return root.FindAll(TreeScope.Descendants, c).Cast<AutomationElement>().ToList(); } catch { return Array.Empty<AutomationElement>(); }
    }

    static bool Invoke(AutomationElement e)
    {
        try { ((InvokePattern)e.GetCurrentPattern(InvokePattern.Pattern)).Invoke(); return true; } catch { return false; }
    }

    static T? Wait<T>(Func<T?> probe, int seconds, int stepMs = 250) where T : class
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        do { var r = probe(); if (r != null) return r; Thread.Sleep(stepMs); } while (DateTime.UtcNow < until);
        return null;
    }

    // Open the app if needed and return its main window once the search box is there (that means it has finished starting).
    static AutomationElement? OpenWindow(out string problem)
    {
        problem = "";
        var proc = AppProcess();
        if (proc == null)
        {
            string launch = LaunchTarget() ?? DefaultLaunch;
            Log.Write("        apple music: starting the app");
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + launch + "\"") { UseShellExecute = true });
            proc = Wait(() => AppProcess(), 30, 500);
            if (proc == null) { problem = "Apple Music didn't open"; return null; }
        }
        if (IsIconic(proc.MainWindowHandle)) ShowWindow(proc.MainWindowHandle, 9);
        var win = AutomationElement.FromHandle(proc.MainWindowHandle);
        var box = Wait(() => SearchBox(win), 30, 500);
        if (box == null) { problem = "Apple Music opened but its search box never appeared - is it signed in?"; return null; }
        return win;
    }

    static readonly object playLock = new();

    static AutomationElement? SearchBox(AutomationElement win) =>
        Find(win, new AndCondition(ById("TextBox"), ByType(ControlType.Edit)));

    // ---------- searching ----------

    static List<(MusicItem? Item, string Label, AutomationElement El)> Suggestions(AutomationElement win)
    {
        var list = new List<(MusicItem?, string, AutomationElement)>();
        foreach (var e in FindAll(win, new PropertyCondition(AutomationElement.ClassNameProperty, "ListViewItem")))
        {
            string name; try { name = e.Current.Name; } catch { continue; }
            if (name.Length == 0 || e.Current.ControlType != ControlType.ListItem) continue;
            list.Add((ParseLabel(name), name, e));
        }
        return list;
    }

    // type the query into the search box and return what Apple Music suggests (once the list has settled)
    static List<(MusicItem? Item, string Label, AutomationElement El)> Search(AutomationElement win, string text, Request? req = null, bool needTyped = true)
    {
        var box = SearchBox(win)!;
        try { box.SetFocus(); } catch { }
        ((ValuePattern)box.GetCurrentPattern(ValuePattern.Pattern)).SetValue(text);
        List<(MusicItem? Item, string Label, AutomationElement El)> last = new(); string lastKey = "", lastPick = "";
        var until = DateTime.UtcNow.AddSeconds(3.5);   // the songs and albums show up 1-2 s after the plain terms, if they are going to at all
        while (DateTime.UtcNow < until)
        {
            Thread.Sleep(300);
            var now = Suggestions(win);
            string key = string.Join("|", now.Select(x => x.Label));
            // the same list twice in a row: it has finished loading. The plain search terms come first and the songs, albums and
            // artists a second or so later, so a list with only terms in it is not finished when something typed is being looked for.
            if (now.Count > 0 && key == lastKey && (!needTyped || now.Any(x => x.Item != null))) return now;
            // ... or the same entry is the answer twice in a row: no need to wait for the rest of the list
            string pick = req == null ? "" : Pick(req, now.Where(x => x.Item != null).Select(x => x.Item!))?.Label ?? "";
            if (pick.Length > 0 && pick == lastPick) return now;
            last = now; lastKey = key; lastPick = pick;
        }
        return last;
    }

    // ---------- playing ----------

    static AutomationElement? Transport(AutomationElement win) => Find(win, ById("TransportControl_PlayPauseStop"));

    static string NowPlaying(AutomationElement win)
    {
        var bar = Find(win, ById("TransportBar"));
        if (bar == null) return "";
        return string.Join(" / ", FindAll(bar, ById("ScrollingText")).Select(e => { try { return e.Current.Name; } catch { return ""; } }).Where(s => s.Length > 0));
    }

    static AutomationElement? PagePlayButton(AutomationElement win)
    {
        // the big Play of an album / playlist page, or the one next to an artist's name (not the transport bar's)
        var byId = Find(win, ById("PlayButtonElement"));
        if (byId != null) return byId;
        foreach (var g in FindAll(win, new PropertyCondition(AutomationElement.ClassNameProperty, "LandmarkTarget")))
        {
            string id; try { id = g.Current.AutomationId; } catch { continue; }
            if (id == "TransportBar") continue;
            var b = Find(g, new AndCondition(ByName("Play"), ByType(ControlType.Button)));
            if (b != null) return b;
        }
        return null;
    }

    // a song: its row in the track list -> "More" -> Play "<song>"
    static bool PlayRowMenu(AutomationElement win, Func<string, bool> rowMatches, int seconds)
    {
        var row = Wait(() => FindAll(win, ByType(ControlType.ListItem)).FirstOrDefault(e => { try { return rowMatches(e.Current.Name) && Find(e, ByName("More")) != null; } catch { return false; } }), seconds);
        if (row == null) return false;
        var more = Find(row, new AndCondition(ByName("More"), ByType(ControlType.Button)));
        if (more == null || !Invoke(more)) return false;
        var play = Wait(() => FindAll(win, ByType(ControlType.MenuItem)).FirstOrDefault(e => { try { return Regex.IsMatch(e.Current.Name, "^Play [“\"]"); } catch { return false; } }), 5, 150);
        return play != null && Invoke(play);
    }

    static bool PlayChosen(AutomationElement win, MusicItem item, AutomationElement element)
    {
        if (item.Kind == "Song")
        {
            string t = Norm(item.Title);
            if (!Invoke(element)) return false;
            // the song's album page lists its tracks; "Track 6 Billie Jean 4 minutes, 54 seconds"
            if (PlayRowMenu(win, n => Regex.IsMatch(n, @"^Track \d+ ") && Norm(Regex.Replace(n, @"^Track \d+ | \d+ minutes?, \d+ seconds?$", "")) == t, 8)) return true;
            // a single, or a page laid out differently: its own Play button plays it
            var play = Wait(() => PagePlayButton(win), 3);
            return play != null && Invoke(play);
        }
        // artist / album / playlist / station: open it and press its Play
        if (!Invoke(element)) return false;
        var button = Wait(() => PagePlayButton(win), 10);
        if (button == null) return false;
        Thread.Sleep(600);   // the page is still filling in; pressing too early can start nothing
        return Invoke(button);
    }

    // Return the chosen item from the full search results page (used when the suggestions had nothing typed to pick)
    static bool PlayFromResultsPage(AutomationElement win, Request req, string term, List<(MusicItem? Item, string Label, AutomationElement El)>? suggestionList, out string what)
    {
        what = "";
        // the suggestions are already on screen from the first search; opening one while the list is still filling in does nothing,
        // so give it a moment and look at the list again (the entries seen a moment ago may have been replaced)
        suggestionList ??= Search(win, term, null, needTyped: false);
        Thread.Sleep(1000);
        suggestionList = Suggestions(win);
        var termItem = suggestionList.FirstOrDefault(s => s.Item == null && s.Label.Equals(term, StringComparison.OrdinalIgnoreCase));
        if (termItem.El == null) termItem = suggestionList.FirstOrDefault(s => s.Item == null && !Regex.IsMatch(s.Label, "^(Top Results|Artists|Albums|Songs|Playlists|Recently Searched|Browse Categories)"));
        if (termItem.El == null) { Log.Write($"        apple music: results page: no search term to open among {suggestionList.Count} suggestions"); return false; }
        if (!Invoke(termItem.El)) { Log.Write($"        apple music: results page: couldn't open '{termItem.Label}'"); return false; }
        // the results page shows what it found as tiles ("Billie Jean Song · Michael Jackson", "Michael Jackson Artist")
        // they arrive one after another: wait until the answer is the same twice in a row, or the list has stopped growing
        var tiles = new List<(MusicItem? Item, AutomationElement El)>(); MusicItem? pick = null; string lastPick = ""; int lastCount = -1, steady = 0;
        var until = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < until)
        {
            Thread.Sleep(400);
            tiles = ResultTiles(win);
            pick = Pick(req, tiles.Select(x => x.Item!));
            if (pick != null && pick.Label == lastPick) break;
            steady = tiles.Count == lastCount ? steady + 1 : 0;
            if (tiles.Count >= 3 && steady >= 3) break;   // (a page that is still being replaced can show one or two tiles of the old one)
            lastPick = pick?.Label ?? ""; lastCount = tiles.Count;
        }
        if (tiles.Count == 0) { Log.Write("        apple music: results page: no result tiles appeared"); return false; }
        Log.Write($"        apple music: results page: {tiles.Count} tiles -> " + (pick != null ? $"'{pick.Label}'" : "nothing close enough"));
        if (pick == null) return false;
        what = pick.Label;
        return PlayChosen(win, pick, tiles.First(x => x.Item == pick).El);
    }

    static List<(MusicItem? Item, AutomationElement El)> ResultTiles(AutomationElement win) =>
        FindAll(win, new PropertyCondition(AutomationElement.ClassNameProperty, "GridViewItem"))
            .Select(e => { string n; try { n = e.Current.Name; } catch { n = ""; } return (Item: ParseLabel(n), El: e); })
            .Where(x => x.Item != null).ToList();

    // ---------- the whole request ----------

    public static Task<MusicResult> PlayAsync(string query) => Task.Run(() => { lock (playLock) return Play(query); });

    static MusicResult Play(string query)
    {
        try
        {
            // Typing into Apple Music's search box makes the app pull itself to the front, which would minimise a full-screen game
            // or video. Better to say no than to throw the user out of what they are doing.
            if (GpuGuard.FullScreenAppRunning())
                return new(false, "a game or video is full screen and Apple Music would pop up over it - try again after");
            var req = ParseRequest(query);
            if (req.Text.Length < 2) return new(false, "I didn't catch what to play");
            if (!Installed) return new(false, "Apple Music isn't installed on this PC");

            var clock = Stopwatch.StartNew();
            var win = OpenWindow(out string problem);
            if (win == null) return new(false, problem);
            var proc = AppProcess();
            var transport = Transport(win);
            string before = NowPlaying(win);
            Log.Write($"        apple music: window ready after {clock.ElapsedMilliseconds} ms");

            string what = "";
            bool started = false;

            // "thriller by michael jackson": Apple Music's search understands "thriller michael jackson", not "by"
            string term = req.Artist.Length > 0 ? $"{req.Title} {req.Artist}" : req.Text;

            // 1. the search suggestions, which label what each entry is. "X by Y" never gets any (the search doesn't know "by"): that
            //    goes straight to the results page, which does list the song with its artist.
            bool direct = req.Artist.Length > 0;
            var sug = direct ? new List<(MusicItem? Item, string Label, AutomationElement El)>() : Search(win, term, req);
            Log.Write($"        apple music: {sug.Count} suggestions after {clock.ElapsedMilliseconds} ms");
            if (!direct && sug.Count == 0 && proc != null)
            {
                // the app wouldn't take typed text in the background: bring it forward once and try again
                BringToFront(proc.MainWindowHandle); Thread.Sleep(500);
                sug = Search(win, term, req);
            }
            var typed = sug.Where(s => s.Item != null).ToList();
            var pick = Pick(req, typed.Select(s => s.Item!));
            Log.Write($"        apple music: '{term}' -> " + (pick != null ? $"'{pick.Label}'" : $"no good suggestion among {typed.Count}"));
            if (pick != null)
            {
                what = pick.Label;
                started = PlayChosen(win, pick, typed.First(s => s.Item == pick).El);
            }
            // 2. nothing typed matched: the full results page
            if (!started)
            {
                started = PlayFromResultsPage(win, req, term, sug.Count > 0 ? sug : null, out string w2);
                if (started) what = w2;
            }
            if (!started) return new(false, $"I couldn't find \"{req.Text}\" in Apple Music");
            Log.Write($"        apple music: pressed play after {clock.ElapsedMilliseconds} ms");

            // 3. check that music is really playing
            var ok = Wait(() =>
            {
                string np = NowPlaying(win); string state = "";
                try { state = transport?.Current.Name ?? ""; } catch { }
                if (state != "Pause" || np.Length == 0 || Regex.IsMatch(np, @"^(Connecting|Loading|Buffering)")) return null;   // still starting up
                return np != before || (req.Title.Length > 2 && Norm(np).Contains(Norm(req.Title))) ? np : null;
            }, 12, 300);
            if (ok == null) return new(false, "Apple Music didn't start playing - is it signed in and online?");
            Log.Write($"        apple music: playing after {clock.ElapsedMilliseconds} ms");
            return new(true, $"playing {ok.Replace(" / ", ", ")}");
        }
        catch (Exception ex) { return new(false, "Apple Music control failed: " + ex.Message); }
    }
}
