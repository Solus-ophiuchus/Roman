using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

// Running the speech recognizer (Whisper) and the language model on the graphics card is much faster (6-10x), but a graphics
// driver can misbehave in ways a CPU never does. This decides, safely, whether to use it:
//   * Mode "off"  -> never.   "on" -> always (no checks).   "auto" (the default) -> only after a test passes.
//   * The test runs in a separate process (Roman.exe --gpu-probe), so a driver crash cannot take Roman down. Its result is
//     remembered in %LOCALAPPDATA%\Roman\gpu.json and is repeated when the graphics driver changes. Whisper and the language
//     model are judged separately, so one failing doesn't switch off the other.
//   * A small flag file exists while the GPU is working. If Roman is ever found to have died with it present, the GPU is
//     re-tested at the next start, and switched off for good after a second time.
//   * While a full-screen app (a game, a video) is running Roman stays off the GPU so it doesn't compete for video memory.
sealed class GpuState
{
    public string Key { get; set; } = "";
    public bool? Ok { get; set; }            // language model on the GPU: null = not tested yet
    public bool? WhisperOk { get; set; }     // Whisper on the GPU: null = not tested yet
    public string Reason { get; set; } = "";
    public string Device { get; set; } = "";
    public long MedianMs { get; set; }       // language model, per request
    public long WhisperMs { get; set; }      // Whisper, per clip
    public int Crashes { get; set; }
    public DateTime Checked { get; set; } = DateTime.Now;
}

static class GpuGuard
{
    // "auto" | "on" | "off"; ROMAN_LLM_GPU overrides the setting (used by tests and the probe itself)
    public static string Mode
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("ROMAN_LLM_GPU")?.Trim().ToLowerInvariant();
            if (env is "on" or "off" or "auto") return env;
            return string.IsNullOrWhiteSpace(configured) ? "auto" : configured.Trim().ToLowerInvariant();
        }
    }
    static string configured = "auto";
    static string? llmModelSetting, whisperModelSetting;

    public static void Configure(string? mode, string? llmModel = null, string? whisperModel = null)
    {
        configured = mode ?? "auto"; llmModelSetting = llmModel; whisperModelSetting = whisperModel;
    }

    static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roman");
    static string StateFile => Path.Combine(Dir, "gpu.json");
    static string FlagFile => Path.Combine(Dir, "gpu-busy.flag");
    static readonly object sync = new();
    static readonly object probeLock = new();
    static GpuState? state;
    static int busyCount;
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    // Identifies "these graphics drivers + this engine version", so a driver update triggers a new test.
    static string Key()
    {
        var parts = new List<string>();
        try
        {
            // every display adapter and its driver version, as Windows records them
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls != null)
                foreach (var sub in cls.GetSubKeyNames().Where(n => n.All(char.IsDigit)).OrderBy(n => n))
                {
                    using var k = cls.OpenSubKey(sub);
                    if (k?.GetValue("DriverDesc") is string d && k.GetValue("DriverVersion") is string v) parts.Add(d + " " + v);
                }
        }
        catch { }
        try { parts.Add("vulkan-1 " + FileVersionInfo.GetVersionInfo(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll")).FileVersion); } catch { }
        try { parts.Add("engine " + new FileInfo(typeof(LLama.LLamaWeights).Assembly.Location).Length); } catch { }   // changes when the engine package is updated
        try { parts.Add("whisper " + new FileInfo(typeof(Whisper.net.WhisperFactory).Assembly.Location).Length); } catch { }
        return string.Join("|", parts);
    }

    static void LoadState()
    {
        try { if (File.Exists(StateFile)) state = JsonSerializer.Deserialize<GpuState>(File.ReadAllText(StateFile)); }
        catch { state = null; }
    }

    static void SaveState()
    {
        try { Directory.CreateDirectory(Dir); File.WriteAllText(StateFile, JsonSerializer.Serialize(state, Json)); } catch { }
    }

    // Called once at startup: was Roman killed by the graphics card last time?
    public static void Init()
    {
        lock (sync)
        {
            LoadState();
            // "stopped unexpectedly twice" can be wrong: closing Roman from Task Manager, an installer upgrade or a restart while it was
            // working also looks like a crash. So that verdict is only kept for 6 hours; after that the graphics card is tested again.
            if (state is { Crashes: >= 2, Ok: false } old && DateTime.Now - old.Checked > TimeSpan.FromHours(6))
            {
                state = new GpuState { Key = old.Key, Device = old.Device, Reason = "", Crashes = 0 };
                SaveState();
                Log.Write("gpu: the last 'crash' verdict is more than 6 hours old, testing the graphics card again");
            }
            if (!File.Exists(FlagFile)) return;
            try { File.Delete(FlagFile); } catch { }
            if (Mode != "auto") return;
            var s = state is { } st && st.Key == Key() ? st : new GpuState { Key = Key() };
            s.Crashes++;
            s.Checked = DateTime.Now;
            if (s.Crashes >= 2) { s.Ok = false; s.WhisperOk = false; s.Reason = "Roman stopped unexpectedly twice while using the graphics card"; }
            else { s.Ok = null; s.WhisperOk = null; s.Reason = "Roman stopped unexpectedly while using the graphics card; it will be tested again"; }
            state = s;
            SaveState();
            Log.Write("gpu: " + s.Reason);
        }
    }

    // true = tested and fine, false = tested and not usable, null = never tested with this driver
    public static bool? Verdict() { lock (sync) return state != null && state.Key == Key() ? state.Ok : null; }
    public static bool? WhisperVerdict() { lock (sync) return state != null && state.Key == Key() ? state.WhisperOk : null; }

    public static string Summary()
    {
        lock (sync)
        {
            if (state == null) return "never tested";
            string F(bool? ok) => ok == true ? "OK" : ok == false ? "NOT usable" : "not tested";
            return $"language model {F(state.Ok)}, Whisper {F(state.WhisperOk)} ({state.Device}{(state.Reason.Length > 0 ? "; " + state.Reason : "")})";
        }
    }

    static bool GpuBuildPresent(params string[] relative) =>
        relative.All(r => File.Exists(Path.Combine(AppContext.BaseDirectory, r)));

    static bool VulkanDriverPresent() => File.Exists(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll"));

    // Should this process load the graphics-card (Vulkan) build of the language-model engine? Must be decided before the
    // engine is first used. In "auto" with no result yet this runs the test (up to a couple of minutes the very first time).
    public static bool WantVulkanLibrary()
    {
        switch (Mode) { case "off": return false; case "on": return true; }
        if (Environment.GetEnvironmentVariable("ROMAN_GPU_PROBE") == "1") return true;   // we ARE the test
        if (!GpuBuildPresent(@"runtimes\win-x64\native\vulkan\llama.dll") || !VulkanDriverPresent()) return false;
        return Verdict() ?? ProbeUnlessGaming(needLlm: true);
    }

    // The very first test is not run on top of a game; this session simply uses the CPU and the test happens at a later start.
    static bool ProbeUnlessGaming(bool needLlm)
    {
        if (FullScreenAppRunning()) { Log.Write("gpu test postponed: a full-screen app (a game?) is running"); return false; }
        return Probe(needLlm);
    }

    // The same question for Whisper.
    public static bool WantWhisperVulkan()
    {
        switch (Mode) { case "off": return false; case "on": return true; }
        if (Environment.GetEnvironmentVariable("ROMAN_GPU_PROBE") == "1") return true;
        if (!GpuBuildPresent(@"runtimes\vulkan\win-x64\whisper.dll") || !VulkanDriverPresent()) return false;
        return WhisperVerdict() ?? ProbeUnlessGaming(needLlm: false);
    }

    // Runs "Roman.exe --gpu-probe" in a separate process and records what happened. Only one test runs at a time; a caller
    // that had to wait just uses the result the other one produced.
    static bool Probe(bool needLlm)
    {
        lock (probeLock)
        {
            var again = needLlm ? Verdict() : WhisperVerdict();
            if (again != null) return again.Value;

            string? llm = LlmRouter.Resolve(llmModelSetting);
            if (llm != null && !File.Exists(llm)) llm = null;
            string whisper = WhisperStt.ModelPath(whisperModelSetting);
            if (!File.Exists(whisper)) whisper = "";
            string report = Path.Combine(Path.GetTempPath(), $"roman-gpu-probe-{Environment.ProcessId}.txt");
            bool? llmOk = null, whisperOk = null; string reason = "", device = ""; long llmMs = 0, whisperMs = 0;
            var sw = Stopwatch.StartNew();
            try
            {
                try { File.Delete(report); } catch { }
                var psi = new ProcessStartInfo(Environment.ProcessPath!, $"--gpu-probe \"{llm ?? "-"}\" \"{(whisper.Length > 0 ? whisper : "-")}\" \"{report}\"") { UseShellExecute = false, CreateNoWindow = true };
                psi.Environment["ROMAN_LLM_GPU"] = "on";
                psi.Environment["ROMAN_GPU_PROBE"] = "1";
                using var p = Process.Start(psi)!;
                bool finished = p.WaitForExit(240_000);
                if (!finished) { try { p.Kill(true); } catch { } reason = "the test took too long"; }
                int exit = finished ? p.ExitCode : -1;
                // report: line "LLM|OK|ms|device" or "LLM|FAIL|why" or "LLM|SKIP", then the same for "WHISPER|..."
                var lines = File.Exists(report) ? File.ReadAllLines(report) : Array.Empty<string>();
                string Part(string name) => lines.FirstOrDefault(l => l.StartsWith(name + "|")) ?? "";
                var l1 = Part("LLM").Split('|'); var l2 = Part("WHISPER").Split('|');
                if (l1.Length > 1 && l1[1] == "OK") { llmOk = true; long.TryParse(l1.ElementAtOrDefault(2), out llmMs); device = l1.ElementAtOrDefault(3) ?? ""; }
                else if (l1.Length > 1 && l1[1] == "FAIL") { llmOk = false; reason = l1.ElementAtOrDefault(2) ?? "failed"; }
                else if (llm != null) { llmOk = false; if (reason.Length == 0) reason = $"the language-model test stopped (code 0x{exit:X})"; }
                if (l2.Length > 1 && l2[1] == "OK" && exit == 0) { whisperOk = true; long.TryParse(l2.ElementAtOrDefault(2), out whisperMs); }
                else if (l2.Length > 1 && l2[1] == "FAIL") { whisperOk = false; reason += (reason.Length > 0 ? "; " : "") + "Whisper: " + (l2.ElementAtOrDefault(2) ?? "failed"); }
                else if (whisper.Length > 0) { whisperOk = false; reason += (reason.Length > 0 ? "; " : "") + $"the Whisper test stopped (code 0x{exit:X})"; }
            }
            catch (Exception ex) { reason = ex.Message; llmOk ??= llm != null ? false : null; whisperOk ??= whisper.Length > 0 ? false : null; }

            lock (sync)
            {
                string key = Key();
                int crashes = state != null && state.Key == key ? state.Crashes : 0;   // a passing test doesn't erase earlier crashes
                // keep an earlier verdict for the part that could not be tested this time (e.g. the language model isn't installed)
                var old = state != null && state.Key == key ? state : null;
                state = new GpuState
                {
                    Key = key, Ok = llmOk ?? old?.Ok, WhisperOk = whisperOk ?? old?.WhisperOk, Reason = reason,
                    Device = device.Length > 0 ? device : old?.Device ?? "", MedianMs = llmMs > 0 ? llmMs : old?.MedianMs ?? 0,
                    WhisperMs = whisperMs > 0 ? whisperMs : old?.WhisperMs ?? 0, Crashes = crashes, Checked = DateTime.Now,
                };
                SaveState();
            }
            Log.Write($"gpu test ({sw.Elapsed.TotalSeconds:0.#} s): language model {(llmOk == true ? $"OK, about {llmMs} ms per request on {device}" : llmOk == false ? "NOT usable" : "not tested")}; " +
                      $"Whisper {(whisperOk == true ? $"OK, about {whisperMs} ms per clip" : whisperOk == false ? "NOT usable" : "not tested")}{(reason.Length > 0 ? " - " + reason : "")}");
            try { File.Delete(report); } catch { }
            return (needLlm ? llmOk : whisperOk) == true;
        }
    }

    // The flag file marks "the graphics card is working right now" (the language model and Whisper can both be using it)
    public static void Busy(bool on)
    {
        try
        {
            lock (sync)
            {
                busyCount = Math.Max(0, busyCount + (on ? 1 : -1));
                if (busyCount > 0) { Directory.CreateDirectory(Dir); File.WriteAllText(FlagFile, DateTime.Now.ToString("s")); }
                else if (File.Exists(FlagFile)) File.Delete(FlagFile);
            }
        }
        catch { }
    }

    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    // Full-screen apps that are harmless to share the graphics card with (they don't need the video memory a game does)
    static readonly HashSet<string> HarmlessFullScreen = new(StringComparer.OrdinalIgnoreCase)
    {
        "zen", "firefox", "chrome", "msedge", "brave", "opera", "vivaldi", "arc", "iexplore", "vlc", "mpv", "mpc-hc64", "mpc-be64", "wmplayer",
        "video.ui", "spotify", "applemusic", "plex", "kodi", "powerpnt", "mstsc", "teams", "ms-teams", "zoom", "explorer", "claude",
        "code", "devenv", "windowsterminal", "notepad", "winword", "excel", "acrobat", "acrord32",
    };

    static string ForegroundProcessName()
    {
        try { GetWindowThreadProcessId(GetForegroundWindow(), out uint pid); return Process.GetProcessById((int)pid).ProcessName; }
        catch { return ""; }
    }

    // "A game is probably running": then Roman stays off the graphics card so the game keeps all of its video memory.
    // A video in a browser, a slideshow or a media player full screen does not count.
    public static bool FullScreenAppRunning()
    {
        if (Environment.GetEnvironmentVariable("ROMAN_FAKE_FULLSCREEN") == "1") return true;   // for tests
        if (Environment.GetEnvironmentVariable("ROMAN_GPU_PROBE") == "1") return false;        // the test measures the card itself
        try
        {
            if (SHQueryUserNotificationState(out int s) != 0) return false;
            if (s == 3) return true;      // exclusive full-screen Direct3D: a game
            if (s != 2) return false;     // not full screen (4 = a slideshow: no load)
            return !HarmlessFullScreen.Contains(ForegroundProcessName());   // some app covers the screen: harmless if it's a known video/browser app
        }
        catch { return false; }
    }
}
