using System.Text;
using System.Text.RegularExpressions;

// Turns "what Whisper heard" into one of the configured command phrases (or nothing).
static class CommandMatcher
{
    static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
        { "please", "hey", "roman", "can", "you", "could", "would", "kindly", "the", "a", "now", "just", "um", "uh", "ok", "okay" };

    // Whisper hears the whole phrase: drop annotations like "(music)", the wake word, and trailing punctuation.
    public static string Clean(string raw, string wake)
    {
        string s = Regex.Replace(raw, @"\[[^\]]*\]|\([^)]*\)", " ").Trim();
        s = Regex.Replace(s, @"^\W*" + Regex.Escape(wake).Replace(@"\ ", @"[\s,]+") + @"\W*", "", RegexOptions.IgnoreCase);
        return s.Trim().TrimEnd('.', ',', '?', '!', ' ');
    }

    static readonly string[] Ones = { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
        "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen" };
    static readonly string[] Tens = { "", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety" };

    // Whisper writes "Volume 20"; phrases are spelled "volume twenty"
    static string NumberWords(int n) =>
        n < 20 ? Ones[n] : n < 100 ? Tens[n / 10] + (n % 10 > 0 ? " " + Ones[n % 10] : "") : "one hundred";

    // Does the transcript start with the wake word? Compared letter-by-letter so "Hey, Roman." and "Hey RomanMute!" both count
    // while "Hey Norman" does not. Returns what follows the wake word.
    public static bool StartsWithWake(string heard, string wake, out string rest)
    {
        string wakeCompact = Regex.Replace(wake.ToLowerInvariant(), @"[^a-z0-9]", "");
        var sb = new StringBuilder(); int i = 0;
        for (; i < heard.Length && sb.Length < wakeCompact.Length; i++)
            if (char.IsLetterOrDigit(heard[i])) sb.Append(char.ToLowerInvariant(heard[i]));
        rest = "";
        if (wakeCompact.Length == 0 || sb.ToString() != wakeCompact) return false;
        rest = heard[i..].Trim(' ', ',', '.', '!', '?', ':', ';').Trim();
        return true;
    }

    public static string Normalize(string s)
    {
        var sb = new StringBuilder();
        foreach (var tok in Regex.Split(s.ToLowerInvariant(), @"[^a-z0-9]+"))
        {
            if (tok.Length == 0 || Filler.Contains(tok)) continue;
            sb.Append(tok.Length <= 3 && int.TryParse(tok, out int n) && n <= 100 ? NumberWords(n) : tok).Append(' ');
        }
        return sb.ToString().Trim();
    }

    static int Lev(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }

    // 0..1 similarity of two already-normalized strings
    public static double Similarity(string a, string b) =>
        a.Length == 0 || b.Length == 0 ? 0 : 1.0 - (double)Lev(a, b) / Math.Max(a.Length, b.Length);

    static double Score(string heard, string phrase)
    {
        if (heard.Length == 0 || phrase.Length == 0) return 0;
        if (heard == phrase) return 1.0;
        double sim = 1.0 - (double)Lev(heard, phrase) / Math.Max(heard.Length, phrase.Length);
        // the phrase spoken inside a slightly longer sentence ("... open valorant game")
        var h = heard.Split(' '); var p = phrase.Split(' ');
        if (h.Length <= p.Length + 2 && (" " + heard + " ").Contains(" " + phrase + " ")) sim = Math.Max(sim, 0.9);
        return sim;
    }

    // best phrase, its score, and how far ahead of the runner-up it is
    public static (string? Phrase, double Score, double Margin) Best(string heard, IEnumerable<string> phrases)
    {
        string h = Normalize(heard);
        string? best = null; double s1 = 0, s2 = 0;
        foreach (var raw in phrases.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            double s = Score(h, Normalize(raw));
            if (s > s1) { s2 = s1; s1 = s; best = raw; } else if (s > s2) s2 = s;
        }
        return (best, s1, s1 - s2);
    }

    // With unclear audio Whisper can parrot its own prompt (the phrase list) back.
    public static bool IsEcho(string heard, IEnumerable<string> phrases)
    {
        string h = " " + Normalize(heard) + " ";
        return phrases.Select(Normalize).Distinct().Count(p => p.Length > 0 && h.Contains(" " + p + " ")) >= 3;
    }
}
