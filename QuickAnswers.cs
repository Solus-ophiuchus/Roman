using System.Globalization;
using System.Text.RegularExpressions;

// "What's 15% of 240?", "12 times 13", "convert 5 miles to kilometers", "what time is it", "how much battery is left", "how much space is
// free on C": answers that need no language model and no internet, worked out in code (so the arithmetic is exact) and shown on screen.
// Nothing is read aloud.

sealed record QuickAnswer(string Title, string Body, bool Ok = true);

// Number words and a small exact calculator.
static class Calc
{
    static readonly Dictionary<string, int> Units = new()
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9,
        ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14, ["fifteen"] = 15, ["sixteen"] = 16, ["seventeen"] = 17,
        ["eighteen"] = 18, ["nineteen"] = 19,
    };
    static readonly Dictionary<string, int> Tens = new()
        { ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fourty"] = 40, ["fifty"] = 50, ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90 };
    static readonly Dictionary<string, double> Scales = new() { ["thousand"] = 1e3, ["million"] = 1e6, ["billion"] = 1e9 };

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // "twenty five point five" -> "25.5"; "a hundred and two" -> "102"; "one and a half" -> "1.5"; everything else is left as it is.
    public static string NumberWordsToDigits(string orig, bool keepCase = false)
    {
        string s = orig.ToLowerInvariant();
        string copy = keepCase && orig.Length == s.Length ? orig : s;   // the words that aren't numbers keep their capital letters when asked
        var ms = Regex.Matches(s, @"[a-z]+(?:['/][a-z]+)*|\d+(?:\.\d+)?|\S");
        var toks = ms.Select(m => m.Value).ToList();
        var sb = new System.Text.StringBuilder(); int pos = 0;
        for (int i = 0; i < toks.Count;)
        {
            if (!TryNumber(toks, i, out double value, out int used)) { i++; continue; }
            int first = i; i += used; string text = value.ToString(Inv);
            // "... point five"
            if (i + 1 < toks.Count && toks[i] == "point" && IsDigitToken(toks[i + 1]))
            {
                var frac = new System.Text.StringBuilder(); int j = i + 1;
                while (j < toks.Count && IsDigitToken(toks[j])) { frac.Append(DigitOf(toks[j])); j++; }
                text = value.ToString(Inv) + "." + frac; i = j;
            }
            // "one and a half"
            else if (i + 2 < toks.Count && toks[i] == "and" && toks[i + 1] is "a" or "an" && toks[i + 2] == "half") { text = (value + 0.5).ToString(Inv); i += 3; }
            sb.Append(copy, pos, ms[first].Index - pos).Append(text);
            pos = ms[i - 1].Index + ms[i - 1].Length;
        }
        sb.Append(copy, pos, copy.Length - pos);
        return sb.ToString();
    }

    static bool IsDigitToken(string t) => (Units.TryGetValue(t, out int v) && v <= 9) || (t.Length == 1 && char.IsDigit(t[0]));
    static string DigitOf(string t) => t.Length == 1 && char.IsDigit(t[0]) ? t : Units[t].ToString();

    // a run of number words starting at i: "one hundred and five", "twenty five", "a thousand"; false when it isn't a number
    static bool TryNumber(List<string> t, int i, out double value, out int used)
    {
        value = 0; used = 0;
        double total = 0, current = 0; int j = i; bool any = false;
        // "a hundred" / "a thousand" / "a dozen" / "half" are numbers; "a" and "an" alone are not
        bool article = false;
        if (t[j] is "a" or "an")
        {
            if (j + 1 < t.Count && t[j + 1] is "hundred" or "thousand" or "million" or "billion" or "dozen") { j++; article = true; }
            else return false;
        }
        // what the last word was: 0 nothing yet, 1 a digit word, 2 a teen, 3 a tens word, 4 hundred, 5 thousand/million
        int kind = 0, lastGood = j;
        for (; j < t.Count; j++)
        {
            string w = t[j];
            if (Units.TryGetValue(w, out int u))
            {
                if (u < 10) { if (kind is 1 or 2) break; current += u; kind = 1; }
                else { if (kind is 1 or 2 or 3) break; current += u; kind = 2; }
            }
            else if (Tens.TryGetValue(w, out int tn)) { if (kind is 1 or 2 or 3) break; current += tn; kind = 3; }
            else if (w == "hundred") { if (kind == 0 && !article) break; if (kind is 4) break; current = (current == 0 ? 1 : current) * 100; kind = 4; }
            else if (w == "dozen") { current = (current == 0 ? 1 : current) * 12; kind = 5; }
            else if (Scales.TryGetValue(w, out double sc)) { if (kind == 0 && !article) break; total += (current == 0 ? 1 : current) * sc; current = 0; kind = 5; }
            else if (w == "and" && kind is 4 or 5 && j + 1 < t.Count && (Units.ContainsKey(t[j + 1]) || Tens.ContainsKey(t[j + 1]))) { continue; }   // "one hundred AND five"
            else break;
            any = true; lastGood = j;
        }
        if (!any) return false;
        value = total + current; used = lastGood - i + 1;
        return true;
    }

    // ---------- evaluating ----------

    sealed class Parser
    {
        readonly string s; int i;
        public Parser(string s) { this.s = s; }
        char Peek() { while (i < s.Length && s[i] == ' ') i++; return i < s.Length ? s[i] : '\0'; }
        public bool AtEnd => Peek() == '\0';

        public double Expr()
        {
            var (v, _) = Term();
            while (Peek() is '+' or '-')
            {
                char op = s[i++];
                var (r, pct) = Term();
                if (pct) r = v * r;   // "200 + 10%" is 200 plus a tenth of 200
                v = op == '+' ? v + r : v - r;
            }
            return v;
        }

        (double, bool) Term()
        {
            var (v, pct) = Unary();
            while (Peek() is '*' or '/' or 'm')
            {
                char op = s[i++]; var (r, _) = Unary();
                if (op == '/' && r == 0) throw new DivideByZeroException();
                v = op == '*' ? v * r : op == '/' ? v / r : (r == 0 ? throw new DivideByZeroException() : v % r);
                pct = false;
            }
            return (v, pct);
        }

        (double, bool) Unary()
        {
            if (Peek() == '-') { i++; var (v, p) = Unary(); return (-v, p); }
            if (Peek() == '+') { i++; return Unary(); }
            return Power();
        }

        (double, bool) Power()
        {
            var (b, pct) = Primary();
            if (Peek() == '^') { i++; var (e, _) = Unary(); return (Math.Pow(b, e), false); }
            return (b, pct);
        }

        (double, bool) Primary()
        {
            if (Peek() == '(') { i++; double v = Expr(); if (Peek() != ')') throw new FormatException(); i++; return (v, false); }
            if (Peek() == 'r' && string.CompareOrdinal(s, i, "root(", 0, 5) == 0) { i += 5; double v = Expr(); if (Peek() != ')') throw new FormatException(); i++; return (Math.Sqrt(v), false); }
            Peek();
            int start = i;
            while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++;
            if (i == start) throw new FormatException();
            double n = double.Parse(s[start..i], Inv);
            if (Peek() == '%') { i++; return (n / 100, true); }
            return (n, false);
        }
    }

    // digits and + - * / ^ ( ) % only ("mod" is written m, a square root root(...)); null when it isn't arithmetic
    public static double? Evaluate(string expr)
    {
        try
        {
            var p = new Parser(expr);
            double v = p.Expr();
            return p.AtEnd && double.IsFinite(v) ? v : null;
        }
        catch (DivideByZeroException) { throw; }
        catch { return null; }
    }

    // the words of an arithmetic question as symbols: "12 times 13" -> "12 * 13"
    public static string Symbols(string s)
    {
        s = s.ToLowerInvariant().Replace('×', '*').Replace('÷', '/').Replace('−', '-').Replace('–', '-');
        s = Regex.Replace(s, @"(?<=\d)\s*x\s*(?=\d)", " * ");
        s = Regex.Replace(s, @"\b(?:square root of|the square root of)\s+(\d+(?:\.\d+)?)", "root($1)");
        s = Regex.Replace(s, @"\b(\d+(?:\.\d+)?)\s*(?:squared|square)\b", "($1^2)");
        s = Regex.Replace(s, @"\b(\d+(?:\.\d+)?)\s*(?:cubed|cube)\b", "($1^3)");
        s = Regex.Replace(s, @"\b(?:to the power of|to the power|raised to the power of|raised to|power of|to the)\b", " ^ ");
        s = Regex.Replace(s, @"\b(?:multiplied by|multiply by|times|multiplied|into)\b", " * ");
        s = Regex.Replace(s, @"\b(?:divided by|divide by|divided|over)\b", " / ");
        s = Regex.Replace(s, @"\b(?:plus|add|and)\b", " + ");
        s = Regex.Replace(s, @"\b(?:minus|subtract|take away|less)\b", " - ");
        s = Regex.Replace(s, @"\b(?:modulo|mod|remainder of)\b", " m ");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    public static string Format(double v)
    {
        if (v == 0) return "0";
        double a = Math.Abs(v);
        if (a >= 1e15 || a < 1e-6) return v.ToString("0.#####E+0", Inv);
        int digits = Math.Clamp(7 - ((int)Math.Floor(Math.Log10(a)) + 1), 0, 10);   // 7 significant digits: 0.5283441, 16.09344, 20,234.28
        double r = Math.Round(v, digits);
        return r.ToString("#,##0.##########", Inv);
    }

    // "root(144)" -> "square root of 144"; for the screen
    public static string Pretty(string expr) =>
        Regex.Replace(Regex.Replace(Regex.Replace(Regex.Replace(expr, @"\s+", ""), @"root\(([^)]*)\)", "√$1").Replace("*", " × ").Replace("/", " ÷ ").Replace("+", " + ").Replace("m", " mod "),
            @"(?<=[\d)])-(?=[\d(])", " − "), @"\s+", " ").Trim();

    // ---------- arithmetic found in other text (the screen question reader asks for this) ----------

    // Exact results for what a question asks for in numbers: "what is 15% of 240", "12 x 13", "square root of 144", "3 + 4 * 2".
    // Returns "15% of 240 = 36"-style notes. Nothing is guessed: only what parses cleanly.
    public static List<(string Note, double Value)> FindIn(string text)
    {
        var found = new List<(string, double)>();
        foreach (var raw in text.Split('\n'))
        {
            string line = NumberWordsToDigits(raw.Replace('×', '*').Replace('÷', '/').Replace('−', '-').Replace(",", ""));
            line = Regex.Replace(line, @"(?<=\d)\s*[xX]\s*(?=\d)", " * ");   // "4 x 2"
            // the screen reader often writes a raised "5" (2^5) as "2A5"; in a line that is plainly a sum, that is what it is
            if (Regex.IsMatch(line, @"\b(?:value of|evaluate|calculate|compute|simplify|what is|find|solve)\b|[-+*/=]")) line = Regex.Replace(line, @"(?<=\d)[aA](?=\d)", "^");
            // "15% of 240"
            foreach (Match m in Regex.Matches(line, @"(\d+(?:\.\d+)?)\s*(?:%|percent)\s+of\s+(\d+(?:\.\d+)?)"))
            {
                double v = double.Parse(m.Groups[1].Value, Inv) * double.Parse(m.Groups[2].Value, Inv) / 100;
                found.Add(($"{m.Groups[1].Value}% of {m.Groups[2].Value} = {Format(v)}", v));
            }
            // "square root of 144"
            foreach (Match m in Regex.Matches(line, @"square root of\s+(\d+(?:\.\d+)?)"))
            {
                double v = Math.Sqrt(double.Parse(m.Groups[1].Value, Inv));
                found.Add(($"square root of {m.Groups[1].Value} = {Format(v)}", v));
            }
            // a chain of numbers and operators: "12 x 13", "3 + 4 * 2", "2^5", "(8 + 4) / 3"
            foreach (Match m in Regex.Matches(line, @"(?<![\w.])\(*\d+(?:\.\d+)?\)*(?:\s*[-+*/^]\s*\(*\d+(?:\.\d+)?\)*)+(?![\w.])(?!\s*[-+*/^%]\s*\(*\d)"))   // (not a piece of a longer sum: that would give a wrong result)
            {
                string e = Regex.Replace(m.Value, @"\s+", "");
                if (Regex.IsMatch(e, @"^\d+-\d+(-\d+)?$") && Regex.IsMatch(line, @"\d{1,2}-\d{1,2}-\d{2,4}|\d+-\d+-\d+")) continue;   // a date or a range, not a subtraction
                if (!Regex.IsMatch(e, @"[+*/^]") && Regex.IsMatch(line, @"\b(?:pages?|chapters?|years?|lines?|between)\b")) continue;
                try
                {
                    double? v = Evaluate(e);
                    if (v != null) found.Add(($"{Pretty(e)} = {Format(v.Value)}", v.Value));
                }
                catch (DivideByZeroException) { }
            }
        }
        return found.GroupBy(f => f.Item1).Select(g => g.First()).Take(6).ToList();
    }
}

static class QuickAnswers
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    // The answer to a spoken question, or null when the sentence is not one of these. raw = what Whisper heard (wake word removed).
    public static QuickAnswer? Try(string raw)
    {
        string s = Regex.Replace(raw.ToLowerInvariant().Replace('’', '\''), @"\s+", " ").Trim();
        s = Regex.Replace(s, @"^(?:hey\s+)?(?:roman[\s,]+)?(?:please[\s,]+)?", "").Trim();
        s = s.TrimEnd('.', '?', '!', ' ', ',');
        if (s.Length < 4 || s.Split(' ').Length > 24) return null;
        return TimeAndDate(s) ?? Battery(s) ?? Disk(s) ?? Conversion(s) ?? Maths(s);
    }

    // ---------- time and date ----------

    static readonly Dictionary<string, string> Zones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["london"] = "GMT Standard Time", ["uk"] = "GMT Standard Time", ["paris"] = "W. Europe Standard Time", ["berlin"] = "W. Europe Standard Time",
        ["rome"] = "W. Europe Standard Time", ["madrid"] = "Romance Standard Time", ["amsterdam"] = "W. Europe Standard Time", ["moscow"] = "Russian Standard Time",
        ["dubai"] = "Arabian Standard Time", ["abu dhabi"] = "Arabian Standard Time", ["delhi"] = "India Standard Time", ["new delhi"] = "India Standard Time",
        ["mumbai"] = "India Standard Time", ["kochi"] = "India Standard Time", ["bangalore"] = "India Standard Time", ["chennai"] = "India Standard Time",
        ["kolkata"] = "India Standard Time", ["india"] = "India Standard Time", ["singapore"] = "Singapore Standard Time", ["tokyo"] = "Tokyo Standard Time",
        ["japan"] = "Tokyo Standard Time", ["sydney"] = "AUS Eastern Standard Time", ["melbourne"] = "AUS Eastern Standard Time", ["new york"] = "Eastern Standard Time",
        ["toronto"] = "Eastern Standard Time", ["chicago"] = "Central Standard Time", ["denver"] = "Mountain Standard Time", ["los angeles"] = "Pacific Standard Time",
        ["san francisco"] = "Pacific Standard Time", ["seattle"] = "Pacific Standard Time", ["vancouver"] = "Pacific Standard Time", ["beijing"] = "China Standard Time",
        ["shanghai"] = "China Standard Time", ["hong kong"] = "China Standard Time", ["seoul"] = "Korea Standard Time", ["cairo"] = "Egypt Standard Time",
        ["johannesburg"] = "South Africa Standard Time", ["karachi"] = "Pakistan Standard Time", ["dhaka"] = "Bangladesh Standard Time", ["kathmandu"] = "Nepal Standard Time",
        ["colombo"] = "Sri Lanka Standard Time", ["doha"] = "Arab Standard Time", ["riyadh"] = "Arab Standard Time", ["istanbul"] = "Turkey Standard Time",
        ["sao paulo"] = "E. South America Standard Time", ["mexico city"] = "Central Standard Time (Mexico)", ["auckland"] = "New Zealand Standard Time",
        ["utc"] = "UTC", ["gmt"] = "UTC",
    };

    static QuickAnswer? TimeAndDate(string s)
    {
        var now = DateTime.Now;
        var m = Regex.Match(s, @"^(?:what(?:'s| is)?\s+)?(?:the\s+)?(?:current\s+)?time(?:\s+is\s+it)?(?:\s+(?:right\s+)?now)?(?:\s+(?:in|at)\s+(?<city>[a-z ]+?))?$|^what time is it(?:\s+(?:right\s+)?now)?(?:\s+(?:in|at)\s+(?<city2>[a-z ]+?))?$|^(?:tell me|give me)\s+the time$", Ci);
        if (m.Success)
        {
            string city = (m.Groups["city"].Success ? m.Groups["city"].Value : m.Groups["city2"].Value).Trim();
            if (city.Length == 0) return new QuickAnswer(now.ToString("h:mm tt", Inv), now.ToString("dddd, d MMMM yyyy", Inv));
            city = Regex.Replace(city, @"^(?:the\s+)", "");
            if (!Zones.TryGetValue(city, out string? id))
                return new QuickAnswer("I don't know that place", "Roman is offline, so it only knows the time in " + string.Join(", ", Zones.Keys.Where(k => k.Length > 3).Take(12)) + " and some other big cities.", false);
            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById(id);
                var there = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, tz);
                string cityName = Inv.TextInfo.ToTitleCase(city);
                return new QuickAnswer(there.ToString("h:mm tt", Inv), $"{cityName}: {there:dddd, d MMMM}  (your time {now:h:mm tt})");
            }
            catch { return new QuickAnswer("Couldn't find that time zone", "Windows doesn't know the time zone for " + city + ".", false); }
        }

        m = Regex.Match(s, @"^(?:what(?:'s| is)?\s+)?(?:the\s+)?(?:(?:today'?s|todays|current)\s+date|date(?:\s+today)?|date\s+is\s+it(?:\s+today)?|(?:today'?s|todays)\s+date)(?:\s+today)?$|^what(?:'s| is)?\s+(?:the\s+)?(?:date|day)\s+(?:is\s+it\s+)?(?<when>today|tomorrow|yesterday)$|^what day (?:is it|is today|of the week is it)(?:\s+today)?$|^what(?:'s| is) today$|^what day (?:will it be|is it) (?<when2>tomorrow)$|^what day (?:was it) (?<when3>yesterday)$|^what(?:'s| is) the day today$", Ci);
        if (m.Success)
        {
            string when = (m.Groups["when"].Success ? m.Groups["when"].Value : m.Groups["when2"].Success ? m.Groups["when2"].Value : m.Groups["when3"].Value).ToLowerInvariant();
            var d = when == "tomorrow" ? now.AddDays(1) : when == "yesterday" ? now.AddDays(-1) : now;
            string label = when.Length > 0 ? char.ToUpperInvariant(when[0]) + when[1..] : "Today";
            return new QuickAnswer(d.ToString("dddd, d MMMM", Inv), $"{label}: {d.ToString("dddd, d MMMM yyyy", Inv)}");
        }
        return null;
    }

    // ---------- battery ----------

    static QuickAnswer? Battery(string s)
    {
        if (!Regex.IsMatch(s, @"^(?:what(?:'s| is)?\s+)?(?:(?:the|my)\s+)?(?:battery(?:\s+(?:level|percentage|percent|life|status|left|charge|remaining))?(?:\s+(?:level|left|remaining|status))?(?:\s+(?:is it|now|right now|at))?|how much battery(?:\s+(?:do i have|is|have i got|left|do we have|remaining))*(?:\s+left)?|how much charge(?:\s+(?:is|do i have))?(?:\s+left)?|is (?:my )?(?:laptop|pc|computer|battery) (?:charging|plugged in))$|^battery(?: (?:level|percentage|percent|life|status))?$", Ci)) return null;
        var p = SystemInformation.PowerStatus;
        if (p.BatteryChargeStatus.HasFlag(BatteryChargeStatus.NoSystemBattery))
            return new QuickAnswer("No battery", "This PC runs on mains power only.");
        int pct = (int)Math.Round(p.BatteryLifePercent * 100);
        string state = p.PowerLineStatus == PowerLineStatus.Online
            ? (pct >= 99 ? "Plugged in, fully charged" : "Plugged in, charging")
            : p.BatteryLifeRemaining > 0 ? $"On battery, about {FormatSpan(TimeSpan.FromSeconds(p.BatteryLifeRemaining))} left" : "On battery";
        return new QuickAnswer($"Battery {pct}%", state);
    }

    static string FormatSpan(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{Math.Max(1, t.Minutes)} min";

    // ---------- disk space ----------

    static QuickAnswer? Disk(string s)
    {
        var m = Regex.Match(s, @"^(?:what(?:'s| is)?\s+)?(?:how much\s+)?(?:(?:the\s+)?(?:free\s+|disk\s+|drive\s+|storage\s+|hard drive\s+)*(?:space|storage)|(?:the\s+)?(?:disk|drive|storage|hard drive))(?:\s+(?:is\s+)?(?:left|free|available|remaining|do i have|have i got|is left))*(?:\s+(?:on|in|of|for)\s+(?:(?:my|the)\s+)?(?:drive\s+)?(?<d>[a-z])(?:\s+drive|:)?)?(?:\s+(?:is\s+)?(?:left|free|available|remaining))*$", Ci);
        if (!m.Success) m = Regex.Match(s, @"^how much (?:free |disk )?(?:space|storage) (?:is |do i have |have i got )?(?:left|free|available)?\s*(?:on|in) (?:(?:my|the) )?(?:drive )?(?<d>[a-z])(?: drive|:)?$", Ci);
        if (!m.Success || !Regex.IsMatch(s, @"\b(space|storage|disk|drive)\b")) return null;
        var drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).ToList();
        if (m.Groups["d"].Success)
        {
            string letter = m.Groups["d"].Value.ToUpperInvariant();
            var one = drives.FirstOrDefault(d => d.Name.StartsWith(letter, StringComparison.OrdinalIgnoreCase));
            if (one == null) return new QuickAnswer($"No drive {letter}:", "These drives are here: " + string.Join(", ", drives.Select(d => d.Name.TrimEnd('\\'))), false);
            return new QuickAnswer($"{letter}: {Size(one.AvailableFreeSpace)} free", $"of {Size(one.TotalSize)}  ({100 - 100.0 * one.AvailableFreeSpace / one.TotalSize:0}% used)");
        }
        if (drives.Count == 0) return new QuickAnswer("No drives found", "", false);
        var sysDrive = drives.FirstOrDefault(d => d.Name.StartsWith(Path.GetPathRoot(Environment.SystemDirectory)!.Substring(0, 1), StringComparison.OrdinalIgnoreCase)) ?? drives[0];
        return new QuickAnswer($"{sysDrive.Name.TrimEnd('\\')} {Size(sysDrive.AvailableFreeSpace)} free",
            string.Join("\n", drives.Select(d => $"{d.Name.TrimEnd('\\')}  {Size(d.AvailableFreeSpace)} free of {Size(d.TotalSize)}")));
    }

    static string Size(long bytes) => bytes >= 1L << 40 ? $"{bytes / 1099511627776.0:0.##} TB" : bytes >= 1L << 30 ? $"{bytes / 1073741824.0:0.#} GB" : $"{bytes / 1048576.0:0} MB";

    // ---------- unit conversion ----------

    sealed record Unit(string Cat, double Factor, string Label);

    static readonly Dictionary<string, Unit> UnitTable = BuildUnits();

    static Dictionary<string, Unit> BuildUnits()
    {
        var d = new Dictionary<string, Unit>(StringComparer.OrdinalIgnoreCase);
        void Add(string cat, double f, string label, params string[] names) { var u = new Unit(cat, f, label); foreach (var n in names) d[n] = u; }
        Add("length", 0.001, "mm", "millimeter", "millimeters", "millimetre", "millimetres", "mm");
        Add("length", 0.01, "cm", "centimeter", "centimeters", "centimetre", "centimetres", "cm", "cms");
        Add("length", 1, "m", "meter", "meters", "metre", "metres");
        Add("length", 1000, "km", "kilometer", "kilometers", "kilometre", "kilometres", "km", "kms", "kay em");
        Add("length", 0.0254, "inches", "inch", "inches");
        Add("length", 0.3048, "feet", "foot", "feet", "ft");
        Add("length", 0.9144, "yards", "yard", "yards", "yd", "yds");
        Add("length", 1609.344, "miles", "mile", "miles", "mi");
        Add("length", 1852, "nautical miles", "nautical mile", "nautical miles");
        Add("mass", 1e-6, "mg", "milligram", "milligrams", "mg");
        Add("mass", 0.001, "g", "gram", "grams", "gramme", "grammes", "gm");
        Add("mass", 1, "kg", "kilogram", "kilograms", "kilo", "kilos", "kg", "kgs", "kilogramme", "kilogrammes");
        Add("mass", 1000, "tonnes", "tonne", "tonnes", "metric ton", "metric tons", "ton", "tons");
        Add("mass", 0.028349523125, "oz", "ounce", "ounces", "oz");
        Add("mass", 0.45359237, "lb", "pound", "pounds", "lb", "lbs");
        Add("mass", 6.35029318, "stone", "stone", "stones");
        Add("volume", 0.001, "ml", "milliliter", "milliliters", "millilitre", "millilitres", "ml", "mls");
        Add("volume", 1, "l", "liter", "liters", "litre", "litres", "l");
        Add("volume", 3.785411784, "gallons", "gallon", "gallons", "gal");
        Add("volume", 0.946352946, "quarts", "quart", "quarts", "qt");
        Add("volume", 0.473176473, "pints", "pint", "pints", "pt");
        Add("volume", 0.2365882365, "cups", "cup", "cups");
        Add("volume", 0.0295735295625, "fl oz", "fluid ounce", "fluid ounces", "fl oz", "floz");
        Add("volume", 0.0147867648, "tablespoons", "tablespoon", "tablespoons", "tbsp");
        Add("volume", 0.00492892159, "teaspoons", "teaspoon", "teaspoons", "tsp");
        Add("volume", 1000, "m³", "cubic meter", "cubic meters", "cubic metre", "cubic metres");
        Add("area", 1, "m²", "square meter", "square meters", "square metre", "square metres", "sq m", "sqm");
        Add("area", 1e6, "km²", "square kilometer", "square kilometers", "square kilometre", "square kilometres", "sq km");
        Add("area", 0.09290304, "sq ft", "square foot", "square feet", "sq ft", "sqft");
        Add("area", 0.00064516, "sq in", "square inch", "square inches", "sq in");
        Add("area", 0.83612736, "sq yd", "square yard", "square yards", "sq yd");
        Add("area", 4046.8564224, "acres", "acre", "acres");
        Add("area", 10000, "hectares", "hectare", "hectares", "ha");
        Add("area", 2589988.110336, "sq mi", "square mile", "square miles", "sq mi");
        Add("speed", 1, "m/s", "meters per second", "metres per second", "m/s");
        Add("speed", 1 / 3.6, "km/h", "kilometers per hour", "kilometres per hour", "kilometer per hour", "kilometre per hour", "kmh", "kmph", "kph", "km/h");
        Add("speed", 0.44704, "mph", "miles per hour", "mile per hour", "mph");
        Add("speed", 0.514444444, "knots", "knot", "knots", "kt", "kts");
        Add("data", 0.125, "bits", "bit", "bits");
        Add("data", 1, "bytes", "byte", "bytes");
        Add("data", 1024, "KB", "kilobyte", "kilobytes", "kb");
        Add("data", 1048576, "MB", "megabyte", "megabytes", "mb");
        Add("data", 1073741824, "GB", "gigabyte", "gigabytes", "gb");
        Add("data", 1099511627776, "TB", "terabyte", "terabytes", "tb");
        Add("time", 0.001, "ms", "millisecond", "milliseconds", "ms");
        Add("time", 1, "seconds", "second", "seconds", "sec", "secs");
        Add("time", 60, "minutes", "minute", "minutes", "min", "mins");
        Add("time", 3600, "hours", "hour", "hours", "hr", "hrs");
        Add("time", 86400, "days", "day", "days");
        Add("time", 604800, "weeks", "week", "weeks");
        Add("temp", 0, "°C", "celsius", "centigrade", "degrees celsius", "c");
        Add("temp", 1, "°F", "fahrenheit", "degrees fahrenheit", "f");
        Add("temp", 2, "K", "kelvin");
        return d;
    }

    static readonly string UnitAlt = string.Join("|", UnitTable.Keys.Concat(new[] { "dollar", "dollars", "usd", "rupee", "rupees", "inr", "euro", "euros", "eur", "yen", "jpy", "pound sterling", "pounds sterling", "gbp", "dirham", "dirhams", "aed", "riyal", "riyals", "bucks", "cents" })
        .Distinct().OrderByDescending(k => k.Length).Select(Regex.Escape));
    static readonly Regex Currency = new(@"\b(?:dollars?|usd|rupees?|inr|euros?|eur|yen|jpy|pounds? sterling|gbp|dirhams?|aed|riyals?|bucks|cents)\b", Ci);

    const string Num = @"(?<v>-?\d+(?:\.\d+)?)";
    static readonly Regex[] ConvertForms =
    {
        new(@"^(?:what(?:'s| is)?\s+)?(?:convert|change|turn)\s+" + Num + @"\s*(?:degrees?\s+)?(?<from>" + "(?:" + UnitAlt + @"))\s+(?:to|into|in|as)\s+(?:degrees?\s+)?(?<to>(?:" + UnitAlt + @"))$", Ci),
        new(@"^how (?:many|much)\s+(?<to>(?:" + UnitAlt + @"))\s+(?:are |is |do i get |would i get )?(?:there\s+)?(?:in|inside|per|make up|are in)\s+(?:a |an |one |1 )?" + Num + @"?\s*(?:degrees?\s+)?(?<from>(?:" + UnitAlt + @"))$", Ci),
        new(@"^(?:what(?:'s| is)?\s+)?" + Num + @"\s*(?:degrees?\s+)?(?<from>(?:" + UnitAlt + @"))\s+(?:to|in|into|equals?|is how many|is what in|as)\s+(?:degrees?\s+)?(?<to>(?:" + UnitAlt + @"))$", Ci),
    };

    static QuickAnswer? Conversion(string s)
    {
        s = Calc.NumberWordsToDigits(s);
        s = Regex.Replace(s, @"°\s*", " ").Replace("’", "'");
        s = Regex.Replace(s, @"(\d+(?:\.\d+)?)\s*(?:feet|foot|ft|')\s*(\d+(?:\.\d+)?)\s*(?:inches|inch|"")?", m =>   // 5 feet 10 -> inches
            (double.Parse(m.Groups[1].Value, Inv) * 12 + double.Parse(m.Groups[2].Value, Inv)).ToString(Inv) + " inches ");
        s = Regex.Replace(s, @"\bhow many (\w+) (?:are )?in (?:a|an) (\w+)$", "how many $1 in 1 $2");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        foreach (var rx in ConvertForms)
        {
            var m = rx.Match(s);
            if (!m.Success) continue;
            string fromName = m.Groups["from"].Value.ToLowerInvariant().Trim(), toName = m.Groups["to"].Value.ToLowerInvariant().Trim();
            double v = m.Groups["v"].Success && m.Groups["v"].Value.Length > 0 ? double.Parse(m.Groups["v"].Value, Inv) : 1;

            if (Currency.IsMatch(fromName) || Currency.IsMatch(toName))
                return new QuickAnswer("Roman can't convert money", "Exchange rates change every day and need the internet. Roman works offline.", false);
            if (!UnitTable.TryGetValue(fromName, out var from) || !UnitTable.TryGetValue(toName, out var to)) continue;
            if (from.Cat != to.Cat) return new QuickAnswer("Those don't match", $"{fromName} measures {Describe(from.Cat)}, and {toName} measures {Describe(to.Cat)}.", false);

            double result;
            if (from.Cat == "temp")
            {
                double c = from.Factor switch { 0 => v, 1 => (v - 32) * 5 / 9, _ => v - 273.15 };
                result = to.Factor switch { 0 => c, 1 => c * 9 / 5 + 32, _ => c + 273.15 };
            }
            else result = v * from.Factor / to.Factor;
            string note = from.Cat == "data" ? "  (1 KB = 1,024 bytes)" : "";
            return new QuickAnswer($"{Calc.Format(result)} {to.Label}", $"{Calc.Format(v)} {from.Label}{note}");
        }
        return null;
    }

    static string Describe(string cat) => cat switch
    {
        "length" => "distance", "mass" => "weight", "volume" => "volume", "area" => "area", "speed" => "speed", "data" => "data size", "time" => "time", _ => "temperature",
    };

    // ---------- arithmetic ----------

    static readonly Regex LeadIn = new(@"^(?:(?:what(?:'s| is| are)?|how much (?:is|are)|how much|how many|calculate|compute|work out|solve|figure out|find|evaluate|tell me|give me|can you (?:tell me|calculate|work out)|do|what is the (?:value of|result of))\s+)+(?:the\s+)?(?:value of\s+|result of\s+|answer to\s+)?", Ci);

    static QuickAnswer? Maths(string s)
    {
        bool lead = LeadIn.IsMatch(s);
        string t = LeadIn.Replace(s, "").Trim();
        t = Regex.Replace(t, @"\s*(?:equals?|is equal to|=)\s*\??$", "").Trim();
        t = t.Replace(",", "");   // "1,000"
        t = Regex.Replace(t, @"(?<=\d)\.(?=\s|$)", "");
        t = Calc.NumberWordsToDigits(t);
        t = Regex.Replace(t, @"\s+", " ");

        string P = @"(?<n>\d+(?:\.\d+)?)", Q = @"(?<m>\d+(?:\.\d+)?)";
        Match m;

        // percentages
        if ((m = Regex.Match(t, "^" + P + @"\s*(?:%|percent|per cent)\s+of\s+" + Q + "$", Ci)).Success)
        {
            double v = D(m, "n") * D(m, "m") / 100;
            return new QuickAnswer(Calc.Format(v), $"{m.Groups["n"].Value}% of {m.Groups["m"].Value}");
        }
        if ((m = Regex.Match(t, @"^(?:what\s+)?(?:percent|percentage|%)\s+(?:is|of)\s+" + P + @"\s+(?:of|out of|in)\s+" + Q + "$", Ci)).Success
            || (m = Regex.Match(t, "^" + P + @"\s+(?:is|as)\s+(?:what\s+|a\s+)?(?:percent|percentage|%)\s+of\s+" + Q + "$", Ci)).Success
            || (m = Regex.Match(t, @"^(?:what\s+)?(?:percent|percentage)\s+" + P + @"\s+(?:of|out of)\s+" + Q + "$", Ci)).Success)
        {
            if (D(m, "m") == 0) return new QuickAnswer("Can't divide by zero", "", false);
            return new QuickAnswer(Calc.Format(D(m, "n") / D(m, "m") * 100) + "%", $"{m.Groups["n"].Value} out of {m.Groups["m"].Value}");
        }
        if ((m = Regex.Match(t, "^" + P + @"\s*(?:%|percent)\s+(?:off|discount(?:\s+(?:on|off|from))?)\s+(?:of\s+|on\s+)?(?:a\s+)?" + Q + "$", Ci)).Success
            || (m = Regex.Match(t, @"^(?:a\s+)?" + Q + @"\s+(?:item\s+|thing\s+)?(?:with|at|after)\s+(?:a\s+)?" + P + @"\s*(?:%|percent)\s+(?:off|discount)$", Ci)).Success)
        {
            double price = D(m, "m"), save = price * D(m, "n") / 100;
            return new QuickAnswer(Calc.Format(price - save), $"{m.Groups["n"].Value}% off {m.Groups["m"].Value}  (saves {Calc.Format(save)})");
        }
        if ((m = Regex.Match(t, "^" + P + @"\s*(?:%|percent)\s+(?:tip|gratuity|service charge|tax|vat|gst)\s+(?:on|of|for)\s+" + Q + "$", Ci)).Success
            || (m = Regex.Match(t, @"^(?:a\s+)?(?:tip|gratuity|tax|vat|gst)\s+(?:of\s+)?" + P + @"\s*(?:%|percent)\s+(?:on|of|for)\s+" + Q + "$", Ci)).Success)
        {
            double bill = D(m, "m"), extra = bill * D(m, "n") / 100;
            return new QuickAnswer(Calc.Format(extra), $"{m.Groups["n"].Value}% of {m.Groups["m"].Value}  (total {Calc.Format(bill + extra)})");
        }
        if ((m = Regex.Match(t, @"^(?:increase|add|raise|up)\s+" + Q + @"\s+by\s+" + P + @"\s*(?:%|percent)$", Ci)).Success
            || (m = Regex.Match(t, @"^" + Q + @"\s+(?:plus|and|increased by)\s+" + P + @"\s*(?:%|percent)$", Ci)).Success
            || (m = Regex.Match(t, @"^(?:add)\s+" + P + @"\s*(?:%|percent)\s+to\s+" + Q + "$", Ci)).Success)
            return new QuickAnswer(Calc.Format(D(m, "m") * (1 + D(m, "n") / 100)), $"{m.Groups["m"].Value} plus {m.Groups["n"].Value}%");
        if ((m = Regex.Match(t, @"^(?:decrease|reduce|lower|cut|subtract)\s+" + Q + @"\s+by\s+" + P + @"\s*(?:%|percent)$", Ci)).Success
            || (m = Regex.Match(t, @"^" + Q + @"\s+(?:minus|less|decreased by|reduced by)\s+" + P + @"\s*(?:%|percent)$", Ci)).Success
            || (m = Regex.Match(t, @"^(?:subtract|take)\s+" + P + @"\s*(?:%|percent)\s+(?:from|off)\s+" + Q + "$", Ci)).Success)
            return new QuickAnswer(Calc.Format(D(m, "m") * (1 - D(m, "n") / 100)), $"{m.Groups["m"].Value} minus {m.Groups["n"].Value}%");
        if ((m = Regex.Match(t, @"^(?:the\s+)?(?:percent|percentage)\s+(?:change|increase|decrease|difference)\s+(?:from|between)\s+" + P + @"\s+(?:to|and)\s+" + Q + "$", Ci)).Success)
        {
            if (D(m, "n") == 0) return new QuickAnswer("Can't divide by zero", "", false);
            double ch = (D(m, "m") - D(m, "n")) / D(m, "n") * 100;
            return new QuickAnswer((ch >= 0 ? "+" : "") + Calc.Format(ch) + "%", $"from {m.Groups["n"].Value} to {m.Groups["m"].Value}");
        }
        if ((m = Regex.Match(t, @"^(?:half|a half|0\.5)\s+of\s+" + Q + "$", Ci)).Success) return new QuickAnswer(Calc.Format(D(m, "m") / 2), $"half of {m.Groups["m"].Value}");
        if ((m = Regex.Match(t, @"^(?:a\s+)?(?:quarter|fourth)\s+of\s+" + Q + "$", Ci)).Success) return new QuickAnswer(Calc.Format(D(m, "m") / 4), $"a quarter of {m.Groups["m"].Value}");
        if ((m = Regex.Match(t, @"^(?:a\s+)?third\s+of\s+" + Q + "$", Ci)).Success) return new QuickAnswer(Calc.Format(D(m, "m") / 3), $"a third of {m.Groups["m"].Value}");
        if ((m = Regex.Match(t, @"^(?:the\s+)?(?:average|mean)\s+of\s+(?<list>\d+(?:\.\d+)?(?:\s*(?:,|and)?\s*\d+(?:\.\d+)?)+)$", Ci)).Success)
        {
            var nums = Regex.Matches(m.Groups["list"].Value, @"\d+(?:\.\d+)?").Select(x => double.Parse(x.Value, Inv)).ToList();
            return new QuickAnswer(Calc.Format(nums.Average()), "average of " + string.Join(", ", nums.Select(Calc.Format)));
        }
        if ((m = Regex.Match(t, @"^(?:the\s+)?(?:sum|total)\s+of\s+(?<list>\d+(?:\.\d+)?(?:\s*(?:,|and)?\s*\d+(?:\.\d+)?)+)$", Ci)).Success)
        {
            var nums = Regex.Matches(m.Groups["list"].Value, @"\d+(?:\.\d+)?").Select(x => double.Parse(x.Value, Inv)).ToList();
            return new QuickAnswer(Calc.Format(nums.Sum()), string.Join(" + ", nums.Select(Calc.Format)));
        }

        // a plain expression: needs a question word ("what is 3 plus 4") or a word for the operation ("12 times 13") - bare "5-3" could be anything
        string sym = Calc.Symbols(t);
        bool wordOp = Regex.IsMatch(t, @"\b(?:plus|minus|times|multiplied|divided|over|power|squared|cubed|square root|modulo|mod|take away|subtract|into)\b") || Regex.IsMatch(t, @"(?<=\d)\s*x\s*(?=\d)");
        if (!(lead || wordOp) || !Regex.IsMatch(sym, @"^[\d\s.+\-*/^()%m]*(?:root\([^)]*\))?[\d\s.+\-*/^()%m]*$") || !Regex.IsMatch(sym, @"[+\-*/^%m]|root\(") || !Regex.IsMatch(sym, @"\d")) return null;
        if (Regex.Matches(sym, @"\d+(?:\.\d+)?").Count < 1) return null;
        try
        {
            double? v = Calc.Evaluate(sym);
            if (v == null) return null;
            return new QuickAnswer(Calc.Format(v.Value), Calc.Pretty(sym));
        }
        catch (DivideByZeroException) { return new QuickAnswer("Can't divide by zero", Calc.Pretty(sym), false); }
    }

    static double D(Match m, string g) => double.Parse(m.Groups[g].Value, Inv);
}
