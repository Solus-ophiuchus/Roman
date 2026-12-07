using System.Speech.Recognition;
using System.Text;
using Whisper.net;
using Whisper.net.LibraryLoader;

// Free-form speech-to-text for "search ...". The model is loaded only while it is needed
// and released after a period of inactivity, so idle memory stays low.
static class WhisperStt
{
    const int IdleUnloadSeconds = 90;
    static readonly SemaphoreSlim gate = new(1, 1);
    static WhisperFactory? factory;
    static System.Threading.Timer? unloadTimer;

    // ..\models\ggml-small.en.bin, next to the "app" folder
    static string DefaultModelPath =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "models", "ggml-small.en.bin"));

    static string Resolve(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? DefaultModelPath : Environment.ExpandEnvironmentVariables(configured);

    public static bool Available(string? configured) => File.Exists(Resolve(configured));

    public static string ModelPath(string? configured) => Resolve(configured);

    public static bool Loaded => factory != null;

    // Load the model ahead of the first command (a second of silence also makes the graphics driver prepare its code)
    public static Task WarmAsync(string? modelPath) => Task.Run(async () =>
    {
        try { if (Available(modelPath)) await TranscribeAsync(new float[16000], modelPath, null); }
        catch (Exception ex) { Log.Write("        whisper warm-up failed: " + ex.Message); }
    });

    // ---- graphics card or CPU (see GpuGuard) ----
    static bool runtimeConfigured, vulkanRuntime, onGpu;
    static DateTime gpuRetryAfter = DateTime.MinValue;
    public static bool OnGpu => onGpu && factory != null;
    public static string Backend => factory == null ? "not loaded" : onGpu ? "GPU" : "CPU";

    static void EnsureFactory(string path)
    {
        if (factory != null) return;
        if (!runtimeConfigured)
        {
            // Which build of the speech engine this process uses cannot change later, so GpuGuard decides before the first use.
            runtimeConfigured = true;
            vulkanRuntime = GpuGuard.WantWhisperVulkan();
            RuntimeOptions.RuntimeLibraryOrder = vulkanRuntime
                ? new List<RuntimeLibrary> { RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu }
                : new List<RuntimeLibrary> { RuntimeLibrary.Cpu };
        }
        bool gpu = vulkanRuntime && DateTime.UtcNow >= gpuRetryAfter && !GpuGuard.FullScreenAppRunning();
        try
        {
            factory = WhisperFactory.FromPath(path, new WhisperFactoryOptions { UseGpu = gpu });
            onGpu = gpu;
        }
        catch (Exception ex) when (gpu)
        {
            Log.Write("        whisper: the graphics card could not load the model (" + ex.Message + "); using the CPU");
            gpuRetryAfter = DateTime.UtcNow.AddMinutes(10);
            factory = WhisperFactory.FromPath(path, new WhisperFactoryOptions { UseGpu = false });
            onGpu = false;
        }
    }

    public static Task<string> TranscribeAsync(float[] samples, string? modelPath, string? prompt) =>
        Task.Run(async () =>
        {
            // Nothing that short is speech, and the graphics-card build of the engine crashes on an empty clip
            // (the app also filters clips under 0.4 s before getting here; this keeps every caller safe).
            if (samples.Length < 1600) return "";
            await gate.WaitAsync();
            try
            {
                EnsureFactory(Resolve(modelPath));
                // Whisper always encodes a 30 s window; shrinking it to the clip (+ margin) is ~4x faster
                // with the same transcripts in testing (a +150 margin was faster still but misspelled names).
                int ctx = Math.Min(1500, (int)(samples.Length / 16000.0 * 50) + 300);
                // Temperature fallback off: when Whisper is unsure it re-decodes at higher randomness, and each retry
                // costs a full decode (measured: 0.8 s -> 5-6 s on some clips). One greedy pass is fast and predictable.
                var builder = factory!.CreateBuilder().WithLanguage("en")
                    .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 2, 8))
                    .WithAudioContextSize(ctx)
                    .WithTemperature(0f).WithTemperatureInc(0f)
                    .WithSingleSegment();
                if (!string.IsNullOrWhiteSpace(prompt)) builder = builder.WithPrompt(prompt);
                using var processor = builder.Build();

                var sb = new StringBuilder();
                if (onGpu) GpuGuard.Busy(true);   // the flag exists only while the graphics card is working
                try { await foreach (var seg in processor.ProcessAsync(samples)) sb.Append(seg.Text); }
                finally { if (onGpu) GpuGuard.Busy(false); }
                return sb.ToString().Trim();
            }
            finally
            {
                unloadTimer?.Dispose();
                unloadTimer = new System.Threading.Timer(_ => Unload(), null, IdleUnloadSeconds * 1000, Timeout.Infinite);
                gate.Release();
            }
        });

    static void Unload()
    {
        gate.Wait();
        try { factory?.Dispose(); factory = null; onGpu = false; }
        finally { gate.Release(); }
    }

    // Windows hands us the audio of the recognised phrase as a WAV; Whisper wants 16 kHz mono floats.
    public static float[]? ToSamples(RecognizedAudio? audio)
    {
        if (audio == null) return null;
        using var ms = new MemoryStream();
        audio.WriteToWaveStream(ms);
        var b = ms.ToArray();
        if (b.Length < 44) return null;

        int channels = 1, rate = 16000, bits = 16, dataStart = -1, dataLen = 0;
        for (int pos = 12; pos + 8 <= b.Length;)
        {
            string id = Encoding.ASCII.GetString(b, pos, 4);
            int size = BitConverter.ToInt32(b, pos + 4);
            if (id == "fmt " && pos + 24 <= b.Length)
            {
                channels = BitConverter.ToInt16(b, pos + 10);
                rate = BitConverter.ToInt32(b, pos + 12);
                bits = BitConverter.ToInt16(b, pos + 22);
            }
            else if (id == "data")
            {
                dataStart = pos + 8;
                dataLen = (size <= 0 || dataStart + size > b.Length) ? b.Length - dataStart : size;
                break;
            }
            if (size < 0) break;
            pos += 8 + size + (size & 1);
        }
        if (dataStart < 0 || bits != 16 || channels < 1 || rate <= 0) return null;

        int frames = dataLen / (2 * channels);
        var mono = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            int sum = 0;
            for (int c = 0; c < channels; c++) sum += BitConverter.ToInt16(b, dataStart + (i * channels + c) * 2);
            mono[i] = sum / (float)channels / 32768f;
        }
        if (rate == 16000) return mono;

        int outLen = (int)((long)frames * 16000 / rate);
        var res = new float[outLen];
        for (int i = 0; i < outLen; i++)
        {
            double src = i * (double)rate / 16000;
            int i0 = (int)src, i1 = Math.Min(i0 + 1, frames - 1);
            res[i] = (float)(mono[i0] + (mono[i1] - mono[i0]) * (src - i0));
        }
        return res;
    }
}
