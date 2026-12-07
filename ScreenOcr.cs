using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

// Reading the text of a picture with Windows' own offline text recognition. That recognizer is good on paragraphs and unreliable on
// what a quiz page is made of: it silently skips short lines ("A. Ag", "C. 102") and drops symbols out of the middle of a line
// ("3x + 7", "15%", "2^5"). So the whole picture is read first, and then every stretch of ink that no recognised word covers is cut
// out, put on a clean background, enlarged and read again on its own.
static class ScreenOcr
{
    public readonly record struct Word(double Left, double Right, string Text);
    public readonly record struct TextLine(double Top, double Bottom, double Left, double Right, string Text, IReadOnlyList<Word> Words);

    static OcrEngine? engine;

    static OcrEngine Engine()
    {
        engine ??= OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US")) ?? OcrEngine.TryCreateFromUserProfileLanguages();
        return engine ?? throw new InvalidOperationException("Windows has no English text recognition installed (Settings > Time & language > Language & region > English > Optional features).");
    }

    // Windows' recognizer on one picture: its lines, with where each line and each word is
    static async Task<List<TextLine>> RecognizeAsync(Bitmap bmp)
    {
        var eng = Engine();
        Bitmap work = bmp;
        int max = (int)OcrEngine.MaxImageDimension;
        double k = 1;
        if (bmp.Width > max || bmp.Height > max)
        {
            k = Math.Min((double)max / bmp.Width, (double)max / bmp.Height);
            work = new Bitmap(bmp, (int)(bmp.Width * k), (int)(bmp.Height * k));
        }
        using var ms = new MemoryStream();
        work.Save(ms, ImageFormat.Png);
        ms.Position = 0;
        var decoder = await BitmapDecoder.CreateAsync(System.IO.WindowsRuntimeStreamExtensions.AsRandomAccessStream(ms));
        using var soft = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        var result = await eng.RecognizeAsync(soft);
        if (!ReferenceEquals(work, bmp)) work.Dispose();

        var lines = new List<TextLine>();
        foreach (var line in result.Lines)
        {
            if (line.Words.Count == 0) continue;
            var words = line.Words.Select(w => new Word(w.BoundingRect.Left / k, w.BoundingRect.Right / k, w.Text)).ToList();
            lines.Add(new TextLine(line.Words.Min(w => w.BoundingRect.Top) / k, line.Words.Max(w => w.BoundingRect.Bottom) / k, words.Min(w => w.Left), words.Max(w => w.Right), line.Text, words));
        }
        return lines;
    }

    // The text on the picture, in reading order: lines that share a row are joined, and a bigger gap becomes a blank line.
    public static async Task<string> ReadTextAsync(Bitmap bmp) => Layout(await ReadLinesAsync(bmp));

    // Every line of text on the picture and where it is (Windows' recognizer plus the second look at what it skipped)
    public static async Task<List<TextLine>> ReadLinesAsync(Bitmap bmp)
    {
        var lines = await RecognizeAsync(bmp);
        var px = new Pixels(bmp);
        foreach (var band in px.Bands())
        {
            // the words Windows found in this band, and the stretches of ink they leave uncovered
            var words = lines.Where(l => { double mid = (l.Top + l.Bottom) / 2; return mid >= band.Top - 3 && mid <= band.Bottom + 3; }).SelectMany(l => l.Words).ToList();
            foreach (var region in px.Uncovered(band, words))
            {
                var read = await ReadRegionAsync(bmp, band, region);
                foreach (var found in read) Merge(found, lines);
                // something is written here that could not be read: say so (the model is told what "[?]" means), but only right beside
                // text that was read - an icon or a picture on its own is not worth a mark
                bool besideText = words.Any(wd => (wd.Right <= region.Left && region.Left - wd.Right < 1.5 * (band.Bottom - band.Top)) ||
                                                  (wd.Left >= region.Right && wd.Left - region.Right < 1.5 * (band.Bottom - band.Top)));
                if (read.Count == 0 && besideText && region.Right - region.Left >= 10)
                    lines.Add(new TextLine(band.Top, band.Bottom, region.Left, region.Right, "[?]", new List<Word> { new(region.Left, region.Right, "[?]") }));
            }
        }
        return lines;
    }

    // Windows' recognizer alone, nothing added (for tests)
    public static async Task<string> RawAsync(Bitmap bmp) => string.Join(" | ", (await RecognizeAsync(bmp)).Select(l => l.Text));

    // what the second look did, band by band (for tests)
    public static async Task<List<string>> ExplainAsync(Bitmap bmp)
    {
        var report = new List<string>();
        var lines = await RecognizeAsync(bmp);
        report.Add($"first pass: {lines.Count} lines: " + string.Join(" | ", lines.Select(l => l.Text)));
        var px = new Pixels(bmp);
        foreach (var band in px.Bands())
        {
            var words = lines.Where(l => { double mid = (l.Top + l.Bottom) / 2; return mid >= band.Top - 3 && mid <= band.Bottom + 3; }).SelectMany(l => l.Words).ToList();
            var regions = px.Uncovered(band, words);
            report.Add($"band y {band.Top}-{band.Bottom}: {words.Count} words; uncovered: {(regions.Count == 0 ? "none" : string.Join(", ", regions.Select(r => $"x {r.Left}-{r.Right}")))}");
            foreach (var region in regions)
            {
                var read = await ReadRegionAsync(bmp, band, region);
                report.Add($"   region x {region.Left}-{region.Right} read as: " + (read.Count == 0 ? "(nothing)" : string.Join(" | ", read.Select(l => l.Text))));
            }
        }
        return report;
    }

    // A line read a second time: ignored when that text is already there, replaces a shorter reading of the same place, else added.
    static void Merge(TextLine n, List<TextLine> all)
    {
        string a = Squash(n.Text);
        if (a.Length == 0) return;
        for (int i = 0; i < all.Count; i++)
        {
            var e = all[i];
            double v = Math.Min(n.Bottom, e.Bottom) - Math.Max(n.Top, e.Top), h = Math.Min(n.Right, e.Right) - Math.Max(n.Left, e.Left);
            if (v < 0.5 * (n.Bottom - n.Top) || h < 0.3 * (n.Right - n.Left)) continue;
            string b = Squash(e.Text);
            if (b.Contains(a)) return;                      // already there
            if (a.Contains(b)) { all[i] = n; return; }      // the new reading is fuller ("B." -> "B. Gd")
        }
        all.Add(n);
    }

    static string Squash(string s) => new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    const string Sentinel = "the quick brown fox";

    // the phrase above as it may have been read ("the quick brown foe", "the qulck brown fox"), and everything after it
    static string StripSentinel(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"\s*\bthe\s+qu\w*(\s+br\w*.*)?$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();

    // One stretch of a band read on its own: copied onto a clean canvas of the page's own background colour (neighbouring lines would
    // confuse the recognizer), enlarged. A size is accepted when the text found spans most of the ink; otherwise the next size is
    // tried and the one that read the most is kept.
    static async Task<List<TextLine>> ReadRegionAsync(Bitmap bmp, (int Top, int Bottom) band, (int Left, int Right) region)
    {
        List<TextLine> best = new(); int bestChars = 0;
        int bw = region.Right - region.Left + 1, bh = band.Bottom - band.Top + 1;
        Color bg = bmp.GetPixel(Math.Max(0, region.Left - 3), band.Top + bh / 2);
        foreach (var (scale, padX, padY) in new[] { (2.0, 60, 40), (3.0, 80, 50), (4.0, 60, 40), (2.0, 120, 80), (1.5, 60, 40) })
        {
            // A very short line ("B. 6") is not read at all when it is alone. Next to ordinary words of about the same size on the same
            // line it is, so a throw-away phrase is written beside it (in the text colour of the page); what is read of that phrase is
            // cut off again.
            int phraseW = 10 * bh;
            using var canvas = new Bitmap((int)((bw + 2 * padX + phraseW) * scale), (int)((bh + 2 * padY) * scale), PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(canvas))
            {
                g.Clear(bg);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(bmp, new Rectangle((int)(padX * scale), (int)(padY * scale), (int)(bw * scale), (int)(bh * scale)), region.Left, band.Top, bw, bh, GraphicsUnit.Pixel);
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                using var f = new Font("Segoe UI", (float)(bh * 0.95 * scale), GraphicsUnit.Pixel);
                using var brush = new SolidBrush(bg.GetBrightness() > 0.5f ? Color.FromArgb(30, 30, 30) : Color.FromArgb(235, 235, 235));
                g.DrawString(Sentinel, f, brush, (float)((padX + bw + bh) * scale), (float)(padY * scale - 2));
            }
            var found = new List<TextLine>();
            foreach (var l in await RecognizeAsync(canvas))
            {
                string text = StripSentinel(l.Text);
                if (text.Length == 0) continue;
                int n = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;   // the words that are left once the phrase is cut off
                var kept = l.Words.Take(n).ToList();
                found.Add(l with { Text = text, Words = kept, Right = kept.Max(w => w.Right) });
            }
            if (found.Count == 0) continue;
            var mapped = found.Select(l => new TextLine(band.Top + (l.Top / scale - padY), band.Top + (l.Bottom / scale - padY),
                                                         region.Left + (l.Left / scale - padX), region.Left + (l.Right / scale - padX), l.Text,
                                                         l.Words.Select(w => new Word(region.Left + (w.Left / scale - padX), region.Left + (w.Right / scale - padX), w.Text)).ToList())).ToList();
            double span = mapped.Max(l => l.Right) - mapped.Min(l => l.Left);
            int chars = mapped.Sum(l => l.Text.Count(char.IsLetterOrDigit));
            if (span >= 0.7 * bw) return mapped;
            if (chars > bestChars) { best = mapped; bestChars = chars; }
        }
        return best;
    }

    // ---------- looking at the pixels ----------

    sealed class Pixels
    {
        readonly int w, h;
        readonly byte[] gray;
        const int InkDifference = 70;

        public Pixels(Bitmap bmp)
        {
            w = bmp.Width; h = bmp.Height; gray = new byte[w * h];
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[Math.Abs(data.Stride)];
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, w * 4);
                    for (int x = 0; x < w; x++) gray[y * w + x] = (byte)((row[x * 4] * 29 + row[x * 4 + 1] * 150 + row[x * 4 + 2] * 77) >> 8);
                }
            }
            finally { bmp.UnlockBits(data); }
        }

        // the most common brightness in these rows is the background
        int Background(int y0, int y1)
        {
            var hist = new int[256];
            for (int y = y0; y <= y1; y++) for (int x = 0; x < w; x++) hist[gray[y * w + x]]++;
            int bg = 0, best = 0; for (int i = 0; i < 256; i++) if (hist[i] > best) { best = hist[i]; bg = i; }
            return bg;
        }

        // runs of rows that have ink, one text line high
        public List<(int Top, int Bottom)> Bands()
        {
            var bands = new List<(int, int)>();
            int start = -1, gap = 0;
            for (int y = 0; y <= h; y++)
            {
                bool ink = false;
                if (y < h)
                {
                    int bg = Background(y, y), count = 0;
                    for (int x = 0; x < w; x++) if (Math.Abs(gray[y * w + x] - bg) > InkDifference && ++count >= 3) { ink = true; break; }
                }
                if (ink) { if (start < 0) start = y; gap = 0; }
                else if (start >= 0 && (++gap > 3 || y == h))
                {
                    int bottom = y - gap;
                    if (bottom - start + 1 is >= 8 and <= 90) bands.Add((start, bottom));
                    start = -1;
                }
            }
            return bands;
        }

        // the stretches (left, right) of this band that have ink but no recognised word over them; neighbouring stretches are joined
        public List<(int Left, int Right)> Uncovered((int Top, int Bottom) band, List<Word> words)
        {
            int bg = Background(band.Top, band.Bottom), bh = band.Bottom - band.Top + 1;
            var ink = new bool[w];
            for (int x = 0; x < w; x++)
                for (int y = band.Top; y <= band.Bottom; y++)
                    if (Math.Abs(gray[y * w + x] - bg) > InkDifference) { ink[x] = true; break; }

            // the ink columns that no recognised word is over (words are a little wider than their ink: 3 px of slack each side)
            var bare = new bool[w];
            for (int x = 0; x < w; x++) bare[x] = ink[x] && !words.Any(wd => x >= wd.Left - 3 && x <= wd.Right + 3);
            // ... as clusters (a word or a symbol): columns joined across gaps smaller than a letter's width
            int join = Math.Max(6, (int)(0.45 * bh));
            var open = new List<(int L, int R)>();
            int s = -1, last = -1;
            for (int x = 0; x <= w; x++)
            {
                if (x < w && bare[x]) { if (s < 0) s = x; last = x; }
                else if (s >= 0 && (x == w || x - last > join))
                {
                    if (last - s + 1 >= 6) open.Add((s, last));   // anything narrower is a border or a stray mark, not text
                    s = -1;
                }
            }
            // uncovered clusters close together read as one ("3x" "+" "7")
            var regions = new List<(int Left, int Right)>();
            foreach (var c in open)
            {
                if (regions.Count > 0 && c.L - regions[^1].Right < 2.5 * bh) regions[^1] = (regions[^1].Left, c.R);
                else regions.Add((c.L, c.R));
            }
            return regions.Where(r => r.Right - r.Left + 1 <= 0.7 * w).ToList();   // not a picture or a banner
        }
    }

    // ---------- text to copy: lines and paragraphs as they were ----------

    sealed record Row(double Top, double Bottom, double Left, double Right, string Text, bool Wide);

    static readonly System.Text.RegularExpressions.Regex Bullet = new(@"^\s*(?:[•●○◦▪■□▶►·*]|[-–—]\s|\(?\d{1,3}[.)]\s|\(?[A-Za-z][.)]\s)", System.Text.RegularExpressions.RegexOptions.Compiled);

    // mode: "paragraphs" (the default: a line that only wrapped is joined to the next, real line and paragraph breaks stay),
    //       "lines" (every line break exactly as shown), "flat" (everything on one line)
    public static string Reflow(List<TextLine> lines, string mode)
    {
        lines = lines.Where(l => l.Words.Count > 0).OrderBy(l => l.Top).ToList();
        if (lines.Count == 0) return "";
        double typical = lines.Select(l => l.Bottom - l.Top).OrderBy(h => h).ElementAt(lines.Count / 2);

        // rows: pieces that share a line of the page are one row, in the order they are across it (a wide gap = columns or buttons)
        var raw = new List<(double Top, double Bottom, List<Word> Words)>();
        foreach (var l in lines)
        {
            double mid = (l.Top + l.Bottom) / 2;
            if (raw.Count > 0 && mid >= raw[^1].Top && mid <= raw[^1].Bottom)
            {
                var r = raw[^1]; r.Words.AddRange(l.Words); raw[^1] = (r.Top, Math.Max(r.Bottom, l.Bottom), r.Words);
            }
            else raw.Add((l.Top, l.Bottom, l.Words.ToList()));
        }
        var rows = new List<Row>();
        foreach (var r in raw)
        {
            var ws = r.Words.Where(w => w.Text != "[?]").OrderBy(w => w.Left).ToList();
            if (ws.Count == 0) continue;
            var sb = new StringBuilder(); bool wide = false;
            for (int i = 0; i < ws.Count; i++)
            {
                if (i > 0) { bool gap = ws[i].Left - ws[i - 1].Right > 2.5 * typical; wide |= gap; sb.Append(gap ? "    " : " "); }
                sb.Append(ws[i].Text);
            }
            rows.Add(new Row(r.Top, r.Bottom, ws.Min(w => w.Left), ws.Max(w => w.Right), sb.ToString(), wide));
        }
        if (rows.Count == 0) return "";

        if (mode == "flat")
        {
            var flat = new StringBuilder();
            foreach (var r in rows) Join(flat, r.Text, " ");
            return flat.ToString();
        }

        var outp = new StringBuilder();
        // where the text column ends on the right: most full-width lines stop near there, only the last line of a paragraph stops short
        var wideLines = rows.Where(r => !r.Wide && r.Text.Length >= 25).Select(r => r.Right).OrderBy(x => x).ToList();
        double fullRight = wideLines.Count >= 3 ? wideLines[(int)(wideLines.Count * 0.85)] : double.MaxValue;
        for (int i = 0; i < rows.Count; i++)
        {
            var b = rows[i];
            if (i == 0) { outp.Append(b.Text); continue; }
            var a = rows[i - 1];
            double gap = b.Top - a.Bottom;
            if (gap > typical * 0.9) { outp.Append("\n\n").Append(b.Text); continue; }                    // a blank line between paragraphs
            bool wrapped = mode == "paragraphs" && !a.Wide && !b.Wide && a.Right >= fullRight - 2 * typical && b.Left <= a.Left + 1.5 * typical && !Bullet.IsMatch(b.Text);
            if (wrapped) Join(outp, b.Text, " "); else outp.Append('\n').Append(b.Text);
        }
        return outp.ToString();
    }

    // appends a piece to text that continues; a word cut by a hyphen at the end of a line is made whole again
    static void Join(StringBuilder sb, string piece, string sep)
    {
        if (sb.Length == 0) { sb.Append(piece); return; }
        if (sb[^1] == '-' && sb.Length > 1 && char.IsLetter(sb[^2]) && piece.Length > 0 && char.IsLower(piece[0])) { sb.Length--; sb.Append(piece); return; }
        sb.Append(sep).Append(piece);
    }

    public static string Layout(List<TextLine> lines)
    {
        if (lines.Count == 0) return "";
        lines = lines.OrderBy(l => l.Top).ToList();
        double typical = lines.Select(l => l.Bottom - l.Top).OrderBy(h => h).ElementAt(lines.Count / 2);
        // the words of lines that share a row go in one row, in order of where they are (so a piece read separately lands in its place)
        var rows = new List<(double Top, double Bottom, List<Word> Words)>();
        foreach (var l in lines)
        {
            double mid = (l.Top + l.Bottom) / 2;
            if (rows.Count > 0 && mid >= rows[^1].Top && mid <= rows[^1].Bottom)
            {
                var row = rows[^1];
                row.Words.AddRange(l.Words);
                rows[^1] = (row.Top, Math.Max(row.Bottom, l.Bottom), row.Words);
            }
            else rows.Add((l.Top, l.Bottom, l.Words.ToList()));
        }
        var sb = new StringBuilder(); double prevBottom = rows[0].Top;
        foreach (var row in rows)
        {
            if (row.Top - prevBottom > typical * 0.9 && sb.Length > 0) sb.AppendLine();
            var ordered = row.Words.OrderBy(w => w.Left).ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                if (i > 0) sb.Append(ordered[i].Left - ordered[i - 1].Right > 2.5 * typical ? "   " : " ");   // a wide gap: separate columns or buttons
                sb.Append(ordered[i].Text);
            }
            sb.AppendLine();
            prevBottom = row.Bottom;
        }
        return sb.ToString().TrimEnd();
    }
}
