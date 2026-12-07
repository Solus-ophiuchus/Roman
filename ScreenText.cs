using System.Drawing;

// "Copy the text from my screen": Roman reads the window you are in (or the whole screen) with Windows' offline text recognition and puts
// the text on the clipboard, with its lines and paragraphs kept: a line that only wrapped is joined to the next one, real line breaks and blank
// lines between paragraphs stay, and a word cut by a hyphen at the end of a line is made whole again. Say "... with line breaks" to keep every
// line exactly as shown, or "... as one line" to get it on a single line. The picture is never saved and the text is never logged.
static class ScreenText
{
    public static async Task<(bool Ok, string Text, string Where, long Ms)> ReadAsync(Config cfg, string mode, bool wholeScreen)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string what = "test picture";
        string? test = TestHooks.Active ? Environment.GetEnvironmentVariable("ROMAN_TEST_SCREEN") : null;
        AnswerOverlay.Dismiss();   // Roman's own result window must not be read as part of the screen
        await Task.Delay(60);
        using var bmp = test != null ? new Bitmap(test) : ScreenReader.Capture(wholeScreen || cfg.McqWholeScreen, out what);
        var lines = await ScreenOcr.ReadLinesAsync(bmp);
        string text = ScreenOcr.Reflow(lines, mode).Trim();
        return (text.Length > 0, text, what, sw.ElapsedMilliseconds);
    }
}
