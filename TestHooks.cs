using System.Speech.AudioFormat;
using System.Speech.Recognition;

// For testing only: with the environment variable ROMAN_TEST_WAV=<file> Roman listens to that recording (16 kHz, 16-bit, mono),
// played at normal speed, instead of the microphone. A test copy like that uses its own single-instance lock and never touches
// the Windows start-up entry, so it can run beside the real Roman.
static class TestHooks
{
    public static string? Wav => Environment.GetEnvironmentVariable("ROMAN_TEST_WAV");
    public static bool Active => !string.IsNullOrEmpty(Wav);

    // ROMAN_TEST_TYPE_TO=<file>: voice typing appends what it would type to this file instead of typing it into a window
    public static string? TypeSink => Active ? Environment.GetEnvironmentVariable("ROMAN_TEST_TYPE_TO") : null;
    public static int WriteTyped(string text) { File.AppendAllText(TypeSink!, text); return text.Length; }
    // "delete that" in a test: take the last n characters back out of the file
    public static int EraseTyped(int n)
    {
        string t = File.Exists(TypeSink!) ? File.ReadAllText(TypeSink!) : "";
        var runes = t.EnumerateRunes().ToList();
        int k = Math.Min(n, runes.Count);
        File.WriteAllText(TypeSink!, string.Concat(runes.Take(runes.Count - k)));
        return k;
    }

    // ROMAN_TEST_IDLE=<seconds>: how long voice typing waits in silence before it switches itself off (to test that without waiting a minute)
    public static int? IdleSeconds => Active && int.TryParse(Environment.GetEnvironmentVariable("ROMAN_TEST_IDLE"), out int s) ? s : null;

    // ROMAN_TEST_SAY="open documents": three seconds after launch, act on this sentence as if it had been heard after "Hey Roman"
    // (several sentences: separate them with ;; and they follow each other ROMAN_TEST_SAY_GAP seconds apart, 6 by default)
    public static string? Say => Active ? Environment.GetEnvironmentVariable("ROMAN_TEST_SAY") : null;
    // ROMAN_TEST_NOLAUNCH=1: opening web pages and programs is only logged (a test must not open a browser on your screen)
    public static bool NoLaunch => Active && Environment.GetEnvironmentVariable("ROMAN_TEST_NOLAUNCH") == "1";
    public static int SayGap => int.TryParse(Environment.GetEnvironmentVariable("ROMAN_TEST_SAY_GAP"), out int g) ? Math.Max(1, g) : 6;

    // ROMAN_TEST_CLIP=<file>: the clipboard tools use this file as the clipboard (the real clipboard is not touched)
    public static string? ClipFile => Active ? Environment.GetEnvironmentVariable("ROMAN_TEST_CLIP") : null;

    // ROMAN_TEST_START=typing: start voice typing a couple of seconds after launch (a synthetic voice is not a reliable wake word)
    public static bool StartTypingAtLaunch => Active && Environment.GetEnvironmentVariable("ROMAN_TEST_START") == "typing";

    public static void AttachTo(SpeechRecognitionEngine engine)
    {
        Log.Write($"TEST: listening to the recording {Wav} instead of the microphone");
        engine.SetInputToAudioStream(new PacedWav(Wav!), new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        engine.SpeechDetected += (_, e) => Log.Write($"TEST: Windows detected speech at {e.AudioPosition.TotalSeconds:0.0} s");
        engine.RecognizeCompleted += (_, e) => Log.Write($"TEST: recognition completed ({(e.Error != null ? e.Error.Message : e.Cancelled ? "cancelled" : "end of audio")})");
        engine.AudioStateChanged += (_, e) => Log.Write($"TEST: audio state {e.AudioState}");
    }

    // a recording handed out at the speed it was spoken, followed by endless silence (like an idle microphone)
    sealed class PacedWav : Stream
    {
        readonly byte[] pcm;
        readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        long delivered;

        public PacedWav(string path)
        {
            var b = File.ReadAllBytes(path);
            int pos = 12, start = 44, len = b.Length - 44;
            while (pos + 8 <= b.Length)
            {
                string id = System.Text.Encoding.ASCII.GetString(b, pos, 4);
                int size = BitConverter.ToInt32(b, pos + 4);
                if (id == "data") { start = pos + 8; len = Math.Min(size > 0 ? size : b.Length, b.Length - start); break; }
                pos += 8 + size + (size & 1);
            }
            pcm = new byte[len];
            Array.Copy(b, start, pcm, 0, len);
        }

        const int BytesPerSecond = 32000;

        public override int Read(byte[] buffer, int offset, int count)
        {
            long due = (long)(clock.Elapsed.TotalSeconds * BytesPerSecond) - delivered;
            while (due < 3200)   // wait until at least 0.1 s is due
            {
                Thread.Sleep(20);
                due = (long)(clock.Elapsed.TotalSeconds * BytesPerSecond) - delivered;
            }
            int n = (int)Math.Min(count, due) & ~1;
            for (int i = 0; i < n; i++)
            {
                long p = delivered + i;
                buffer[offset + i] = p < pcm.Length ? pcm[p] : (byte)0;   // silence once the recording is over
            }
            delivered += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 1L << 40;   // endless, like a microphone
        public override long Position { get => delivered; set { } }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => delivered;   // a live source cannot move; say where it is
        public override void SetLength(long v) { }
        public override void Write(byte[] b, int o, int c) { }
    }
}
