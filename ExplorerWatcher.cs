// Notices which folders you open in File Explorer (and stay in for a few seconds), so Roman learns which "Documents" you mean.
// Only the folder paths are looked at, on this PC, and only while Roman runs; they go to folderuse.json (never anywhere else).
// Turn it off with "LearnFromExplorer": false in config.json.
static class ExplorerWatcher
{
    static Thread? worker;
    static volatile bool stop;

    sealed class Seen { public string Path = ""; public DateTime Since; public bool Reported; }

    // onVisit gets the folder path once you have been in it for ~4 seconds
    public static void Start(Action<string> onVisit)
    {
        if (worker != null) return;
        stop = false;
        worker = new Thread(() => Loop(onVisit)) { IsBackground = true, Name = "explorer watcher", Priority = ThreadPriority.BelowNormal };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    public static void Stop() { stop = true; worker = null; }

    [ThreadStatic] static object? shellObject;   // Windows' Shell.Application, made once per thread (it must be used on the thread that made it)

    // every File Explorer window or tab and the folder it shows (nothing for "This PC" and other virtual places)
    public static List<(int Window, string Path)> Locations()
    {
        var list = new List<(int, string)>();
        if (shellObject == null)
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type == null) return list;
            shellObject = Activator.CreateInstance(type);
        }
        dynamic shell = shellObject!;
        try
        {
            foreach (dynamic w in shell.Windows())
            {
                try
                {
                    string exe = Path.GetFileName((string)w.FullName ?? "");
                    if (!exe.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)) continue;
                    string path = (string)w.Document.Folder.Self.Path;
                    if (string.IsNullOrEmpty(path) || path.StartsWith("::") || path.Length < 3 || !Directory.Exists(path)) continue;
                    list.Add(((int)w.HWND, path));
                }
                catch { }   // a window that is closing, or not a folder
            }
        }
        catch { shellObject = null; }   // Explorer restarted: make a new one next time
        return list;
    }

    static void Loop(Action<string> onVisit)
    {
        var windows = new Dictionary<int, Seen>();
        bool first = true;
        while (!stop)
        {
            try
            {
                var now = DateTime.Now;
                var current = Locations();
                // a window can show several tabs with the same handle: key by window + path
                var alive = new HashSet<int>();
                foreach (var (hwnd, path) in current)
                {
                    int id = hwnd * 31 + path.GetHashCode();
                    alive.Add(id);
                    if (!windows.TryGetValue(id, out var s))
                    {
                        windows[id] = new Seen { Path = path, Since = now, Reported = first };   // what was already open when Roman started is not "a visit"
                        continue;
                    }
                    if (!s.Reported && now - s.Since >= TimeSpan.FromSeconds(4)) { s.Reported = true; try { onVisit(path); } catch { } }
                }
                foreach (var gone in windows.Keys.Where(k => !alive.Contains(k)).ToList()) windows.Remove(gone);
                first = false;
                FolderIndex.Tick();
            }
            catch { }
            Thread.Sleep(2000);
        }
    }
}
