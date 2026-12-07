using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LLama;
using LLama.Batched;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;

// One action chosen by the language model. Raw is exactly what it wrote (for the log).
readonly record struct LlmAction(string Action, int Value, string Text, string Raw, long Ms);

// A small local language model (a GGUF file run by llama.cpp, no internet) that understands natural wording the fixed rules
// can't: "it's too loud", "skip this one", "launch the calculator". It never writes commands. A grammar forces its answer
// into "<action> [argument]" with the action taken from a whitelist, and the app validates and runs only whitelisted
// actions. The instructions are evaluated once and every request branches from that cached state, so a request only
// pays for the few words you spoke.
static class LlmRouter
{
    // On the CPU the model file is memory-mapped, so Windows can reclaim it under memory pressure anyway: keep it 20 minutes.
    // On the graphics card it holds about 3 GB of video memory, so let it go sooner (reloading takes a few seconds).
    static int IdleUnloadSeconds => onGpu ? 5 * 60 : 20 * 60;
    const int MaxNewTokens = 40;
    const uint ContextTokens = 2048;
    const string AssistantStart = "<|im_end|>\n<|im_start|>assistant\n";   // ChatML (Qwen)

    static readonly SemaphoreSlim gate = new(1, 1);
    static LLamaWeights? weights;
    static BatchedExecutor? exec;
    static Conversation? prefix;
    static string loadedKey = "";
    static string grammarText = "";
    static System.Threading.Timer? unloadTimer;
    static bool nativeConfigured;
    static bool nativeVulkan;                           // this process loaded the graphics-card (Vulkan) build of the engine
    static bool onGpu;                                  // the loaded model is running on the graphics card
    static DateTime gpuRetryAfter = DateTime.MinValue;  // after a failed GPU load, stay on the CPU for a while
    static bool shadersWarm;
    static ModelParams? modelParams;                    // how the loaded model was opened (to open a fresh context on it)
    static string backendNote = "CPU";

    public static bool OnGpu => onGpu && weights != null;
    public static string BackendNote => backendNote;

    // ..\models\llm\ next to the "app" folder; the first .gguf in it is the brain
    public static string ModelsDir => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "models", "llm"));
    static string CacheDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roman", "cache");

    public static string? Resolve(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return Environment.ExpandEnvironmentVariables(configured);
        try { return Directory.Exists(ModelsDir) ? Directory.EnumerateFiles(ModelsDir, "*.gguf").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault() : null; }
        catch { return null; }
    }

    // A model that failed to load is left alone for a few minutes (so one bad file can't slow down every command),
    // and PCs with little memory never try: the model needs about 3 GB while it is working.
    static DateTime disabledUntil = DateTime.MinValue;
    static readonly bool EnoughMemory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >= 6L * 1024 * 1024 * 1024;

    public static bool Available(string? configured)
    {
        if (!EnoughMemory || DateTime.UtcNow < disabledUntil) return false;
        var p = Resolve(configured);
        return p != null && File.Exists(p);
    }

    public static bool Loaded => weights != null;

    // ---------- the instructions the model gets (evaluated once, then cached) ----------

    static readonly (string Say, string Reply)[] Examples =
    {
        ("it's too loud in here", "quieter 20"),
        ("I can't hear anything", "louder 20"),
        ("a little bit quieter please", "quieter 10"),
        ("way louder", "louder 30"),
        ("set the volume to half", "volume 50"),
        ("volume at seventy five percent", "volume 75"),
        ("full blast", "volume 100"),
        ("silence", "mute"),
        ("bring the sound back", "unmute"),
        ("skip this song", "next"),
        ("go back to the previous track", "previous"),
        ("stop the music", "pause"),
        ("keep playing", "play"),
        ("turn off the wifi", "wifi off"),
        ("I want to connect my headphones", "bluetooth on"),
        ("disable bluetooth", "bluetooth off"),
        ("launch the calculator", "open calculator"),
        ("pull up task manager", "open task manager"),
        ("I need to write some code", "open visual studio code"),
        ("let me see my pictures", "open pictures"),
        ("look up the weather in Kochi", "search weather in Kochi"),
        ("who won the world cup in 2018", "search who won the world cup in 2018"),
        ("thank you", "none"),
        ("what is your name", "none"),
        ("good night everyone", "none"),
        ("that was a great song", "none"),
    };

    // examples that point at the user's own saved phrases; only shown when that phrase exists
    static readonly (string Say, string Phrase)[] PhraseExamples =
    {
        ("go to youtube", "open youtube"),
        ("open my downloads folder", "open downloads"),
        ("I want to play valorant", "open valorant"),
        ("pull up google", "open google"),
        ("start spotify", "open spotify"),
    };

    // the Bluetooth devices paired with this PC that the model may connect (a snapshot taken when the instructions are built)
    static IReadOnlyList<BtDevice> btDevices = Array.Empty<BtDevice>();
    static IReadOnlyList<BtDevice> BluetoothChoices() => BluetoothDevices.All.Where(d => d.Name.Length >= 3).Take(12).ToList();

    static string BuildSystemPrompt(IReadOnlyList<string> phrases, IReadOnlyList<BtDevice> devices)
    {
        var sb = new StringBuilder();
        sb.Append("You are the command router of Roman, a voice assistant on a Windows PC. ");
        sb.Append("The user's spoken request was transcribed from speech and may contain small errors. ");
        sb.Append("Reply with exactly one action, followed by its argument if it needs one. Nothing else.\n\nActions:\n");
        sb.Append("volume N - set the volume to N (0 to 100)\n");
        sb.Append("louder N, quieter N - raise or lower the volume by N (leave N out for a normal step)\n");
        sb.Append("mute, unmute\n");
        sb.Append("play, pause, next, previous - music and video playback\n");
        sb.Append("wifi on, wifi off, bluetooth on, bluetooth off\n");
        sb.Append("open NAME - open an installed app or program, or a folder on this PC (like documents, downloads, pictures)\n");
        if (phrases.Count > 0)
            sb.Append("phrase P - one of the user's saved phrases (use instead of open when one fits): ")
              .Append(string.Join(", ", phrases)).Append('\n');
        if (devices.Count > 0)
            sb.Append("connect DEVICE, disconnect DEVICE - connect or disconnect one of the Bluetooth devices paired with this PC: ")
              .Append(string.Join(", ", devices.Select(d => d.Kind.Length > 0 ? $"{d.Name} ({d.Kind})" : d.Name)))
              .Append(". Use the brand or model the user says to pick the device; if several devices fit equally well, answer none.\n");
        if (AppleMusic.Installed)
            sb.Append("music QUERY - play an artist, song, album or playlist in Apple Music (only when the user says Apple Music)\n");
        sb.Append("search QUERY - look it up on the web, also for factual questions\n");
        sb.Append("none - not a command for this PC, or unclear\n\nExamples:\n");
        foreach (var (say, reply) in Examples)
            sb.Append('"').Append(say).Append("\" => ").Append(reply).Append('\n');
        foreach (var (say, phrase) in PhraseExamples)
            if (phrases.Contains(phrase, StringComparer.OrdinalIgnoreCase))
                sb.Append('"').Append(say).Append("\" => phrase ").Append(phrase).Append('\n');
        if (AppleMusic.Installed)
        {
            sb.Append("\"put thriller on in apple music\" => music thriller\n");
            sb.Append("\"apple music play something by adele\" => music adele\n");
        }
        // examples built from the user's own devices (and only for the kinds they actually have)
        var speaker = devices.FirstOrDefault(d => d.Kind == "speaker");
        if (speaker != null) sb.Append("\"hook up my speaker\" => connect ").Append(speaker.Name.ToLowerInvariant()).Append('\n');
        if (devices.Count > 0)
        {
            string n = devices[devices.Count - 1].Name;
            sb.Append("\"connect to ").Append(n).Append("\" => connect ").Append(n.ToLowerInvariant()).Append('\n');
            sb.Append("\"disconnect from ").Append(n).Append("\" => disconnect ").Append(n.ToLowerInvariant()).Append('\n');
        }
        return "<|im_start|>system\n" + sb + "<|im_end|>\n<|im_start|>user\n";
    }

    static string Lit(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    // What the model is allowed to write. Anything else is impossible for it to produce.
    static string BuildGrammar(IReadOnlyList<string> phrases, IReadOnlyList<BtDevice> devices)
    {
        var g = new StringBuilder();
        g.Append("root ::= vol | step | simple | radio | openapp | search");
        if (phrases.Count > 0) g.Append(" | phraseact");
        if (devices.Count > 0) g.Append(" | btact");
        if (AppleMusic.Installed) g.Append(" | musicact");
        g.Append('\n');
        if (AppleMusic.Installed) g.Append("musicact ::= \"music \" txt\n");
        if (devices.Count > 0)
        {
            // only the exact names of devices that are really paired can be written
            g.Append("btact ::= (\"connect \" | \"disconnect \") dev\n");
            g.Append("dev ::= ").Append(string.Join(" | ", devices.Select(d => Lit(d.Name.ToLowerInvariant())))).Append('\n');
        }
        g.Append("vol ::= \"volume \" num\n");
        g.Append("step ::= (\"louder\" | \"quieter\") (\" \" num)?\n");
        g.Append("simple ::= \"mute\" | \"unmute\" | \"play\" | \"pause\" | \"next\" | \"previous\" | \"none\"\n");
        g.Append("radio ::= (\"wifi\" | \"bluetooth\") (\" on\" | \" off\")\n");
        g.Append("openapp ::= \"open \" txt\n");
        g.Append("search ::= \"search \" txt\n");
        if (phrases.Count > 0)
        {
            g.Append("phraseact ::= \"phrase \" phr\n");
            g.Append("phr ::= ").Append(string.Join(" | ", phrases.Select(p => Lit(p)))).Append('\n');
        }
        g.Append("num ::= [0-9] [0-9]? [0-9]?\n");
        g.Append("txt ::= [^\\n]+\n");   // GBNF reads the \n itself
        return g.ToString();
    }

    // ---------- loading ----------

    // Chooses which build of the engine this process uses: the graphics-card one (can still run on the CPU) or the CPU-only one.
    // It cannot be changed later in the same process, so GpuGuard decides first.
    static void ConfigureNative(string modelPath)
    {
        if (nativeConfigured) return;
        nativeConfigured = true;
        nativeVulkan = GpuGuard.WantVulkanLibrary();
        try
        {
            NativeLibraryConfig.All.WithCuda(false);
            NativeLibraryConfig.All.WithVulkan(nativeVulkan);
        }
        catch { }
        // llama.cpp is chatty; keep only the lines that say which device and library are in use
        try
        {
            NativeLogConfig.llama_log_set((level, message) =>
            {
                if (!NativeLogLine.IsMatch(message)) return;
                lock (nativeLog) { nativeLog.Add(message.Trim()); if (nativeLog.Count > 120) nativeLog.RemoveAt(0); }
            });
        }
        catch { }
    }

    static readonly Regex NativeLogLine = new(@"offload|vulkan|cuda|device|backend|buffer size|error|fail|not found|no gpu", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly List<string> nativeLog = new();
    public static string NativeLogText() { lock (nativeLog) return string.Join("\n", nativeLog); }

    static int EnvInt(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out int v) && v > 0 ? v : fallback;

    static string Key(string model, IReadOnlyList<string> phrases, IReadOnlyList<BtDevice> devices) =>
        model + "|" + string.Join("|", phrases) + "|bt:" + string.Join("|", devices.Select(d => d.Name + "/" + d.Kind)) + "|music:" + AppleMusic.Installed;

    // The evaluated instructions are saved next to the settings, so the next start skips that work (about 10 s of CPU).
    static string PrefixCachePath(string modelPath, string prompt)
    {
        var fi = new FileInfo(modelPath);
        string h = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{fi.Name}|{fi.Length}|{prompt}|ctx{ContextTokens}|v4")))[..16];
        return Path.Combine(CacheDir, $"prefix-{h}.bin");
    }

    static bool loadBusy;   // Load() has told GpuGuard the graphics card is working

    static void EnsureLoaded(string modelPath, IReadOnlyList<string> phrases)
    {
        try { Load(modelPath, phrases); }
        catch
        {
            disabledUntil = DateTime.UtcNow.AddMinutes(5);
            Unload();
            throw;
        }
        finally { if (loadBusy) { loadBusy = false; GpuGuard.Busy(false); } }
    }

    static void Load(string modelPath, IReadOnlyList<string> phrases)
    {
        var devices = BluetoothChoices();   // changes when a device is paired or removed: the instructions are prepared again
        string key = Key(modelPath, phrases, devices);
        if (weights != null && key == loadedKey && prefix != null) return;
        btDevices = devices;

        ConfigureNative(modelPath);
        var swLoad = System.Diagnostics.Stopwatch.StartNew();
        if (weights == null || !loadedKey.StartsWith(modelPath + "|", StringComparison.Ordinal))
        {
            Unload();
            int threads = EnvInt("ROMAN_LLM_THREADS", Math.Clamp(Environment.ProcessorCount / 2, 2, 8));
            // graphics card when this process has the GPU build, no retry-pause is running, and no game/video is full screen
            bool wantGpu = nativeVulkan && DateTime.UtcNow >= gpuRetryAfter && !GpuGuard.FullScreenAppRunning();
            int layers = int.TryParse(Environment.GetEnvironmentVariable("ROMAN_LLM_FORCE_LAYERS"), out int forced) ? forced : wantGpu ? 999 : 0;   // 999 = all of them
            ModelParams MakeParams(int gpuLayers) => new ModelParams(modelPath)
            {
                ContextSize = ContextTokens,
                GpuLayerCount = gpuLayers,
                Threads = threads,
                BatchThreads = EnvInt("ROMAN_LLM_BATCH_THREADS", threads),
                BatchSize = 512,
                UBatchSize = 512,
                UseMemorymap = true,
            };
            lock (nativeLog) nativeLog.Clear();
            if (layers > 0) { GpuGuard.Busy(true); loadBusy = true; }
            ModelParams p = MakeParams(layers);
            try
            {
                weights = LLamaWeights.LoadFromFile(p);
            }
            catch (Exception ex) when (layers > 0)
            {
                // typically not enough free video memory: carry on with the CPU and don't try the GPU again for ten minutes
                Log.Write("        llm: the graphics card could not load the model (" + ex.Message + "); using the CPU");
                loadBusy = false; GpuGuard.Busy(false);
                gpuRetryAfter = DateTime.UtcNow.AddMinutes(10);
                layers = 0;
                p = MakeParams(0);
                weights = LLamaWeights.LoadFromFile(p);
            }
            exec = new BatchedExecutor(weights, p);
            modelParams = p;
            onGpu = layers > 0;
            backendNote = onGpu ? DescribeGpu() : "CPU" + (nativeVulkan && GpuGuard.FullScreenAppRunning() ? " (a full-screen app is running)" : "");
        }
        else
        {
            // Same model, new instructions (a new device was paired, a row was added...). The loaded weights are kept but the context
            // starts fresh: re-using the old one and then restoring a saved state into it gave garbage answers.
            prefix?.Dispose(); prefix = null;
            exec?.Dispose();
            exec = new BatchedExecutor(weights, modelParams!);
        }
        long modelMs = swLoad.ElapsedMilliseconds;

        grammarText = BuildGrammar(phrases, devices);
        string prompt = BuildSystemPrompt(phrases, devices);
        string how = "computed";
        // The prepared instructions are cached on disk for the CPU (they take ~25 s there). The graphics card redoes them in under a second.
        string cache = PrefixCachePath(modelPath, prompt);
        if (!onGpu && File.Exists(cache))
        {
            try { prefix = exec!.Load(cache); how = "from cache"; }
            catch { prefix?.Dispose(); prefix = null; try { File.Delete(cache); } catch { } }
        }
        if (prefix == null)
        {
            var tokens = weights!.Tokenize(prompt, false, true, Encoding.UTF8);
            prefix = exec!.Create();
            prefix.Prompt(tokens);
            while (prefix.RequiresInference) exec.Infer().GetAwaiter().GetResult();   // a long prompt is decoded in several batches
            if (!onGpu)
            {
                try
                {
                    Directory.CreateDirectory(CacheDir);
                    foreach (var old in new DirectoryInfo(CacheDir).GetFiles("prefix-*.bin").OrderByDescending(f => f.LastWriteTimeUtc).Skip(2))   // keep the newest few
                        try { old.Delete(); } catch { }
                    prefix.Save(cache);
                }
                catch { }
            }
        }
        loadedKey = key;
        Log.Write($"        llm ready on {backendNote}: model {modelMs} ms + instructions {swLoad.ElapsedMilliseconds - modelMs} ms ({how})");

        if (onGpu && !shadersWarm) WarmShaders(phrases);
    }

    // "NVIDIA GeForce RTX 4050 Laptop GPU, 37/37 layers" from what llama.cpp said while loading
    static string DescribeGpu()
    {
        string text; lock (nativeLog) text = string.Join("\n", nativeLog);
        string dev = Regex.Matches(text, @"using device \S+ \((.+?)\)").Cast<Match>().Select(m => m.Groups[1].Value).LastOrDefault() ?? "graphics card";
        var lay = Regex.Matches(text, @"offloaded (\d+)/(\d+) layers").Cast<Match>().LastOrDefault();
        return "GPU " + dev + (lay != null ? $" ({lay.Groups[1].Value}/{lay.Groups[2].Value} layers)" : "");
    }

    // The graphics driver compiles each kind of calculation the first time it is needed, which can take a second or two
    // per kind. Doing a round of short dummy requests right after loading means the first real command doesn't pay for it
    // (the driver also remembers the results on disk, so this is quick on later starts).
    static void WarmShaders(IReadOnlyList<string> phrases)
    {
        shadersWarm = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (int words in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 12, 14, 20, 28, 40, 64 })
        {
            try { InferAsync(string.Join(' ', Enumerable.Repeat("music", words)), phrases).GetAwaiter().GetResult(); }
            catch { }
        }
        Log.Write($"        llm: graphics card warmed up in {sw.ElapsedMilliseconds} ms");
    }

    // ---------- asking ----------

    public static Task<LlmAction> RouteAsync(string utterance, IReadOnlyList<string> phrases, string? configuredModel) =>
        Task.Run(async () =>
        {
            string? model = Resolve(configuredModel);
            if (model == null || !File.Exists(model)) throw new FileNotFoundException("no language model installed");
            await gate.WaitAsync();
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                EnsureLoaded(model, phrases);
                if (onGpu) GpuGuard.Busy(true);   // the flag exists only while the graphics card is working
                try { var act = await InferAsync(utterance, phrases); return act with { Ms = sw.ElapsedMilliseconds }; }
                finally { if (onGpu) GpuGuard.Busy(false); }
            }
            finally
            {
                unloadTimer?.Dispose();
                unloadTimer = new System.Threading.Timer(_ => Unload(true), null, IdleUnloadSeconds * 1000, Timeout.Infinite);
                gate.Release();
            }
        });

    // One request against the loaded model (the caller holds the gate and has loaded the model).
    static async Task<LlmAction> InferAsync(string utterance, IReadOnlyList<string> phrases)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        utterance = Regex.Replace(utterance.Trim(), @"[\r\n<>|]+", " ");
        if (utterance.Length > 300) utterance = utterance[..300];

        using var conv = prefix!.Fork();
        var suffix = weights!.Tokenize(utterance + AssistantStart, false, true, Encoding.UTF8);
        conv.Prompt(suffix);

        using var sampler = new DefaultSamplingPipeline
        {
            Temperature = 0,   // always the most likely token
            Grammar = new Grammar(grammarText, "root"),
            GrammarOptimization = DefaultSamplingPipeline.GrammarOptimizationMode.Extended,   // check the grammar on the best few tokens, not the whole 150k vocabulary
        };
        var decoder = new StreamingTokenDecoder(exec!.Context);
        var sb = new StringBuilder();
        bool trace = Environment.GetEnvironmentVariable("ROMAN_LLM_TRACE") == "1";
        var steps = new StringBuilder();
        long tInfer = 0, tSample = 0;
        for (int i = 0; i < MaxNewTokens; i++)
        {
            long t0 = sw.ElapsedMilliseconds;
            while (conv.RequiresInference) await exec.Infer();
            long t1 = sw.ElapsedMilliseconds;
            var token = conv.Sample(sampler);
            long t2 = sw.ElapsedMilliseconds;
            tInfer += t1 - t0; tSample += t2 - t1;
            if (trace) steps.Append($" [{(i == 0 ? $"prefill {suffix.Length} tok " : "")}infer {t1 - t0} sample {t2 - t1}]");
            if (token.IsEndOfGeneration(weights.Vocab)) break;
            decoder.Add(token);
            sb.Append(decoder.Read());
            if (IsComplete(sb.ToString(), phrases)) break;   // nothing more can follow: skip the extra step that would only say "stop"
            conv.Prompt(token);
        }
        if (trace) Log.Write($"        llm trace: infer {tInfer} ms, sample {tSample} ms;{steps}");
        return Parse(sb.ToString(), sw.ElapsedMilliseconds);
    }

    // ---------- free-form answers (a longer context than the router's) ----------

    const uint GenerateContextTokens = 4096;

    // Text written by the loaded model for tasks the router's fixed answer grammar can't do, such as working out a multiple-choice
    // question that was read from the screen. Same model, same graphics-card handling, its own larger working memory.
    public static Task<string> GenerateAsync(string system, string user, int maxNewTokens, IReadOnlyList<string> phrases, string? configuredModel,
                                             Func<string, bool>? isDone = null, CancellationToken cancel = default, string assistantPrefix = "") =>
        Task.Run(async () =>
        {
            string? model = Resolve(configuredModel);
            if (model == null || !File.Exists(model)) throw new FileNotFoundException("no language model installed");
            await gate.WaitAsync(cancel);
            try
            {
                EnsureLoaded(model, phrases);
                if (onGpu) GpuGuard.Busy(true);
                try
                {
                    var p = new ModelParams(modelParams!.ModelPath)
                    {
                        ContextSize = GenerateContextTokens, GpuLayerCount = modelParams.GpuLayerCount, Threads = modelParams.Threads,
                        BatchThreads = modelParams.BatchThreads, BatchSize = 512, UBatchSize = 512, UseMemorymap = true,
                    };
                    using var big = new BatchedExecutor(weights!, p);
                    // assistantPrefix: text the model has already written, which it carries on from
                    var tokens = weights!.Tokenize("<|im_start|>system\n" + system + "<|im_end|>\n<|im_start|>user\n" + user + AssistantStart + assistantPrefix, false, true, Encoding.UTF8);
                    if (tokens.Length + maxNewTokens > GenerateContextTokens) throw new ArgumentException($"the text is too long for the model ({tokens.Length} tokens)");
                    using var conv = big.Create();
                    conv.Prompt(tokens);
                    using var sampler = new DefaultSamplingPipeline { Temperature = 0 };
                    var decoder = new StreamingTokenDecoder(big.Context);
                    var sb = new StringBuilder();
                    for (int i = 0; i < maxNewTokens; i++)
                    {
                        cancel.ThrowIfCancellationRequested();
                        while (conv.RequiresInference) await big.Infer();
                        var token = conv.Sample(sampler);
                        if (token.IsEndOfGeneration(weights.Vocab)) break;
                        decoder.Add(token);
                        sb.Append(decoder.Read());
                        if (isDone != null && isDone(sb.ToString())) break;
                        conv.Prompt(token);
                    }
                    return sb.ToString().Trim();
                }
                finally { if (onGpu) GpuGuard.Busy(false); }
            }
            finally
            {
                unloadTimer?.Dispose();
                unloadTimer = new System.Threading.Timer(_ => Unload(true), null, IdleUnloadSeconds * 1000, Timeout.Infinite);
                gate.Release();
            }
        });

    // Load the model and the instructions ahead of the first request (does nothing if already loaded).
    public static Task WarmAsync(IReadOnlyList<string> phrases, string? configuredModel) =>
        Task.Run(async () =>
        {
            string? model = Resolve(configuredModel);
            if (model == null || !File.Exists(model)) return;
            await gate.WaitAsync();
            try { EnsureLoaded(model, phrases); }
            catch (Exception ex) { Log.Write("        llm warm-up failed: " + ex.Message); }
            finally
            {
                unloadTimer?.Dispose();
                unloadTimer = new System.Threading.Timer(_ => Unload(true), null, IdleUnloadSeconds * 1000, Timeout.Infinite);
                gate.Release();
            }
        });

    static readonly HashSet<string> Complete = new() { "mute", "unmute", "play", "pause", "next", "previous", "none", "wifi on", "wifi off", "bluetooth on", "bluetooth off" };

    // an answer that nothing in the grammar can extend (so no need to wait for the model to say it is finished)
    static bool IsComplete(string text, IReadOnlyList<string> phrases)
    {
        if (Complete.Contains(text)) return true;
        // "connect hk onyx studio 5": complete when it is exactly a device name that no longer device name starts with
        foreach (var verb in new[] { "connect ", "disconnect " })
            if (text.StartsWith(verb, StringComparison.Ordinal))
            {
                string n = text[verb.Length..];
                var names = btDevices.Select(d => d.Name.ToLowerInvariant()).ToList();
                return names.Contains(n) && !names.Any(x => x.Length > n.Length && x.StartsWith(n + " ", StringComparison.Ordinal));
            }
        if (!text.StartsWith("phrase ", StringComparison.Ordinal)) return false;
        string p = text[7..];
        return phrases.Any(x => x.Equals(p, StringComparison.Ordinal)) &&
               !phrases.Any(x => x.Length > p.Length && x.StartsWith(p + " ", StringComparison.Ordinal));
    }

    // "quieter 20" / "volume 50" / "open task manager" / "wifi off" / "mute"
    static LlmAction Parse(string raw, long ms)
    {
        raw = raw.Trim();
        int sp = raw.IndexOf(' ');
        string word = sp < 0 ? raw : raw[..sp];
        string arg = sp < 0 ? "" : raw[(sp + 1)..].Trim();
        switch (word)
        {
            case "volume":
                return int.TryParse(arg, out int level) ? new LlmAction("volume_set", level, "", raw, ms) : new LlmAction("none", 0, "", raw, ms);
            case "louder":
            case "quieter":
                int amount = int.TryParse(arg, out int n) ? Math.Clamp(n, 1, 100) : 0;   // 0 = the usual step
                return new LlmAction(word, amount, "", raw, ms);
            case "wifi":
            case "bluetooth":
                return arg is "on" or "off" ? new LlmAction($"{word}_{arg}", 0, "", raw, ms) : new LlmAction("none", 0, "", raw, ms);
            case "connect": return new LlmAction("bt_connect", 0, arg, raw, ms);
            case "disconnect": return new LlmAction("bt_disconnect", 0, arg, raw, ms);
            case "music": return new LlmAction("music", 0, arg, raw, ms);
            case "open": return new LlmAction("open_app", 0, arg, raw, ms);
            case "phrase": return new LlmAction("run_phrase", 0, arg, raw, ms);
            default: return new LlmAction(word.Length == 0 ? "none" : word, 0, arg, raw, ms);
        }
    }

    static void Unload(bool takeGate = false)
    {
        if (takeGate) gate.Wait();
        try
        {
            prefix?.Dispose(); prefix = null;
            exec?.Dispose(); exec = null;
            weights?.Dispose(); weights = null;
            loadedKey = "";
            onGpu = false; shadersWarm = false;   // a later reload may be on either, and compiles its shaders again
        }
        finally { if (takeGate) gate.Release(); }
    }

    // ---------- from the model's answer to something Roman runs ----------

    // Only whitelisted actions with validated arguments get through; anything else is "not understood".
    static readonly HashSet<string> GenericWords = new(StringComparer.OrdinalIgnoreCase)
        { "open", "launch", "start", "run", "go", "to", "take", "the", "a", "my", "pc", "show", "me" };

    // The model may only pick a saved phrase whose subject (the "downloads" in "open downloads") you actually mentioned,
    // so it can't turn "open the snipping tool" into "open downloads".
    static bool Mentions(string phrase, string said)
    {
        var key = Regex.Split(phrase.ToLowerInvariant(), @"[^a-z0-9]+").Where(t => t.Length > 0 && !GenericWords.Contains(t)).ToList();
        if (key.Count == 0) return true;
        var heard = Regex.Split(said.ToLowerInvariant(), @"[^a-z0-9]+").Where(t => t.Length > 0).ToList();
        return key.Any(k => heard.Any(h => h == k || CommandMatcher.Similarity(h, k) >= 0.75));
    }

    public static Intent ToIntent(LlmAction a, IReadOnlyList<Cmd> table, bool searchEnabled, string said)
    {
        string why = $"llm '{a.Raw}'";
        switch (a.Action)
        {
            case "volume_set": return new(IntentKind.System, $"volume-set {Math.Clamp(a.Value, 0, 100)}", why);
            case "louder": return a.Value == 0 ? new(IntentKind.System, "volume-up", why) : new(IntentKind.System, $"volume-by {Math.Clamp(a.Value, 1, 100)}", why);
            case "quieter": return a.Value == 0 ? new(IntentKind.System, "volume-down", why) : new(IntentKind.System, $"volume-by {-Math.Clamp(a.Value, 1, 100)}", why);
            case "mute": return new(IntentKind.System, "mute", why);
            case "unmute": return new(IntentKind.System, "unmute", why);
            case "play": return new(IntentKind.System, "media-play", why);
            case "pause": return new(IntentKind.System, "media-pause", why);
            case "next": return new(IntentKind.System, "media-next", why);
            case "previous": return new(IntentKind.System, "media-previous", why);
            case "wifi_on": return new(IntentKind.System, "wifi-on", why);
            case "wifi_off": return new(IntentKind.System, "wifi-off", why);
            case "bluetooth_on": return new(IntentKind.System, "bluetooth-on", why);
            case "bluetooth_off": return new(IntentKind.System, "bluetooth-off", why);
            case "bt_connect":
            case "bt_disconnect":
                var dev = BluetoothDevices.ByName(a.Text);   // the model could only write names of paired devices; check anyway
                if (dev == null) return new(IntentKind.None, "", $"{why} (not a paired device)");
                if (TooVague(said, dev)) return new(IntentKind.None, "", $"{why} (several paired devices fit \"{said}\"; say which one)");
                return new(IntentKind.System, $"bt-{(a.Action == "bt_connect" ? "connect" : "disconnect")} {dev.Name}", why);
            case "music":
                // "play ..." alone could mean Spotify or anything else, so Apple Music has to be named (Whisper may spell it loosely)
                bool named = Regex.Split(said.ToLowerInvariant(), @"[^a-z0-9]+").Any(w => w.Length >= 4 && CommandMatcher.Similarity(w, "apple") >= 0.75);
                if (!AppleMusic.Installed || !named || a.Text.Length < 2 || a.Text.Length > 100)
                    return new(IntentKind.None, "", $"{why} (Apple Music wasn't asked for)");
                return new(IntentKind.System, "music-play " + a.Text, why);
            case "search":
                return searchEnabled && a.Text.Length > 0 ? new(IntentKind.Search, a.Text, why) : new(IntentKind.None, "", why);
            case "run_phrase":
                var row = table.FirstOrDefault(c => c.Phrase.Trim().Equals(a.Text, StringComparison.OrdinalIgnoreCase));
                if (row == null || IntentParser.IsDangerous(row)) return new(IntentKind.None, "", why);
                return Mentions(row.Phrase, said) ? new(IntentKind.Table, row.Phrase.Trim(), why) : new(IntentKind.None, "", $"{why} (you didn't mention it)");
            case "open_app":
                var exactApp = AppIndex.Find(a.Text, 0.95);
                if (exactApp != null) return new(IntentKind.App, exactApp.Value.Launch, $"{why} -> {exactApp.Value.Name}");
                // not (exactly) an app: a folder? The model only names it; which folder is chosen from the folder list, by the same ranking as ever.
                var folder = FolderIndex.Resolve(a.Text);
                if (folder != null && FolderIndex.PlaceAskedButNotFound(said, a.Text))
                    return new(IntentKind.None, "", $"{why} (you named a place, and there is no such folder there)");
                if (folder != null) return new(IntentKind.Folder, folder.Path, $"{why} -> folder {folder.Path}");
                var app = AppIndex.Find(a.Text, 0.7);
                return app != null ? new(IntentKind.App, app.Value.Launch, $"{why} -> {app.Value.Name}") : new(IntentKind.None, "", $"{why} (no such app or folder)");
            default: return new(IntentKind.None, "", why);
        }
    }

    static readonly HashSet<string> NoDistinction = new(StringComparer.OrdinalIgnoreCase)
    {
        "connect", "reconnect", "disconnect", "hook", "link", "pair", "up", "my", "the", "a", "to", "from", "with", "please", "can", "could", "you",
        "i", "want", "need", "wanna", "would", "like", "bluetooth", "device", "speaker", "speakers", "earbuds", "earphones", "headphones", "headset",
        "buds", "controller", "keyboard", "mouse", "again", "now", "it", "that", "this", "one", "on", "off", "and",
    };

    // "hook up my speaker" when two speakers are paired: nothing in the sentence tells them apart, so don't guess.
    // Any other word (a name, "sony", "alexa", "the first one") counts as a distinguishing detail and the model's pick stands.
    static bool TooVague(string said, BtDevice chosen)
    {
        if (chosen.Kind.Length == 0 || BluetoothDevices.All.Count(d => d.Kind == chosen.Kind) < 2) return false;
        var rest = Regex.Split(said.ToLowerInvariant(), @"[^a-z0-9]+").Where(t => t.Length > 0 && !NoDistinction.Contains(t));
        return !rest.Any();
    }

    // The phrases the model may pick: the user's own rows, minus anything that could hurt (lock, sleep, kill, shutdown...).
    public static List<string> SafePhrases(IEnumerable<Cmd> table) =>
        table.Where(c => c.Phrase.Trim().Length > 0 && !c.Auto && !IntentParser.IsDangerous(c))   // rows Roman added itself are left out: they are installed apps, which "open NAME" already covers
             .Select(c => c.Phrase.Trim().ToLowerInvariant()).Distinct().Take(60).ToList();   // the instructions have to fit in the model's memory
}
