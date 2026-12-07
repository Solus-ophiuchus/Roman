// What came out of working out a sentence: the action, where the answer came from, and (if the model was asked) what it said.
// A chain ("open Spotify, then set the volume to 30") has its pieces in Steps (each resolved on its own) and Pieces (what was said for each).
sealed record Resolved(Intent Intent, string Source, LlmAction? Act = null, string? Error = null, List<Resolved>? Steps = null, List<string>? Pieces = null);

// The one place that decides how a sentence is understood, cheapest way first:
//   1. something Roman learned earlier from this exact sentence      (instant)
//   2. built-in rules, your command table, your installed apps       (instant)
//   3. the local language model, only if all of the above found nothing (about a second)
// A sentence that asks for several things in a row is cut into its pieces first, and each piece goes through the same three steps.
// Used by the running app and by "Roman.exe --understand", so they cannot disagree.
static class Understanding
{
    public static async Task<Resolved> ResolveAsync(string said, Config cfg, bool llmReady, Action? beforeLlm = null)
    {
        var learned = Learned.Lookup(said, cfg.Commands);
        if (learned is Intent known) return new Resolved(known, "learned");

        // "open Spotify, then set the volume to 30, then connect the Onyx": every piece must be something Roman understands
        var pieces = Chain.Split(said);
        if (pieces != null && !IsOneRequest(said, cfg))
        {
            var steps = new List<Resolved>();
            foreach (var p in pieces) steps.Add(await ResolveOneAsync(p, cfg, llmReady, beforeLlm));
            if (steps.Count(s => s.Intent.Kind != IntentKind.None) >= 2)
            {
                Learned.ClearLast();
                return new Resolved(new Intent(IntentKind.Chain, said, $"{steps.Count} things in a row"), "rules", null, null, steps, pieces);
            }
        }
        return await ResolveOneAsync(said, cfg, llmReady, beforeLlm, skipLearned: true);
    }

    // The sentence as a single request (no chain, no learned lookup when it was done already)
    public static async Task<Resolved> ResolveOneAsync(string said, Config cfg, bool llmReady, Action? beforeLlm = null, bool skipLearned = false)
    {
        if (!skipLearned && Learned.Lookup(said, cfg.Commands) is Intent known) return new Resolved(known, "learned");

        var intent = IntentParser.Parse(said, cfg.Commands, cfg.EnableSearch, cfg.MinMatchScore, llmReady);
        // a question nothing else claimed: the built-in model answers it on screen (no web page, no router call)
        if (intent.Kind == IntentKind.None && llmReady && !cfg.QuestionsOpenBrowser && IntentParser.QuestionText(said) is string q)
            return new Resolved(new Intent(IntentKind.Ask, q, "a question for the built-in model"), "rules");
        if (intent.Kind != IntentKind.None || !llmReady)
        {
            if (intent.Kind != IntentKind.Forget) Learned.ClearLast();   // "forget that" must still know what the previous action was
            return new Resolved(intent, "rules");
        }

        Learned.ClearLast();
        beforeLlm?.Invoke();
        try
        {
            var act = await LlmRouter.RouteAsync(said, LlmRouter.SafePhrases(cfg.Commands), cfg.LlmModel);
            var routed = LlmRouter.ToIntent(act, cfg.Commands, cfg.EnableSearch, said);
            // the router sent a loosely worded question to a web search: unless you asked for the web, the built-in model answers it itself
            if (routed.Kind == IntentKind.Search && !cfg.QuestionsOpenBrowser && !System.Text.RegularExpressions.Regex.IsMatch(said, @"\b(?:search|google|look\s+up|web|online|internet|browse|bing)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                routed = new Intent(IntentKind.Ask, said.Trim(), "a question for the built-in model (the router suggested a web search)");
            return new Resolved(routed, "llm", act);
        }
        catch (Exception ex)
        {
            return new Resolved(intent, "rules", null, ex.Message);   // the model failed: behave as if it weren't there
        }
    }

    // Some sentences are one request although they contain "and" or "then": free text (a search, a note, a reminder), a question on the
    // screen, a routine to teach... Those are never cut up.
    static bool IsOneRequest(string said, Config cfg)
    {
        var whole = IntentParser.ParseRules(said, cfg.Commands, cfg.EnableSearch, cfg.MinMatchScore);
        return whole.Kind is IntentKind.Search or IntentKind.Clipboard or IntentKind.Screen or IntentKind.ScreenText or IntentKind.Quick or IntentKind.Memo
                          or IntentKind.Routine or IntentKind.Install or IntentKind.Ask or IntentKind.Dictate or IntentKind.Forget or IntentKind.Cancel or IntentKind.Selection;
    }

    // Kinds that are safe to remember after the model decided them (searches are different every time)
    public static bool Learnable(Intent i) => i.Kind is IntentKind.Table or IntentKind.App or IntentKind.System or IntentKind.Folder;
}
