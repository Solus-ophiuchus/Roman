using System.ComponentModel;
using System.Diagnostics;
using System.Speech.Recognition;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // Roman.exe --selftest <report file>: loads the Whisper model + native libraries exactly as a real command would,
        // writes what happened to the report file, and exits (0 = fine). Useful to check an installation.
        int st = Array.IndexOf(args, "--selftest");
        if (st >= 0) return SelfTest(st + 1 < args.Length ? args[st + 1] : Path.Combine(Path.GetTempPath(), "roman-selftest.txt"));

        // Roman.exe --gpu-probe <language model | -> <whisper model | -> <report>: used by Roman itself. Runs the language model
        // and Whisper on the graphics card in this separate process, so that a driver problem cannot take the real Roman down,
        // and writes what happened to the report.
        int gp = Array.IndexOf(args, "--gpu-probe");
        if (gp >= 0 && gp + 3 < args.Length) return GpuProbe(args[gp + 1], args[gp + 2], args[gp + 3]);

        // Roman.exe --understand <phrases.txt> <report.txt> [--learn]: runs each line through the same pipeline as a spoken command
        // (learned sentences, rules, app list, language model) and writes what Roman WOULD do, without doing it.
        // With --learn it also remembers what the language model decided, as if each command had worked.
        int ut = Array.IndexOf(args, "--understand");
        if (ut >= 0 && ut + 2 < args.Length) return Understand(args[ut + 1], args[ut + 2], args.Contains("--learn"));

        using var mutex = new Mutex(true, TestHooks.Active ? "Roman.SingleInstance.Test" : "Roman.SingleInstance", out bool first);
        if (!first) return 0;
        ApplicationConfiguration.Initialize();
        Application.Run(new RomanApp());
        return 0;
    }

    // A short spoken sentence as 16 kHz samples, made with the Windows voice (nothing is played)
    static float[] Speak(string text)
    {
        using var synth = new System.Speech.Synthesis.SpeechSynthesizer();
        using var pcm = new MemoryStream();
        synth.SetOutputToAudioStream(pcm, new System.Speech.AudioFormat.SpeechAudioFormatInfo(16000, System.Speech.AudioFormat.AudioBitsPerSample.Sixteen, System.Speech.AudioFormat.AudioChannel.Mono));
        synth.Speak(text);
        var b = pcm.ToArray(); var f = new float[b.Length / 2];
        for (int i = 0; i < f.Length; i++) f[i] = BitConverter.ToInt16(b, i * 2) / 32768f;
        return f;
    }

    static int GpuProbe(string llm, string whisper, string report)
    {
        var lines = new List<string>();
        void Save() { try { File.WriteAllText(report, string.Join("\n", lines)); } catch { } }

        // 1. the language model (saved before Whisper starts, so its verdict survives even if Whisper brings this process down)
        if (llm == "-") lines.Add("LLM|SKIP");
        else
        {
            try
            {
                var phrases = LlmRouter.SafePhrases(new Config().Commands);   // the built-in rows only: the probe never reads your settings
                LlmRouter.WarmAsync(phrases, llm).GetAwaiter().GetResult();   // loads onto the card, prepares the instructions, warms the shaders
                if (!LlmRouter.OnGpu) lines.Add("LLM|FAIL|the model did not run on the graphics card (" + LlmRouter.BackendNote + ")");
                else
                {
                    var times = new List<long>(); string firstAction = "";
                    foreach (var say in new[] { "it is too loud in here", "skip this song", "I want to play valorant", "who wrote hamlet", "turn off the wifi", "open the calculator" })
                    {
                        var a = LlmRouter.RouteAsync(say, phrases, llm).GetAwaiter().GetResult();
                        times.Add(a.Ms);
                        if (firstAction.Length == 0) firstAction = a.Action;
                    }
                    times.Sort();
                    lines.Add(firstAction != "quieter" ? $"LLM|FAIL|the graphics card gave a wrong answer ('{firstAction}')" : $"LLM|OK|{times[times.Count / 2]}|{LlmRouter.BackendNote}");
                }
            }
            catch (Exception ex) { lines.Add("LLM|FAIL|" + ex.Message); }
        }
        Save();

        // 2. Whisper: it must run on the card AND hear a spoken sentence correctly
        if (whisper == "-") lines.Add("WHISPER|SKIP");
        else
        {
            try
            {
                var clip = Speak("open the calculator");
                string heard = WhisperStt.TranscribeAsync(clip, whisper, null).GetAwaiter().GetResult();   // the first call loads the model onto the card
                var times = new List<long>();
                for (int i = 0; i < 3; i++) { var sw = Stopwatch.StartNew(); WhisperStt.TranscribeAsync(clip, whisper, null).GetAwaiter().GetResult(); times.Add(sw.ElapsedMilliseconds); }
                times.Sort();
                if (!WhisperStt.OnGpu) lines.Add("WHISPER|FAIL|it did not run on the graphics card (" + WhisperStt.Backend + ")");
                else if (!heard.Contains("calculator", StringComparison.OrdinalIgnoreCase)) lines.Add($"WHISPER|FAIL|the graphics card heard '{heard}'");
                else lines.Add($"WHISPER|OK|{times[1]}");
            }
            catch (Exception ex) { lines.Add("WHISPER|FAIL|" + ex.Message); }
        }
        Save();
        return 0;
    }

    static int Understand(string inputFile, string reportFile, bool learn)
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            var cfg = Config.Load();
            GpuGuard.Configure(cfg.LlmGpu, cfg.LlmModel, cfg.WhisperModel); GpuGuard.Init();
            AppIndex.LoadCache(); AppIndex.RefreshAsync().GetAwaiter().GetResult();
            BluetoothDevices.RefreshAsync().GetAwaiter().GetResult();
            Learned.Load();
            FolderIndex.Enabled = cfg.UseFolderIndex; FolderIndex.Load();
            bool llmReady = cfg.UseLlm && LlmRouter.Available(cfg.LlmModel);
            sb.AppendLine($"apps indexed: {AppIndex.Count}; folders indexed: {FolderIndex.Count:N0}; learned sentences: {Learned.PhraseCount}; language model: {(llmReady ? Path.GetFileName(LlmRouter.Resolve(cfg.LlmModel)) : "none")}");
            foreach (var line in File.ReadAllLines(inputFile).Where(l => l.Trim().Length > 0))
            {
                var sw = Stopwatch.StartNew();
                var res = Understanding.ResolveAsync(line, cfg, llmReady).GetAwaiter().GetResult();
                var intent = res.Intent;
                string note = res.Error != null ? "  (language model failed: " + res.Error + ")" : "";
                if (learn && res.Source == "llm" && Understanding.Learnable(intent)) { Learned.Add(line, intent); note += "  (remembered)"; }
                sb.AppendLine($"{line}  =>  {intent.Kind} '{intent.Arg}'  [{res.Source}, {sw.ElapsedMilliseconds} ms]  {intent.Why}{note}");
                if (res.Steps != null)
                    for (int k = 0; k < res.Steps.Count; k++)
                    {
                        var st = res.Steps[k];
                        sb.AppendLine($"      step {k + 1}: '{res.Pieces![k]}'  =>  {st.Intent.Kind} '{st.Intent.Arg}'  [{st.Source}]  {st.Intent.Why}{(st.Intent.Kind != IntentKind.None && !Chain.Allowed(st.Intent, cfg.Commands) ? "  (NOT allowed in a chain)" : "")}");
                        if (learn && st.Source == "llm" && Understanding.Learnable(st.Intent)) Learned.Add(res.Pieces[k], st.Intent);
                    }
            }
        }
        catch (Exception ex) { sb.AppendLine("FAILED: " + ex); }
        File.WriteAllText(reportFile, sb.ToString());
        return 0;
    }

    static int SelfTest(string reportPath)
    {
        var sb = new System.Text.StringBuilder();
        int code = 0;
        try
        {
            sb.AppendLine($"Roman {typeof(Program).Assembly.GetName().Version}   exe: {Environment.ProcessPath}");
            sb.AppendLine($".NET runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}  (loaded from {Path.GetDirectoryName(typeof(object).Assembly.Location)})");
            sb.AppendLine($"English speech recognizer installed in Windows: {SpeechRecognitionEngine.InstalledRecognizers().Any(r => r.Culture.TwoLetterISOLanguageName == "en")}");
            var cfg0 = Config.Load();
            GpuGuard.Configure(cfg0.LlmGpu, cfg0.LlmModel, cfg0.WhisperModel); GpuGuard.Init();
            bool model = WhisperStt.Available(null);
            sb.AppendLine($"Whisper model present: {model}");
            if (!model) { code = 1; }
            else
            {
                var sw = Stopwatch.StartNew();
                string text = WhisperStt.TranscribeAsync(new float[16000 * 2], null, null).GetAwaiter().GetResult();
                sb.AppendLine($"Whisper loaded and ran on 2 s of silence in {sw.ElapsedMilliseconds} ms (heard: '{text}')");
                sb.AppendLine($"  Whisper runs on: {WhisperStt.Backend}   (graphics-card setting: {GpuGuard.Mode}; last test: {GpuGuard.Summary()})");
            }

            BluetoothDevices.RefreshAsync().GetAwaiter().GetResult();
            sb.AppendLine($"Bluetooth devices paired with this PC: {(BluetoothDevices.All.Count == 0 ? "none" : string.Join("; ", BluetoothDevices.All.Select(d => $"{d.Name} ({(d.Kind.Length > 0 ? d.Kind : "device")}, {(d.Connected ? "connected" : "not connected")})")))}");

            AppIndex.LoadCache();
            string music = AppleMusic.SelfCheck();
            sb.AppendLine("Apple Music: " + music);
            if (music.Contains("could not start")) code = 1;

            FolderIndex.Enabled = cfg0.UseFolderIndex; FolderIndex.Load();
            sb.AppendLine(FolderIndex.Enabled
                ? $"Folder index: {FolderIndex.Count:N0} folders{(FolderIndex.Ready ? $", listed {FolderIndex.BuiltAt:g}" : " (not listed yet: Roman lists them in the background after it starts)")}"
                : "Folder index: switched off (\"UseFolderIndex\": false)");
            var explorerWindows = ExplorerWatcher.Locations();
            sb.AppendLine($"File Explorer windows Roman can see: {explorerWindows.Count}");
            sb.AppendLine($"Windows Roman can switch to: {WindowControl.TopWindows().Count}; screens: {System.Windows.Forms.Screen.AllScreens.Length}; routines taught: {Routines.All().Count}; timers and reminders waiting: {Personal.PendingCount}");
            var calc = QuickAnswers.Try("what is 15 percent of 240");
            sb.AppendLine($"Quick answers (calculator, units, time): {(calc?.Title == "36" ? "OK" : "PROBLEM")}");
            if (calc?.Title != "36") code = 1;

            // the language model is optional; if it is installed it must load and answer
            string? llm = LlmRouter.Resolve(null);
            if (llm == null || !File.Exists(llm)) sb.AppendLine("Language model: not installed (Roman still works with its built-in rules)");
            else
            {
                var sw = Stopwatch.StartNew();
                var table = new Config().Commands;
                var act = LlmRouter.RouteAsync("it is too loud in here", LlmRouter.SafePhrases(table), null).GetAwaiter().GetResult();
                sb.AppendLine($"Language model {Path.GetFileName(llm)} loaded and answered in {sw.ElapsedMilliseconds} ms: {act.Raw}");
                sb.AppendLine($"  language model runs on: {LlmRouter.BackendNote}");
                if (act.Action != "quieter") { sb.AppendLine("  (unexpected answer for 'it is too loud in here', expected 'quieter')"); code = 1; }
            }
            foreach (var m in Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
                         .Where(m => Regex.IsMatch(m.ModuleName, @"^(whisper|ggml.*|llama|mtmd|msvcp140|vcruntime140(_1)?|vcomp140)\.dll$", RegexOptions.IgnoreCase)))
                sb.AppendLine($"  loaded: {m.FileName}");
        }
        catch (Exception ex) { sb.AppendLine("SELFTEST FAILED: " + ex); code = 1; }
        sb.AppendLine(code == 0 ? "RESULT: OK" : "RESULT: PROBLEM");
        try { File.WriteAllText(reportPath, sb.ToString()); } catch { }
        return code;
    }
}

public class Cmd
{
    public string Phrase { get; set; } = "";   // what you say
    public string Target { get; set; } = "";   // URL, exe, folder, protocol (env vars like %USERPROFILE% allowed)
    public string Args { get; set; } = "";     // optional arguments

    // true = Roman added this row itself because you open the app often (delete the row, or untick this, if you don't want it)
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Auto { get; set; }
}

public class Config
{
    public string WakeWord { get; set; } = "Hey Roman";
    public double MinConfidence { get; set; } = 0.8;         // the wake word alone: raise if it triggers by accident, lower if it misses you
    public double MinComboConfidence { get; set; } = 0.6;    // wake word + command in one breath ("Hey Roman volume 50"); Whisper double-checks the wake word
    public double MinFreeConfidence { get; set; } = 0.0;     // Windows' dictation confidence is unreliable for short phrases (reads 0.00); Whisper decides
    public double MinMatchScore { get; set; } = 0.8;         // 0-1 similarity needed to run a command from your phrase table
    public int ListenSeconds { get; set; } = 5;
    public bool EnableSearch { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;
    public bool LogRecognition { get; set; } = true;         // %APPDATA%\Roman\roman.log: what was heard, understood, and done
    public string SearchUrl { get; set; } = "https://www.google.com/search?q={0}";

    // Everything you say after the wake word is transcribed by a local Whisper model (Windows is only used to notice the wake word).
    public bool UseWhisper { get; set; } = true;
    public string WhisperModel { get; set; } = "";   // blank = ..\models\ggml-small.en.bin next to the app folder
    public string WhisperPrompt { get; set; } = "";   // extra spelling hints (your name, a domain...) on top of your app names, e.g. "example.com"

    // A small language model (llama.cpp, offline) understands natural wording the fixed rules can't ("it's too loud",
    // "launch the calculator"). It only picks ONE action from a whitelist; it never writes commands. Used only when the rules found nothing.
    public bool UseLlm { get; set; } = true;
    public string LlmModel { get; set; } = "";        // blank = the first .gguf file in ..\models\llm next to the app folder
    // Run the language model on the graphics card (about 10x faster)? "auto" = yes once a safe test passes, and not while a game or
    // video is full screen; "on" = always (no test); "off" = never, CPU only.
    public string LlmGpu { get; set; } = "auto";

    // Voice typing ("Hey Roman, voice typing") switches itself off after this many seconds without speech, so a forgotten session
    // doesn't type the television into your document.
    public int VoiceTypingIdleSeconds { get; set; } = 60;

    // "open documents": Roman lists the folders on your drives (in the background) and picks the one you mean from that list,
    // without the language model. LearnFromExplorer lets it notice which folders you open yourself in File Explorer, so that when
    // several folders share a name it learns which one you use. Both are kept on this PC only.
    public bool UseFolderIndex { get; set; } = true;
    public bool LearnFromExplorer { get; set; } = true;

    // "Hey Roman, answer this question": Roman reads the window you are in (McqWholeScreen: true = the whole screen instead), works
    // out the multiple-choice question with the language model, and shows the answer in a small window (nothing is read aloud).
    public bool McqWholeScreen { get; set; }

    // A timer or reminder that comes due shows a note on screen and plays a short chime (never speech). false = silent.
    public bool TimerSound { get; set; } = true;

    // A keyboard shortcut that does what "Hey Roman" does (beep, then listen for one command; press it again to cancel). Needs a modifier:
    // "Ctrl+Alt+R", "Ctrl+Shift+Space", "Win+F9"... "" = none. (A plain "Ctrl+R" would take Reload away from every browser.)
    public string Hotkey { get; set; } = "Ctrl+Alt+R";

    // "Roman, install Discord" finds the app (Microsoft Store first, then the Windows package catalog), tells you what it found, and waits for
    // you to say yes. false = it installs a package whose name matches exactly without asking again. Needs the internet, only for this.
    public bool InstallAsksFirst { get; set; } = true;

    // A question you ask ("who wrote Hamlet", "explain photosynthesis") is answered on screen by the built-in language model, offline.
    // true = open a web search in your browser for it instead (the old behaviour). "search for ..." / "google ..." always use the browser.
    public bool QuestionsOpenBrowser { get; set; }

    public static bool FirstRun;   // set by Load() when it had to create the config

    // Bumped when settings/commands change; older configs are upgraded once on load.
    public int Version { get; set; }
    const int CurrentVersion = 14;   // 14: QuestionsOpenBrowser; 13: InstallAsksFirst; 12: Hotkey; 6: language-model settings (UseLlm, LlmModel); 7: LlmGpu; 8: VoiceTypingIdleSeconds; 9: UseFolderIndex, LearnFromExplorer; 10: McqWholeScreen; 11: TimerSound

    // Volume, mute, Wi-Fi, Bluetooth, music and search are understood natively (IntentParser.cs), in any wording,
    // so they no longer need rows here. These are the rows earlier versions added; they are removed on upgrade,
    // but only if you never changed them (same phrase AND same target).
    static readonly (string Phrase, string Target)[] Retired =
    {
        ("wifi on", "roman:wifi-on"), ("wifi off", "roman:wifi-off"), ("turn wifi on", "roman:wifi-on"), ("turn wifi off", "roman:wifi-off"),
        ("bluetooth on", "roman:bluetooth-on"), ("bluetooth off", "roman:bluetooth-off"),
        ("turn bluetooth on", "roman:bluetooth-on"), ("turn bluetooth off", "roman:bluetooth-off"),
        ("volume up", "roman:volume-up"), ("volume down", "roman:volume-down"),
        ("mute", "roman:mute"), ("unmute", "roman:unmute"), ("mute sound", "roman:mute-toggle"),
        ("pause", "roman:media-pause"), ("play", "roman:media-play"), ("resume", "roman:media-play"),
        ("music off", "roman:media-pause"), ("music on", "roman:media-play"),
        ("next song", "roman:media-next"), ("previous song", "roman:media-previous"), ("next track", "roman:media-next"), ("go back", "roman:media-previous"),
        ("volume ten", "roman:volume-set 10"), ("volume twenty", "roman:volume-set 20"), ("volume thirty", "roman:volume-set 30"),
        ("volume forty", "roman:volume-set 40"), ("volume fifty", "roman:volume-set 50"), ("volume sixty", "roman:volume-set 60"),
        ("volume seventy", "roman:volume-set 70"), ("volume eighty", "roman:volume-set 80"), ("volume ninety", "roman:volume-set 90"),
        ("volume one hundred", "roman:volume-set 100"),
    };

    public List<Cmd> Commands { get; set; } = BaseCommands();

    static List<Cmd> BaseCommands() => new()
    {
        new Cmd { Phrase = "open google",  Target = "www.google.com" },
        new Cmd { Phrase = "open youtube", Target = "www.youtube.com" },
        new Cmd { Phrase = "open valorant",
                  Target = @"C:\Riot Games\Riot Client\RiotClientServices.exe",
                  Args = "--launch-product=valorant --launch-patchline=live" },
        new Cmd { Phrase = "open downloads", Target = @"%USERPROFILE%\Downloads" },
        new Cmd { Phrase = "open projects",  Target = @"%USERPROFILE%\Projects" },
        new Cmd { Phrase = "open discord",   Target = @"%LOCALAPPDATA%\Discord\Update.exe", Args = "--processStart Discord.exe" },
        new Cmd { Phrase = "open spotify",   Target = "spotify:" },
        new Cmd { Phrase = "open notepad",   Target = "notepad.exe" },
        new Cmd { Phrase = "lock pc",        Target = "rundll32.exe", Args = "user32.dll,LockWorkStation" },
        new Cmd { Phrase = "go to sleep",    Target = "rundll32.exe", Args = "powrprof.dll,SetSuspendState 0,1,0" },
        new Cmd { Phrase = "close chrome",   Target = "taskkill",     Args = "/IM chrome.exe /F" },
        new Cmd { Phrase = "take screenshot", Target = "ms-screenclip:" },
    };

    static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Roman");
    static readonly string FilePath = Path.Combine(Dir, "config.json");
    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static Config Load()
    {
        if (File.Exists(FilePath))
        {
            try
            {
                var existing = JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath)) ?? new Config();
                if (existing.Version < 5)   // v5: built-in controls are understood natively; drop the rows that only fed the old phrase grammar
                    existing.Commands.RemoveAll(c => Retired.Any(r =>
                        r.Phrase.Equals(c.Phrase.Trim(), StringComparison.OrdinalIgnoreCase) &&
                        r.Target.Equals(c.Target.Trim(), StringComparison.OrdinalIgnoreCase)));
                if (existing.Version < CurrentVersion)   // saving also writes the current settings into the file
                {
                    existing.Version = CurrentVersion;
                    existing.Save();
                }
                return existing;
            }
            catch { return new Config { Version = CurrentVersion }; }
        }
        var c = new Config { Version = CurrentVersion };
        c.Save();
        FirstRun = true;   // no config existed: this is a fresh install, so greet the user once
        return c;
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOpts));
    }
}

// Small rolling log so "why didn't it hear me?" can be answered from data instead of guesses.
static class Log
{
    public static bool Enabled = true;
    static readonly object gate = new();
    static readonly string file = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Roman", "roman.log");

    public static void Write(string line)
    {
        if (!Enabled) return;
        try
        {
            lock (gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                if (File.Exists(file) && new FileInfo(file).Length > 200_000)
                    File.WriteAllLines(file, File.ReadAllLines(file).TakeLast(800));
                File.AppendAllText(file, DateTime.Now.ToString("HH:mm:ss.fff  ") + line + Environment.NewLine);
            }
        }
        catch { }
    }
}

// Different tones = different feedback (no dependency on the Windows sound scheme)
static class Sfx
{
    static void Play(params (int hz, int ms)[] notes) =>
        Task.Run(() => { try { foreach (var (hz, ms) in notes) Console.Beep(hz, ms); } catch { } });

    public static void Wake()    => Play((1000, 90));               // heard "Roman"
    public static void Success() => Play((800, 80), (1200, 120));   // command ran
    public static void Fail()    => Play((350, 220));               // not understood / failed
    public static void Cancel()  => Play((700, 80), (450, 100));    // never mind / timed out
    public static void Alarm()   => Play((988, 140), (1319, 140), (988, 140), (1319, 220));   // a timer or reminder has come due
}

class RomanApp : ApplicationContext
{
    static readonly string[] Silent = { "taskkill", "rundll32", "powershell", "cmd" };
    static readonly string[] FileExt = { ".exe", ".bat", ".cmd", ".lnk", ".msc", ".cpl", ".ps1", ".msi", ".txt" };
    static readonly Regex Domain = new(@"^(www\.)?[\w-]+(\.[\w-]+)*\.[a-z]{2,}(/\S*)?$", RegexOptions.IgnoreCase);

    readonly Config cfg = Config.Load();
    readonly Control ui = new();   // used to marshal recognizer-thread events onto the UI thread
    readonly NotifyIcon tray;
    readonly System.Windows.Forms.Timer timeout = new();
    readonly System.Windows.Forms.Timer retry = new() { Interval = 5000 };
    SpeechRecognitionEngine? engine;
    Grammar? wakeG, comboFreeG, freeG;
    DateTime ignoreUntil = DateTime.MinValue;
    bool commandMode;
    Form? dashboard;
    VoiceTyper? typer;                 // voice typing is on while this exists
    readonly System.Windows.Forms.Timer typingIdle = new();
    ToolStripMenuItem? stopTypingItem;
    TimeSpan savedEndSilence, savedEndSilenceAmbiguous;
    readonly System.Windows.Forms.Timer alarmTick = new() { Interval = 1000 };   // looks once a second for a timer or reminder that has come due
    readonly List<Alarm> waitingAlarms = new();   // came due while a game or full-screen video was in front: shown when it is gone
    string? pendingTeach;                          // "remember this as study mode" was said without its steps: the next sentence is them
    PackageHit? pendingInstall;                    // Roman found the app and asked "install it?": the next sentence is the answer
    string? installing;                            // the app being installed right now (one at a time)
    bool LlmReady => cfg.UseLlm && LlmRouter.Available(cfg.LlmModel);

    public RomanApp()
    {
        _ = ui.Handle;
        Log.Enabled = cfg.LogRecognition;
        Log.Write($"---- Roman started (wake '{cfg.WakeWord}', wake>={cfg.MinConfidence}, combo>={cfg.MinComboConfidence}, {cfg.Commands.Count} table commands, whisper {(cfg.UseWhisper && WhisperStt.Available(cfg.WhisperModel) ? "on" : "OFF")}, llm {(cfg.UseLlm && LlmRouter.Available(cfg.LlmModel) ? Path.GetFileName(LlmRouter.Resolve(cfg.LlmModel)) : "OFF")}) ----");
        AppIndex.LoadCache();
        Learned.Load();
        StartFolderIndex();
        _ = BluetoothDevices.RefreshAsync().ContinueWith(_ => Log.Write($"bluetooth: {BluetoothDevices.All.Count} paired devices ({string.Join(", ", BluetoothDevices.Names)})"));
        GpuGuard.Configure(cfg.LlmGpu, cfg.LlmModel, cfg.WhisperModel);
        GpuGuard.Init();   // was Roman stopped by the graphics card last time?
        Log.Write($"graphics card for the language model: setting '{GpuGuard.Mode}', last test: {GpuGuard.Summary()}");
        _ = AppIndex.RefreshAsync().ContinueWith(_ => Log.Write($"app index: {AppIndex.Count} installed apps"));
        Task.Delay(15000).ContinueWith(_ => OnUi(WarmLlm));   // load the language model shortly after startup, once Windows has settled

        tray = new NotifyIcon { Icon = LoadTrayIcon(), Visible = true, Text = "Roman" };
        if (Config.FirstRun)
            tray.ShowBalloonTip(8000, "Roman is ready",
                $"Say \"{cfg.WakeWord}\"{(string.IsNullOrWhiteSpace(cfg.Hotkey) ? "" : $" (or press {cfg.Hotkey})")}, wait for the beep, then a command: \"volume 50\", \"mute\", \"next song\", \"open Spotify\"... " +
                "Right-click this icon for the command list.", ToolTipIcon.Info);
        var menu = new ContextMenuStrip();
        stopTypingItem = new ToolStripMenuItem("Stop voice typing", null, (_, _) => StopTyping("stopped from the tray menu")) { Visible = false };
        menu.Items.Add(stopTypingItem);
        menu.Items.Add("Dashboard", null, (_, _) => ShowDashboard());
        menu.Items.Add("Exit", null, (_, _) => Quit());
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => ShowDashboard();

        timeout.Tick += (_, _) =>
        {
            timeout.Stop();
            if (!commandMode) return;
            if (pendingInstall != null) AnswerOverlay.PresentText("Not installed", $"No answer, so Roman left {pendingInstall.Name} alone.", true, 6);
            Sfx.Cancel(); GoIdle();
        };
        retry.Tick += (_, _) => StartEngine();
        typingIdle.Tick += (_, _) => StopTyping($"nothing said for {typingIdle.Interval / 1000} seconds");
        alarmTick.Tick += (_, _) => CheckAlarms();
        alarmTick.Start();
        StartHotkey();

        ApplyStartup();
        StartEngine();
        if (TestHooks.StartTypingAtLaunch) Task.Delay(2500).ContinueWith(_ => OnUi(StartTyping));
        if (TestHooks.Say is string sentences)
            _ = Task.Run(async () =>
            {
                await Task.Delay(3000);
                foreach (var sentence in sentences.Split(";;", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    OnUi(() => { _ = ActOnSaid(sentence, true); });
                    await Task.Delay(TestHooks.SayGap * 1000);
                }
            });
    }

    // The logo, at the size the tray wants (falls back to a stock icon if the resource is missing).
    static Icon LoadTrayIcon()
    {
        try
        {
            using var s = typeof(RomanApp).Assembly.GetManifestResourceStream("roman.ico");
            if (s != null) return new Icon(s, SystemInformation.SmallIconSize);
        }
        catch { }
        return SystemIcons.Application;
    }

    // ---------- engine ----------
    bool warnedNoEnglish;

    static SpeechRecognitionEngine CreateEngine()
    {
        var all = SpeechRecognitionEngine.InstalledRecognizers();
        var pick = new[] { "en-IN", "en-US" }
                       .Select(n => all.FirstOrDefault(r => r.Culture.Name == n))
                       .FirstOrDefault(r => r != null)
                   ?? all.FirstOrDefault(r => r.Culture.TwoLetterISOLanguageName == "en");
        return pick != null ? new SpeechRecognitionEngine(pick) : new SpeechRecognitionEngine();
    }

    void StartEngine()
    {
        retry.Stop();
        // Roman needs one English speech recognizer from Windows to notice the wake word
        if (!SpeechRecognitionEngine.InstalledRecognizers().Any(r => r.Culture.TwoLetterISOLanguageName == "en"))
        {
            tray.Text = "Roman - needs an English speech pack";
            if (!warnedNoEnglish)
            {
                warnedNoEnglish = true;
                Log.Write("no English speech recognizer installed in Windows");
                tray.ShowBalloonTip(15000, "Roman can't start listening",
                    "Windows has no English speech recognizer. Open Settings > Time & language > Language & region, add English (United States), " +
                    "and install its Speech feature. Roman will start by itself once it is there.", ToolTipIcon.Warning);
            }
            retry.Start();
            return;
        }
        try
        {
            engine?.Dispose();
            engine = CreateEngine();
            if (TestHooks.Active) TestHooks.AttachTo(engine); else engine.SetInputToDefaultAudioDevice();
            engine.SpeechRecognized += (_, e) => OnUi(() => Handle(e.Result));
            engine.SpeechRecognitionRejected += (_, e) =>
            {
                var rejected = e.Result;
                string heard = rejected?.Text ?? "", conf = (rejected?.Confidence ?? 0).ToString("0.00");
                OnUi(() =>
                {
                    if (typer != null) { if (rejected?.Audio != null) AddToTyper(rejected); return; }   // voice typing: Whisper writes down whatever Windows could not
                    if (commandMode || heard.Length > 0)
                        Log.Write($"{(commandMode ? "command" : "idle   ")} engine-rejected '{heard}' conf={conf}");
                    if (commandMode && DateTime.Now >= ignoreUntil)
                    {
                        // Windows gave up on this phrase, but the audio is still there: let Whisper listen to it
                        if (rejected?.Audio != null) _ = UnderstandAsync(rejected, false);
                        else Unclear();
                    }
                });
            };
            engine.RecognizerUpdateReached += (_, _) =>
            {
                try { BuildGrammars(); OnUi(() => { if (typer != null) StopTyping("settings were saved"); else GoIdle(); }); }
                catch (Exception ex) { OnUi(() => Balloon("Grammar error: " + ex.Message)); }
            };
            BuildGrammars();
            GoIdle();
            engine.RecognizeAsync(RecognizeMode.Multiple);
        }
        catch (Exception ex)
        {
            Log.Write($"        speech engine could not start ({ex.GetType().Name}: {ex.Message}); trying again in 5 s");
            tray.Text = "Roman - no mic, retrying";
            retry.Start();   // at login the audio device may not be ready yet
        }
    }

    void BuildGrammars()
    {
        var e = engine!;
        e.UnloadAllGrammars();
        var cul = e.RecognizerInfo.Culture;
        GrammarBuilder G(string s) => new(s) { Culture = cul };

        // Windows only has to notice the wake word. What you SAY is captured as free speech (audio) and understood
        // by Whisper + IntentParser, so there is no phrase list for Windows to choke on, however many commands you add.
        wakeG = new Grammar(G(cfg.WakeWord)) { Name = "wake" };

        var combo = G(cfg.WakeWord);          // "<wake word> ..." in one breath
        combo.AppendDictation();
        comboFreeG = new Grammar(combo) { Name = "combofree" };

        freeG = new DictationGrammar { Name = "free" };   // anything, after the wake beep

        e.LoadGrammar(wakeG); e.LoadGrammar(comboFreeG); e.LoadGrammar(freeG);
    }

    // ---------- the keyboard shortcut ----------
    HotkeyListener? hotkey;

    void StartHotkey()
    {
        string spec = TestHooks.Active ? Environment.GetEnvironmentVariable("ROMAN_TEST_HOTKEY") ?? "" : cfg.Hotkey;   // a test copy must not fight the real Roman for the key
        if (string.IsNullOrWhiteSpace(spec)) return;
        hotkey = new HotkeyListener();
        hotkey.Pressed += () => OnUi(OnHotkey);
        if (hotkey.Register(spec, out string error)) Log.Write($"hotkey: {spec} calls Roman");
        else
        {
            Log.Write("hotkey: " + error);
            tray.ShowBalloonTip(8000, "Roman's keyboard shortcut didn't start", $"Roman couldn't take {spec}: {error} Change \"Hotkey\" in config.json (or set it to \"\").", ToolTipIcon.Warning);
            hotkey.Dispose(); hotkey = null;
        }
    }

    // the same as saying "Hey Roman": a beep, then one command. Again while listening = never mind; while voice typing = stop typing.
    void OnHotkey()
    {
        Log.Write("hotkey pressed");
        if (typer != null) { StopTyping("you pressed the hotkey"); return; }
        if (commandMode) { Sfx.Cancel(); ignoreUntil = DateTime.Now.AddMilliseconds(500); GoIdle(); return; }
        if (engine == null) { Balloon("Roman can't listen right now (no microphone or speech engine)."); return; }
        if (ignoreUntil > DateTime.Now.AddSeconds(2)) { Log.Write("        still busy with the last request, hotkey ignored"); return; }
        WarmLlm();
        GoCommand();
    }

    // ---------- state ----------
    void SetMode(bool command)
    {
        commandMode = command;
        foreach (var g in new[] { wakeG, comboFreeG }) if (g != null) g.Enabled = !command;
        if (freeG != null) freeG.Enabled = command;
        tray.Text = command ? "Roman - listening..." : "Roman - idle";
    }

    void GoIdle() { timeout.Stop(); pendingTeach = null; pendingInstall = null; SetMode(false); }

    void GoCommand()
    {
        ignoreUntil = DateTime.Now.AddMilliseconds(400);   // don't hear our own beep
        Sfx.Wake();
        SetMode(true);
        timeout.Interval = Math.Max(2, cfg.ListenSeconds) * 1000;
        timeout.Stop(); timeout.Start();
    }

    string? pendingSaid;   // a sentence the language model worked out; remembered if it runs OK
    Intent current;        // what is being run right now

    void Finish(bool ok)
    {
        Log.Write($"        result: {(ok ? "ran OK" : "FAILED to run / unknown command")}");
        if (ok)
        {
            if (pendingSaid != null) { Learned.Add(pendingSaid, current); Log.Write($"        remembered '{Learned.Key(pendingSaid)}'"); }
            if (current.Kind == IntentKind.App) NoteAppUse(current.Arg);
        }
        pendingSaid = null; current = default;
        if (ok) Sfx.Success(); else Sfx.Fail();
        ignoreUntil = DateTime.Now.AddMilliseconds(1500);  // cooldown so speaker audio doesn't re-trigger
        GoIdle();
    }

    // ---------- handling ----------
    void OnUi(Action a) { try { ui.BeginInvoke(a); } catch { } }

    void Handle(RecognitionResult r)
    {
        if (typer != null) { if (r.Grammar.Name == "free") AddToTyper(r); return; }   // voice typing: every phrase is text
        if (DateTime.Now < ignoreUntil) return;
        string name = r.Grammar.Name;
        float min = (float)(name == "combofree" ? cfg.MinComboConfidence : name == "free" ? cfg.MinFreeConfidence : cfg.MinConfidence);
        string mode = commandMode ? "command" : "idle   ";
        if (r.Confidence < min)
        {
            Log.Write($"{mode} {name,-9} '{r.Text}' conf={r.Confidence:0.00} < {min:0.00}  -> too low, ignored");
            return;
        }
        Log.Write($"{mode} {name,-9} '{r.Text}' conf={r.Confidence:0.00} >= {min:0.00}  -> accepted");

        switch (name)
        {
            case "wake":      WarmLlm(); GoCommand(); break;
            case "free":      _ = UnderstandAsync(r, false); break;
            case "combofree": WarmLlm(); _ = UnderstandAsync(r, true); break;
        }
    }

    // nothing usable was heard: say so, but stay listening until the window runs out
    void Unclear()
    {
        Log.Write("        not understood");
        Sfx.Fail();
        ignoreUntil = DateTime.Now.AddMilliseconds(600);
        if (commandMode) { timeout.Stop(); timeout.Start(); tray.Text = "Roman - listening..."; }
    }

    // a row of your phrase table
    async Task<bool> ExecuteRow(string phrase)
    {
        var c = cfg.Commands.FirstOrDefault(x => x.Phrase.Trim().Equals(phrase, StringComparison.OrdinalIgnoreCase));
        if (c != null && c.Target.TrimStart().StartsWith("roman:", StringComparison.OrdinalIgnoreCase)) return await RunBuiltIn(c.Target.Trim()[6..]);
        return c != null && Launch(c.Target, c.Args);
    }

    async Task<bool> RunBuiltIn(string spec)
    {
        try { return await SystemControl.Run(spec); }   // await resumes on the UI thread
        catch (Exception ex) { Balloon($"Couldn't do it: {ex.Message}"); return false; }
    }

    // Does one thing (no beeps, no going back to idle: the caller does that). Used for a single request, for each piece of a chain
    // and for each step of a routine.
    async Task<bool> PerformAsync(Intent intent)
    {
        switch (intent.Kind)
        {
            case IntentKind.Search: return !string.IsNullOrWhiteSpace(intent.Arg) && Launch(cfg.SearchUrl.Replace("{0}", Uri.EscapeDataString(intent.Arg)), "");
            case IntentKind.System: return await RunBuiltIn(intent.Arg);
            case IntentKind.Table: return await ExecuteRow(intent.Arg.ToLowerInvariant());
            case IntentKind.App: return LaunchApp(intent.Arg);
            case IntentKind.Folder: return OpenFolder(intent.Arg);
            case IntentKind.Screen: return await AnswerScreenQuestion();
            case IntentKind.Clipboard: return await RunClipboardTool(intent.Arg);
            case IntentKind.Quick: return ShowQuick(intent.Arg);
            case IntentKind.Memo: return ShowMemo(intent.Arg);
            case IntentKind.Selection: return await RunSelectionTool(intent.Arg);
            case IntentKind.ScreenText: return await CopyScreenText(intent.Arg);
            case IntentKind.Window: return RunWindow(intent.Arg);
            case IntentKind.Routine: return await RoutineAction(intent.Arg);
            case IntentKind.Install: return await StartInstall(intent.Arg);
            case IntentKind.Ask: return await AskModel(intent.Arg);
            default: return false;
        }
    }

    // Spelling hints for Whisper: the app names from "open ..." rows (so "Valorant" doesn't come out as "Mallorant"),
    // the radios, and any extra words from the WhisperPrompt setting.
    string Hints()
    {
        var words = new List<string>();
        // your own rows first, then rows Roman added itself; a long list slows Whisper down, so only the first 30 names
        foreach (var c in cfg.Commands.OrderBy(c => c.Auto).Take(30))
        {
            var m = Regex.Match(c.Phrase.Trim(), @"^(?:open|launch|start|run|close|quit)\s+(.+)$", RegexOptions.IgnoreCase);
            if (m.Success) words.Add(char.ToUpperInvariant(m.Groups[1].Value[0]) + m.Groups[1].Value[1..]);
        }
        words.Add("Wi-Fi"); words.Add("Bluetooth");
        words.Add("MCQ"); words.Add("answer this question");   // so that "answer this MCQ" is not heard as "on to this empty"
        if (AppleMusic.Installed) words.Add("Apple Music");   // "open Apple Music and play ..."
        words.AddRange(BluetoothDevices.Names.Take(8));   // so "HK Onyx Studio 5" is not heard as "H K Onyx studio 5"
        words.AddRange(FolderIndex.TopNames(5));          // the folders you open most, so Whisper spells them right
        if (!string.IsNullOrWhiteSpace(cfg.WhisperPrompt)) words.Add(cfg.WhisperPrompt.Trim());
        return string.Join(", ", words.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    // With unclear audio Whisper can parrot its spelling hints back; that is not something you said.
    bool IsHintEcho(string heard)
    {
        var hintTokens = new HashSet<string>(CommandMatcher.Normalize(Hints()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var toks = CommandMatcher.Normalize(heard).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return toks.Length >= 3 && toks.All(hintTokens.Contains);
    }

    // Everything you say after the wake word ends up here: Whisper transcribes it, IntentParser decides what it means.
    async Task UnderstandAsync(RecognitionResult r, bool viaWake)
    {
        string heard = (r.Text ?? "").Trim();   // Windows' own transcript: only used if Whisper isn't installed
        bool whisper = cfg.UseWhisper && WhisperStt.Available(cfg.WhisperModel);
        if (whisper)
        {
            try
            {
                var samples = WhisperStt.ToSamples(r.Audio);   // read the audio now, on the UI thread
                if (samples == null) { if (!viaWake) Unclear(); return; }
                if (samples.Length < 16000 * 0.4) { Log.Write("        too short to be speech, ignored"); return; }   // a click or bump
                timeout.Stop();
                ignoreUntil = DateTime.Now.AddSeconds(15);   // don't react to anything while Whisper works
                tray.Text = "Roman - thinking...";
                var sw = System.Diagnostics.Stopwatch.StartNew();
                heard = (await WhisperStt.TranscribeAsync(samples, cfg.WhisperModel, Hints())).Trim();
                Log.Write($"        whisper heard '{LogSafe(heard)}' ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                Log.Write("        whisper failed: " + ex.Message);
                Balloon("Whisper failed: " + ex.Message);
                ignoreUntil = DateTime.Now.AddMilliseconds(300);
                if (commandMode || viaWake) Unclear();
                return;
            }
        }

        heard = Regex.Replace(heard, @"\[[^\]]*\]|\([^)]*\)", " ").Trim();   // "(keyboard clicking)" and similar annotations
        string said;
        if (viaWake)
        {
            // Whisper must hear the wake word too (this is what stops "hey Ramon ..." from counting)
            if (!CommandMatcher.StartsWithWake(heard, cfg.WakeWord, out said))
            {
                Log.Write("        transcript doesn't start with the wake word, ignored");
                ignoreUntil = DateTime.Now.AddMilliseconds(300);
                if (commandMode) { timeout.Stop(); timeout.Start(); }
                return;
            }
        }
        else said = CommandMatcher.Clean(heard, cfg.WakeWord);   // you may repeat the wake word out of habit

        if (said.Trim(' ', '.', ',', '?', '!').Length == 0 || IsHintEcho(said))
        {
            // just the wake word (or noise): behave as if only the wake word was heard
            if (viaWake) GoCommand(); else Unclear();
            return;
        }
        await ActOnSaid(said, viaWake);
    }

    // What was said (as text, wake word removed) -> understand it -> do it. Also what the test switch ROMAN_TEST_SAY feeds.
    async Task ActOnSaid(string said, bool viaWake)
    {
        // "remember this as study mode" was said without the steps: this sentence is them
        if (pendingTeach != null)
        {
            string name = pendingTeach; pendingTeach = null;
            if (Regex.IsMatch(IntentParser.Prep(said), @"^(never ?mind|cancel|forget it|stop listening)$")) { Sfx.Cancel(); GoIdle(); return; }
            timeout.Stop(); ignoreUntil = DateTime.Now.AddSeconds(60);
            Finish(await TeachRoutine(name, said));
            return;
        }

        // "install Discord?" "yes": the answer to Roman's question
        if (pendingInstall != null)
        {
            var hit = pendingInstall; pendingInstall = null;
            timeout.Stop();
            if (Regex.IsMatch(said, @"^\W*(?:yes|yeah|yep|yup|sure|ok(?:ay)?|go ahead|do it|install(?: it)?|confirm|proceed|please do|yes please|sounds good|alright)\W*$", RegexOptions.IgnoreCase))
            {
                Sfx.Success(); ignoreUntil = DateTime.Now.AddMilliseconds(1500); GoIdle();
                _ = DoInstall(hit);
            }
            else { Sfx.Cancel(); ignoreUntil = DateTime.Now.AddMilliseconds(1000); GoIdle(); AnswerOverlay.PresentText("Not installed", $"Roman left {hit.Name} alone.", true, 6); }
            return;
        }

        // learned sentences -> rules/table/apps -> (only if still nothing) the language model; several things in a row are taken one by one
        bool llmReady = LlmReady;
        var res = await Understanding.ResolveAsync(said, cfg, llmReady, () =>
        {
            timeout.Stop();
            ignoreUntil = DateTime.Now.AddSeconds(30);   // stay deaf while it works
            tray.Text = "Roman - thinking harder...";
        });
        var intent = res.Intent;
        Log.Write($"        understood [{res.Source}]: {intent.Kind} '{LogArg(intent)}'  ({intent.Why})");
        if (res.Act is LlmAction act) Log.Write($"        llm ({act.Ms} ms): {act.Raw}");
        if (res.Error != null) Log.Write("        llm failed: " + res.Error);
        pendingSaid = res.Source == "llm" && Understanding.Learnable(intent) ? said : null;   // remembered once it has actually worked
        current = intent;
        ignoreUntil = DateTime.Now.AddMilliseconds(300);
        switch (intent.Kind)
        {
            case IntentKind.Forget:
                string? gone = Learned.ForgetLast();
                Log.Write(gone != null ? $"        forgot '{gone}'" : "        nothing to forget");
                if (gone != null) Sfx.Success(); else Sfx.Fail();
                ignoreUntil = DateTime.Now.AddMilliseconds(1000); current = default; GoIdle(); break;
            case IntentKind.Cancel: Sfx.Cancel(); ignoreUntil = DateTime.Now.AddMilliseconds(800); GoIdle(); break;
            case IntentKind.Dictate: current = default; StartTyping(); break;
            case IntentKind.Chain: current = default; pendingSaid = null; await RunChain(res); break;
            case IntentKind.None:
                if (viaWake) { Sfx.Fail(); SetMode(true); timeout.Interval = Math.Max(2, cfg.ListenSeconds) * 1000; timeout.Stop(); timeout.Start(); Log.Write("        not understood; still listening"); }
                else Unclear();
                break;
            default:
                // actions that take time keep Roman from hearing itself while they run
                if (intent.Kind is IntentKind.Screen or IntentKind.Clipboard or IntentKind.Selection or IntentKind.ScreenText or IntentKind.Routine) timeout.Stop();
                bool ok;
                try { ok = await PerformAsync(intent); }
                catch (Exception ex) { Log.Write($"        {intent.Kind} failed: {ex.Message}"); Balloon("Couldn't do that: " + ex.Message); ok = false; }
                if (pendingTeach != null || pendingInstall != null) { current = default; pendingSaid = null; break; }   // still listening: for the steps, or for "yes"
                Finish(ok);
                break;
        }
    }

    // What a log line may say about a request: the words of a note, a reminder, a list item, a reply or a routine are private
    static string LogArg(Intent i) => i.Kind switch
    {
        IntentKind.Memo => i.Arg.Split('|')[0],
        IntentKind.Routine => i.Arg.Split('|')[0],
        IntentKind.Clipboard when i.Arg.StartsWith("reply", StringComparison.Ordinal) => i.Arg.Split(':')[0],
        IntentKind.Quick => i.Arg.Split('\u001f')[0],
        IntentKind.Ask => "",
        _ => i.Arg,
    };

    // what Whisper heard, for the log: not when it was a note, a reminder, a list item, a routine or a reply (see above)
    string LogSafe(string heard)
    {
        try
        {
            string said = CommandMatcher.Clean(heard, cfg.WakeWord);
            if (!cfg.QuestionsOpenBrowser && IntentParser.QuestionText(said) != null && IntentParser.ParseRules(said, cfg.Commands, false, 1).Kind == IntentKind.None) return "(a question - not logged)";
            string? memo = Personal.Parse(said, DateTime.Now)?.Split('|')[0];
            if (memo is "note" or "todo-add" or "todo-done" or "todo-remove" or "remind" or "need-time" or "timer") return "(a note, reminder or list item - not logged)";
            if (Routines.Parse(said)?.Split('|')[0] is "teach" or "teach-name") return "(teaching a routine - not logged)";
            if (IntentParser.ParseRules(said, cfg.Commands, false, 1).Kind == IntentKind.Clipboard && Regex.IsMatch(said, @"\b(?:reply|response)\b", RegexOptions.IgnoreCase)) return "(a reply - not logged)";
        }
        catch { }
        return heard;
    }

    // ---------- several things in a row ----------

    // "open Spotify, then set the volume to 30, then connect the Onyx": the pieces one after the other
    async Task RunChain(Resolved res)
    {
        timeout.Stop();
        ignoreUntil = DateTime.Now.AddSeconds(180);   // stay deaf while it works
        tray.Text = "Roman - doing several things...";
        var steps = res.Steps!; var pieces = res.Pieces!;
        var failed = new List<string>(); int done = 0; bool typingNext = false;
        for (int i = 0; i < steps.Count; i++)
        {
            var step = steps[i]; var intent = step.Intent;
            string label = pieces[i];
            if (intent.Kind == IntentKind.None) { failed.Add($"\"{label}\" (not understood)"); continue; }
            if (intent.Kind == IntentKind.Dictate)
            {
                if (i == steps.Count - 1) { typingNext = true; done++; } else failed.Add("voice typing has to be the last thing");
                continue;
            }
            if (!Chain.Allowed(intent, cfg.Commands)) { failed.Add($"\"{label}\" (not allowed in a chain)"); continue; }
            Log.Write($"        step {i + 1}/{steps.Count} [{step.Source}]: {intent.Kind} '{LogArg(intent)}'  ({intent.Why})");
            bool ok;
            try { ok = await PerformAsync(intent); }
            catch (Exception ex) { Log.Write($"        step {i + 1} failed: {ex.Message}"); Balloon("Couldn't do that: " + ex.Message); ok = false; }
            if (ok)
            {
                done++;
                if (step.Source == "llm" && Understanding.Learnable(intent)) { Learned.Add(pieces[i], intent); }
                if (intent.Kind == IntentKind.App) NoteAppUse(intent.Arg);
                if (intent.Kind is IntentKind.App or IntentKind.Table or IntentKind.Folder) await Task.Delay(1200);   // let the window appear before the next step
            }
            else failed.Add($"\"{label}\"");
        }
        Log.Write($"        chain: {done} of {steps.Count} done" + (failed.Count > 0 ? ", " + failed.Count + " didn't work" : ""));
        if (failed.Count > 0) tray.ShowBalloonTip(6000, $"Roman did {done} of {steps.Count}", "Didn't work: " + string.Join("; ", failed), ToolTipIcon.Warning);
        pendingSaid = null; current = default;
        if (typingNext) { StartTyping(); return; }
        Finish(failed.Count == 0);
    }

    // ---------- voice typing ----------

    // "Hey Roman, voice typing": until "Roman stop" (or a minute of silence, or the tray menu), every phrase you say is typed
    // into the window that has the focus. The wake word is not listened for meanwhile - all speech is text.
    void StartTyping()
    {
        if (typer != null) return;
        timeout.Stop();
        if (!cfg.UseWhisper || !WhisperStt.Available(cfg.WhisperModel))
        {
            Balloon("Voice typing needs Roman's Whisper speech model, and it isn't installed.");
            Sfx.Fail(); GoIdle(); return;
        }
        if (!WhisperStt.Loaded) _ = WhisperStt.WarmAsync(cfg.WhisperModel);   // so the first phrase isn't slow if Whisper was asleep
        typer = new VoiceTyper(
            samples => WhisperStt.TranscribeAsync(samples, cfg.WhisperModel, null),
            TestHooks.TypeSink != null ? TestHooks.WriteTyped : TextInput.Type,
            TestHooks.TypeSink != null ? () => false : TextInput.ForegroundIsElevated,
            why => OnUi(() => StopTyping(why)),
            msg => OnUi(() => Balloon(msg)),
            TestHooks.TypeSink != null ? TestHooks.EraseTyped : TextInput.Backspace,
            ReplyForTyper);
        typer.Activity += () => OnUi(RestartTypingIdle);
        SetMode(true);   // Windows' free-speech listener on, wake word off
        try
        {
            // keep one sentence in one piece: Windows normally ends a phrase after a very short pause, and Whisper then punctuates it as a sentence
            savedEndSilence = engine!.EndSilenceTimeout; savedEndSilenceAmbiguous = engine.EndSilenceTimeoutAmbiguous;
            engine.EndSilenceTimeout = TimeSpan.FromSeconds(VoiceTypingPause);
            engine.EndSilenceTimeoutAmbiguous = TimeSpan.FromSeconds(VoiceTypingPause);
        }
        catch (Exception ex) { Log.Write("        voice typing: couldn't change the pause length: " + ex.Message); }
        tray.Text = "Roman - voice typing (say Roman stop)";
        if (stopTypingItem != null) stopTypingItem.Visible = true;
        ignoreUntil = DateTime.Now.AddMilliseconds(700);   // not our own beep
        Sfx.Success();
        RestartTypingIdle();
        Log.Write("        voice typing started (what you say is typed, never logged)");
    }

    // how long a pause (seconds) ends a phrase while typing
    const double VoiceTypingPause = 0.8;

    // "reply to this" while typing: a reply to the message on the clipboard, written by the model, which the typer then types
    async Task<string?> ReplyForTyper(string instruction)
    {
        if (!LlmReady) { OnUi(() => Balloon("Replies need Roman Brain (the language model), and it isn't installed or is switched off.")); return null; }
        string? message = null;
        try { message = (string?)ui.Invoke(new Func<string?>(ClipboardTools.ReadText)); } catch { }   // the clipboard belongs to the UI thread
        var r = await ClipboardTools.ReplyAsync(message, instruction, cfg);
        Log.Write($"        voice typing: reply to the clipboard {(r.Ok ? $"written ({r.Text.Length} characters)" : "failed: " + r.Message)}");   // never the words
        if (!r.Ok) { OnUi(() => Balloon(r.Message)); return null; }
        return r.Text;
    }

    void RestartTypingIdle()
    {
        typingIdle.Stop();
        if (typer == null) return;
        typingIdle.Interval = Math.Max(TestHooks.Active ? 3 : 10, TestHooks.IdleSeconds ?? cfg.VoiceTypingIdleSeconds) * 1000;
        typingIdle.Start();
    }

    void AddToTyper(RecognitionResult r)
    {
        if (typer == null || DateTime.Now < ignoreUntil) return;
        var samples = WhisperStt.ToSamples(r.Audio);   // read the audio now, on the UI thread
        if (samples == null || samples.Length < 16000 * 0.4) return;   // a click or a breath
        typer.Add(samples);
        RestartTypingIdle();
    }

    void StopTyping(string reason)
    {
        var t = typer;
        if (t == null) return;
        typer = null;
        typingIdle.Stop();
        t.Cancel();
        try { engine!.EndSilenceTimeout = savedEndSilence; engine.EndSilenceTimeoutAmbiguous = savedEndSilenceAmbiguous; } catch { }
        if (stopTypingItem != null) stopTypingItem.Visible = false;
        Log.Write($"        voice typing ended ({reason}): {t.Phrases} phrases, {t.Characters} characters typed");
        Sfx.Cancel();
        ignoreUntil = DateTime.Now.AddMilliseconds(1500);   // the beep, and the end of your last word
        GoIdle();
    }

    // Load the speech model and the language model in the background (while you are still speaking), so the first request doesn't wait for them.
    void WarmLlm()
    {
        BluetoothDevices.RefreshIfStale(TimeSpan.FromMinutes(2));   // keep the paired-device list (and what is connected) fresh

        if (cfg.UseWhisper && !WhisperStt.Loaded && WhisperStt.Available(cfg.WhisperModel)) _ = WhisperStt.WarmAsync(cfg.WhisperModel);
        if (!cfg.UseLlm || LlmRouter.Loaded || !LlmRouter.Available(cfg.LlmModel)) return;
        _ = LlmRouter.WarmAsync(LlmRouter.SafePhrases(cfg.Commands), cfg.LlmModel);
    }

    // An app you open often becomes a row in your table ("open calculator"): faster to find and spelled right when Roman listens.
    void NoteAppUse(string launch)
    {
        string? name = AppIndex.NameOf(launch);
        if (string.IsNullOrEmpty(name) || !Learned.NoteAppUse(name, launch)) return;
        string phrase = "open " + name.ToLowerInvariant();
        if (cfg.Commands.Any(c => c.Phrase.Trim().Equals(phrase, StringComparison.OrdinalIgnoreCase) ||
                                  c.Target.Trim().Equals(launch, StringComparison.OrdinalIgnoreCase))) return;
        cfg.Commands.Add(new Cmd { Phrase = phrase, Target = launch, Auto = true });
        cfg.Save();
        Log.Write($"        learned: you open {name} often, added the row '{phrase}'");
        tray.ShowBalloonTip(4000, "Roman learned something", $"You open {name} often, so \"{phrase}\" is now one of your commands.", ToolTipIcon.Info);
    }

    // ---------- the question on the screen ----------

    // Reads the window you are in, lets the language model work out the multiple-choice question, and shows and says the answer.
    async Task<bool> AnswerScreenQuestion()
    {
        if (!LlmReady)
        {
            Balloon("Answering questions needs Roman Brain (the language model), and it isn't installed or is switched off.");
            return false;
        }
        timeout.Stop();
        ignoreUntil = DateTime.Now.AddSeconds(90);   // stay deaf while it reads and thinks
        tray.Text = "Roman - reading the screen...";
        McqAnswer answer;
        try { answer = await Mcq.AnswerAsync(cfg); }
        catch (Exception ex)
        {
            Log.Write("        screen question failed: " + ex.Message);
            Balloon("Couldn't answer: " + ex.Message);
            return false;
        }
        AnswerOverlay.Present(answer);
        return answer.Found;
    }

    // ---------- the clipboard ----------

    // Works on the text on the clipboard (see ClipboardTools), puts the result back on it and shows it. The text is never logged.
    async Task<bool> RunClipboardTool(string op)
    {
        timeout.Stop();
        ignoreUntil = DateTime.Now.AddSeconds(90);   // stay deaf while the model writes
        tray.Text = "Roman - working on the clipboard...";
        ClipResult r;
        try { r = await ClipboardTools.RunAsync(op, cfg); }   // the clipboard must be used on this (UI) thread, and it is: the await returns here
        catch (Exception ex)
        {
            Log.Write($"        clipboard {op.Split(':')[0]} failed: " + ex.Message);
            Balloon("Couldn't do that: " + ex.Message);
            return false;
        }
        Log.Write($"        clipboard {op.Split(':')[0]}: {(r.Ok ? $"done ({r.Chars} characters)" : r.Title)}");   // never the text
        AnswerOverlay.PresentText(r.Title, r.Body, r.Ok);
        if (r.Ok && op.StartsWith("reply+paste", StringComparison.Ordinal))
        {
            await Task.Delay(250);
            if (!await SelectionTools.PasteAsync()) Balloon("Roman couldn't paste into this window. The reply is on the clipboard: press Ctrl+V.");
        }
        return r.Ok;
    }

    // ---------- the text you have selected ----------

    // "fix this", "translate this to Hindi": the selected text is replaced in the window you are in (see SelectionTools). Never logged.
    async Task<bool> RunSelectionTool(string op)
    {
        timeout.Stop();
        ignoreUntil = DateTime.Now.AddSeconds(90);
        tray.Text = "Roman - working on the selected text...";
        SelResult r;
        try { r = await SelectionTools.RunAsync(op, cfg); }
        catch (Exception ex)
        {
            Log.Write($"        selection {op.Split(':')[0]} failed: " + ex.Message);
            Balloon("Couldn't do that: " + ex.Message);
            return false;
        }
        Log.Write($"        selection {op.Split(':')[0]}: {(r.Ok ? $"done ({r.Chars} characters)" : r.Title)}");
        AnswerOverlay.PresentText(r.Title, r.Body, r.Ok, r.Ok ? 12 : 20);
        return r.Ok;
    }

    // ---------- the text on the screen ----------

    // "copy the text from my screen": read the window (or screen), keep its lines and paragraphs, put it on the clipboard
    async Task<bool> CopyScreenText(string arg)
    {
        timeout.Stop();
        ignoreUntil = DateTime.Now.AddSeconds(90);
        tray.Text = "Roman - reading the screen...";
        var p = arg.Split(';');
        try
        {
            var r = await ScreenText.ReadAsync(cfg, p[0], p.Length > 1 && p[1] == "screen");
            Log.Write($"        screen text: {(r.Ok ? $"{r.Text.Length} characters from the {r.Where}" : "nothing found")} ({r.Ms} ms)");   // never the text
            if (!r.Ok) { AnswerOverlay.PresentText("I couldn't read any text", "There was no readable text on the " + r.Where + ".", false); return false; }
            ClipboardTools.Put(r.Text);
            string body = r.Text.Length > 1200 ? r.Text[..1200] + "\n..." : r.Text;
            AnswerOverlay.PresentText($"Copied {r.Text.Length:N0} characters from the {r.Where}", body, true, 20);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("        screen text failed: " + ex.Message);
            Balloon("Couldn't read the screen: " + ex.Message);
            return false;
        }
    }

    // ---------- quick answers, timers, notes ----------

    bool ShowQuick(string arg)
    {
        var p = arg.Split('\u001f');
        bool ok = p.Length < 3 || p[2] == "1";
        AnswerOverlay.PresentBig(p[0], p.Length > 1 ? p[1] : "", ok, 30);
        return ok;
    }

    bool ShowMemo(string op)
    {
        var a = Personal.Execute(op, DateTime.Now);
        AnswerOverlay.PresentText(a.Title, a.Body, a.Ok, a.Body.Length > 120 ? 25 : 12);
        return a.Ok;
    }

    // once a second: has a timer or reminder come due?
    void CheckAlarms()
    {
        try
        {
            var due = Personal.TakeDue(DateTime.Now);
            if (due.Count > 0 || waitingAlarms.Count > 0)
            {
                bool busy = GpuGuard.FullScreenAppRunning();
                foreach (var a in due) { waitingAlarms.Add(a); if (cfg.TimerSound) Sfx.Alarm(); Log.Write($"        {a.Kind} came due"); }   // the words of a reminder are never logged
                if (!busy)
                {
                    foreach (var a in waitingAlarms)
                    {
                        string late = DateTime.Now - a.Due > TimeSpan.FromMinutes(2) ? $"\n(was due at {a.Due:h:mm tt})" : "";
                        AnswerOverlay.PresentText(a.Kind == "timer" ? "Timer finished" : "Reminder", (a.Text.Length > 0 ? a.Text : a.Kind == "timer" ? "Your timer is up." : "") + late, true, 0);
                    }
                    waitingAlarms.Clear();
                }
            }
        }
        catch (Exception ex) { Log.Write("        alarm check failed: " + ex.Message); }
    }

    // ---------- questions ----------

    // "who wrote Hamlet": the built-in model answers on screen. Offline, so it knows what it was trained on and nothing newer.
    async Task<bool> AskModel(string question)
    {
        timeout.Stop(); ignoreUntil = DateTime.Now.AddSeconds(90);
        tray.Text = "Roman - thinking...";
        if (!LlmReady)
        {
            Launch(cfg.SearchUrl.Replace("{0}", Uri.EscapeDataString(question)), "");   // no model installed: the web is all there is
            return true;
        }
        string answer;
        try
        {
            string raw = await LlmRouter.GenerateAsync(
                "You are Roman, an assistant built into the user's Windows PC. You run offline: you have no internet and no clock. Answer the user's question " +
                "directly and briefly, in at most five short lines of plain text (no headings, no markdown symbols). If it needs live information (news, weather, " +
                "prices, scores, today's date or events) or you are not sure of the answer, say that in one sentence instead of guessing.",
                question, 300, LlmRouter.SafePhrases(cfg.Commands), cfg.LlmModel);
            answer = raw.Trim().Replace("**", "");
        }
        catch (Exception ex)
        {
            Log.Write("        question failed: " + ex.Message);
            Balloon("Couldn't answer: " + ex.Message);
            return false;
        }
        if (answer.Length == 0) { AnswerOverlay.PresentText("No answer", "The model didn't write anything. Try asking another way.", false, 10); return false; }
        Log.Write($"        question answered ({answer.Length} characters)");   // neither the question nor the answer is logged
        AnswerOverlay.PresentText(question.Length > 90 ? question[..90] + "..." : question, answer, true, Math.Clamp(15 + answer.Length / 12, 20, 90));
        return true;
    }

    // ---------- installing apps ----------

    // "install Discord": look in the Microsoft Store, then in the Windows package catalog, say what was found, and (after "yes") install it
    async Task<bool> StartInstall(string name)
    {
        if (!PackageInstaller.Available) { AnswerOverlay.PresentText("Windows' package manager is missing", "Roman installs apps with winget, which comes with the App Installer from the Microsoft Store.", false, 15); return false; }
        if (installing != null) { AnswerOverlay.PresentText("One install at a time", $"Roman is still installing {installing}.", false, 8); return false; }
        if (GpuGuard.FullScreenAppRunning()) { AnswerOverlay.PresentText("A full-screen app is in front", "Ask again when the game or video is closed, so that an installer doesn't pop up over it.", false, 10); return false; }
        var (known, score, _) = AppIndex.Best(name);
        if (known != null && score >= 0.97) { AnswerOverlay.PresentText($"{known.Value.Name} is already installed", $"Say \"open {known.Value.Name}\".", true, 8); return true; }

        timeout.Stop(); ignoreUntil = DateTime.Now.AddSeconds(120);
        tray.Text = $"Roman - looking for {name}...";
        AnswerOverlay.PresentText($"Looking for {name}...", "Microsoft Store first, then the Windows package catalog.", true, 60);
        PackageHit? hit; List<PackageHit> others;
        try { (hit, others) = await PackageInstaller.FindAsync(name); }
        catch (Exception ex) { Log.Write("        install search failed: " + ex.Message); AnswerOverlay.PresentText("Couldn't search", ex.Message, false, 15); return false; }

        if (hit == null)
        {
            Log.Write($"        install: '{name}' is in neither catalog");
            string close = others.Count > 0 ? "Close names: " + string.Join(", ", others.Select(o => o.Name).Distinct().Take(5)) + ".\n" : "";
            AnswerOverlay.PresentText($"No app called {name} in the catalogs", close + "Roman opened a web search so that you can pick the download yourself. Roman doesn't download files from web pages on its own: a page can look like the maker's and not be.", false, 20);
            Launch(PackageInstaller.SearchUrl(name), "");
            return false;
        }
        Log.Write($"        install: found {hit.Name} [{hit.Id}] in {hit.Source}");
        if (!cfg.InstallAsksFirst) { _ = DoInstall(hit); return true; }
        pendingInstall = hit;
        AnswerOverlay.PresentText($"Install {hit.Name}?", PackageInstaller.Describe(hit) + "\n\nSay \"yes\" to install it, or \"no\".", true, 0);
        ignoreUntil = DateTime.Now.AddMilliseconds(400);
        SetMode(true); timeout.Interval = 20000; timeout.Stop(); timeout.Start();
        return true;
    }

    async Task DoInstall(PackageHit hit)
    {
        if (installing != null) return;
        installing = hit.Name;
        AnswerOverlay.PresentText($"Installing {hit.Name}...", PackageInstaller.Describe(hit) + "\n\nThis can take a few minutes. If Windows asks for permission, click Yes.", true, 0);
        var (ok, message) = await PackageInstaller.InstallAsync(hit);
        installing = null;
        if (ok)
        {
            try { await AppIndex.RefreshAsync(); } catch { }
            AnswerOverlay.PresentText($"{hit.Name} is installed", (message.Length > 0 ? message + "\n" : "") + $"Say \"open {hit.Name}\" to start it.", true, 20);
            Sfx.Success();
        }
        else { AnswerOverlay.PresentText($"{hit.Name} was not installed", message, false, 30); Sfx.Fail(); }
        Log.Write($"        install {hit.Id}: {(ok ? "done" : "failed")}");
    }

    // ---------- windows ----------

    bool RunWindow(string spec)
    {
        var (ok, note) = WindowControl.Run(spec);
        Log.Write($"        window {spec.Split('|')[0]}: {(ok ? "done" : note)}");
        if (!ok && note.Length > 0) Balloon(note);
        return ok;
    }

    // ---------- routines ----------

    // teach|<name>|<steps> · teach-name|<name> · run|<name> · undo|<name> · forget|<name> · list
    async Task<bool> RoutineAction(string arg)
    {
        var p = arg.Split('|', 3);
        string verb = p[0], name = p.Length > 1 ? p[1] : "", rest = p.Length > 2 ? p[2] : "";
        switch (verb)
        {
            case "teach": return await TeachRoutine(name, rest);
            case "teach-name":
                pendingTeach = name;
                AnswerOverlay.PresentText($"What should \"{name}\" do?", "Say the steps in one go, for example:\n\"open Notion, set the volume to 20 and connect the earbuds\"", true, 20);
                ignoreUntil = DateTime.Now.AddMilliseconds(500);
                SetMode(true); timeout.Interval = Math.Max(10, cfg.ListenSeconds * 2) * 1000; timeout.Stop(); timeout.Start();
                return true;
            case "run":
            {
                var def = Routines.Find(name);
                if (def == null) { Balloon("I don't know a routine called " + name + "."); return false; }
                timeout.Stop(); ignoreUntil = DateTime.Now.AddSeconds(120);
                tray.Text = $"Roman - starting {def.Name}...";
                var r = await Routines.RunAsync(def, cfg.Commands, s => Understanding.ResolveOneAsync(s, cfg, LlmReady), PerformAsync);
                Log.Write($"        routine '{def.Name}': {def.Steps.Count} steps, {(r.Ok ? "all done" : "some did not work")}");
                AnswerOverlay.PresentText(r.Title, r.Body, r.Ok, 25);
                return r.Ok;
            }
            case "undo":
            {
                timeout.Stop(); ignoreUntil = DateTime.Now.AddSeconds(60);
                if (Routines.Active == null) { AnswerOverlay.PresentText("No routine is running", "There is nothing to put back.", false, 8); return false; }
                var r = await Routines.UndoAsync(PerformAsync);
                Log.Write($"        routine undone");
                AnswerOverlay.PresentText(r.Title, r.Body, r.Ok, 20);
                return r.Ok;
            }
            case "forget":
            {
                bool gone = Routines.Remove(name);
                AnswerOverlay.PresentText(gone ? $"Forgot \"{name}\"" : "No such routine", "", gone, 8);
                return gone;
            }
            case "list":
            {
                var all = Routines.All();
                AnswerOverlay.PresentText(all.Count == 0 ? "No routines yet" : $"{all.Count} routine{(all.Count == 1 ? "" : "s")}",
                    all.Count == 0 ? "Say \"remember this as study mode: open Notion, set the volume to 20\" to make one." : string.Join("\n", all.Select(r => $"{r.Name}:  {string.Join(", ", r.Steps)}")), true, 25);
                return true;
            }
        }
        return false;
    }

    // saves a routine: the steps are checked now (each must be something Roman understands and may do in a routine)
    async Task<bool> TeachRoutine(string name, string stepsText)
    {
        var sentences = Chain.Split(stepsText) ?? new List<string> { stepsText.Trim() };
        var accepted = new List<string>(); var skipped = new List<string>();
        foreach (var s in sentences.Where(x => x.Length > 0))
        {
            var res = await Understanding.ResolveOneAsync(s, cfg, LlmReady);
            if (Chain.Allowed(res.Intent, cfg.Commands) && res.Intent.Kind != IntentKind.Routine) accepted.Add(s); else skipped.Add(s);
        }
        string display = char.ToUpperInvariant(name[0]) + name[1..];
        if (accepted.Count == 0)
        {
            AnswerOverlay.PresentText($"I couldn't make \"{name}\"", "I didn't understand any of those steps. Try plain ones such as \"open Notion\", \"set the volume to 20\" or \"connect the earbuds\".", false, 20);
            return false;
        }
        Routines.Upsert(new RoutineDef { Name = name.ToLowerInvariant(), Steps = accepted });
        Log.Write($"        routine '{name.ToLowerInvariant()}' saved with {accepted.Count} steps");
        AnswerOverlay.PresentText($"{display} saved",
            string.Join("\n", accepted.Select((s, i) => $"{i + 1}. {s}")) + (skipped.Count > 0 ? "\n\nLeft out (not understood or not allowed): " + string.Join("; ", skipped) : "") +
            $"\n\nSay \"{name}\" to run it and \"I'm done\" to undo it.", true, 25);
        return true;
    }

    // ---------- folders ----------

    readonly System.Windows.Forms.Timer folderRefresh = new() { Interval = 30 * 60 * 1000 };   // checks every half hour whether the list is old

    // The folder list: loaded at once, refreshed in the background shortly after start and then every few hours; and (unless switched
    // off) a quiet look at which folders you open in File Explorer, which is how Roman learns which "Documents" you mean.
    void StartFolderIndex()
    {
        FolderIndex.Enabled = cfg.UseFolderIndex;
        if (!FolderIndex.Enabled) return;
        FolderIndex.Busy = GpuGuard.FullScreenAppRunning;
        FolderIndex.Load();
        Log.Write($"folder index: {FolderIndex.Count:N0} folders known" + (FolderIndex.Ready ? $" (listed {FolderIndex.BuiltAt:g})" : ", listing them in the background soon"));
        Task.Delay(25000).ContinueWith(_ => OnUi(() => { FolderIndex.RefreshAsync(); }));   // a no-op if the list is fresh
        folderRefresh.Tick += (_, _) => FolderIndex.RefreshAsync();
        folderRefresh.Start();
        if (cfg.LearnFromExplorer && !TestHooks.Active)
            ExplorerWatcher.Start(path =>
            {
                string? learned = FolderIndex.NoteVisit(path);
                if (learned != null) Log.Write("        folder: " + learned);
            });
    }

    bool OpenFolder(string path)
    {
        try
        {
            if (!Directory.Exists(path)) { Balloon("That folder isn't there any more."); return false; }
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
            int same = FolderIndex.SameNameCount(path);
            FolderIndex.NoteOpenedByVoice(path);
            Log.Write($"        folder: opened {path}" + (same > 1 ? $" ({same} folders share this name)" : ""));
            // when the name is shared, say which one was picked and how to correct it (Roman learns from what you do next)
            if (same > 1 && !FolderIndex.Candidates(Path.GetFileName(path), 1).Any(h => h.Confirmed))
                tray.ShowBalloonTip(6000, "Roman opened " + Path.GetFileName(path),
                    $"{path}\n{same - 1} other folder(s) have this name. If you meant another one, just open it yourself - Roman will remember.", ToolTipIcon.Info);
            return true;
        }
        catch (Exception ex)
        {
            Balloon($"Couldn't open the folder: {ex.Message}");
            return false;
        }
    }

    bool LaunchApp(string launch)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + launch + "\"") { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            Balloon($"Couldn't open it: {ex.Message}");
            return false;
        }
    }

    static bool LooksLikeUrl(string t) =>
        !t.Contains("://") && !t.Contains(':') && Domain.IsMatch(t) &&
        !FileExt.Any(x => t.EndsWith(x, StringComparison.OrdinalIgnoreCase)) &&
        !File.Exists(t) && !Directory.Exists(t);

    bool Launch(string target, string args)
    {
        try
        {
            target = target.Trim();
            args = args ?? "";
            if (!target.Contains("://")) target = Environment.ExpandEnvironmentVariables(target);
            args = Environment.ExpandEnvironmentVariables(args);
            if (LooksLikeUrl(target)) target = "https://" + target;
            if (TestHooks.NoLaunch) { Log.Write("TEST: would open " + target); return true; }

            var psi = new ProcessStartInfo(target, args) { UseShellExecute = true };
            if (Silent.Contains(Path.GetFileNameWithoutExtension(target).ToLowerInvariant()))
                psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            Balloon($"Couldn't run it: {ex.Message}");
            return false;
        }
    }

    void Balloon(string msg) => tray.ShowBalloonTip(3000, "Roman", msg, ToolTipIcon.Warning);

    // ---------- startup / lifecycle ----------
    void ApplyStartup()
    {
        if (TestHooks.Active) return;   // a test copy must never rewrite the Windows start-up entry of the real one
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
        if (key == null) return;
        if (cfg.StartWithWindows) key.SetValue("Roman", $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue("Roman", false);
    }

    void Reload()
    {
        cfg.Save();
        ApplyStartup();
        engine?.RequestRecognizerUpdate();   // rebuilds grammars safely while recognizing
    }

    void Quit()
    {
        typer?.Cancel();
        hotkey?.Dispose();
        ExplorerWatcher.Stop();
        tray.Visible = false;
        try { engine?.RecognizeAsyncCancel(); engine?.Dispose(); } catch { }
        ExitThread();
    }

    // ---------- dashboard ----------
    void ShowDashboard()
    {
        if (dashboard != null && !dashboard.IsDisposed) { dashboard.Activate(); return; }

        var edit = new BindingList<Cmd>(cfg.Commands
            .Select(c => new Cmd { Phrase = c.Phrase, Target = c.Target, Args = c.Args, Auto = c.Auto }).ToList());

        var grid = new DataGridView
        {
            Dock = DockStyle.Fill, DataSource = edit, AllowUserToAddRows = true,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
        };
        var startup = new CheckBox { Text = "Start with Windows", Checked = cfg.StartWithWindows, AutoSize = true };
        var search  = new CheckBox { Text = "Enable \"search ...\" (uses more CPU)", Checked = cfg.EnableSearch, AutoSize = true };
        var save    = new Button { Text = "Save", Width = 90 };
        var bar     = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 46, Padding = new Padding(8) };
        bar.Controls.AddRange(new Control[] { startup, search, save });

        var form = new Form { Text = "Roman - Commands", Width = 820, Height = 460, StartPosition = FormStartPosition.CenterScreen };
        var tip = new Label
        {
            Text = "Volume, mute, Wi-Fi, Bluetooth, music, windows, timers, notes, quick answers and \"search ...\" are built in and understood in natural wording; no rows needed. " +
                   "Add rows for your own apps, folders and sites (\"open ...\"). Rows marked Auto were added by Roman because you open that app often; delete them if you don't want them. " +
                   "Sentences Roman has worked out are remembered in %APPDATA%\\Roman\\learned.json (say \"forget that\" to drop the last one); routines in routines.json, " +
                   "timers in reminders.json, your list in todo.json and notes in notes.txt (same folder). Log: %APPDATA%\\Roman\\roman.log.",
            Dock = DockStyle.Top, Height = 78, Padding = new Padding(8, 6, 8, 0)
        };
        form.Controls.Add(grid);
        form.Controls.Add(bar);
        form.Controls.Add(tip);

        save.Click += (_, _) =>
        {
            cfg.Commands = edit.Where(c => !string.IsNullOrWhiteSpace(c.Phrase) && !string.IsNullOrWhiteSpace(c.Target)).ToList();
            cfg.StartWithWindows = startup.Checked;
            cfg.EnableSearch = search.Checked;
            Reload();
            form.Close();
        };

        dashboard = form;
        form.Show();
    }
}
