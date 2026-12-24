using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Tsuzuki.Local;
using PageFrame = Tsuzuki.Local.LiveTranslationSession.TranslatedFrame;
using Stopwatch = System.Diagnostics.Stopwatch;

// What a pass hands on, sends and leaves on record, beside the order of its work.
internal static partial class Program
{
    private static readonly Box Sign = new("止まれ", new(1020, 100, 60, 150), Art: true);
    // Not a field: Page is one of the other file, and may be set later.
    private static Box[] Street => Page.Append(Sign).ToArray();

    private static async Task Results(string python, string log)
    {
        EventLog.Open(log);
        string session = EventLog.FilePath ?? throw new Exception("The event log did not open again.");
        using (var stage = new Stage(python))
        {
            // Every region has evidence of its own, so a mix-up shows.
            stage.Evidence = region => (Evidence(region) ?? new SourceStyleEvidence()) with { UnknownReasons = new[] { region.Text } };
            stage.Unused = new HashSet<int> { Array.IndexOf(Street, Sign) };
            await Again(stage, await First(stage));
            await Replaced(stage);
            await Lost(stage);
            await Failed(stage);
        }
        EventLog.Close();
        Reasons(session);
    }

    private static bool Cleaning(JsonElement request) => request.GetProperty("kind").GetString() == "clean";

    // One look at a page under a fixed bar, scrolled by some rows.
    private static Bitmap Scrolled(int rows)
    {
        var bitmap = new Bitmap(1200, 900);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.White);
        var random = new Random(7);
        for (int n = 0; n < 6000; n++) graphics.FillRectangle(Brushes.Black, random.Next(1200), random.Next(1000) - rows, 6, 6);
        graphics.FillRectangle(Brushes.Gray, 0, 0, 1200, 40);
        return bitmap;
    }

    /// <summary>Q7 and Q10, the pace of the captions, and everything on the finished page that others go by.</summary>
    private static async Task<PageFrame> First(Stage stage)
    {
        Script(stage, Reads(Street, LobeOne, Speech, TitleOne, Shout));
        foreach (string name in new[] { "reader", Shout.Text, ShoutReadAgain }) stage.Hold(name);
        using var bitmap = Scrolled(0);
        using var before = Scrolled(40);
        var bars = new ScrollAlignment.ChromeEvidence();
        byte[] hash = { 1, 2, 3 };
        var running = stage.Run(bitmap, change: page => page with { CaptureMs = 17, FrameHash = hash, ScanStarted = 4711, PriorScan = before, Chrome = bars });
        await stage.Until(() => stage.Frames("present").Any(), "the first caption on screen");
        stage.Release(Shout.Text);
        await stage.Until(() => stage.Frames("present").Any(frame => frame.TranslatedBlockCount == 2), "the second caption on screen");
        double[] taken = stage.Events.Where(item => item.What == "pipeline-passage-batch")
            .Select(item => JsonSerializer.SerializeToElement(item.Detail).GetProperty("elapsedMs").GetDouble()).ToArray();
        // A timer may be some milliseconds early.
        Require(taken.Length == 2 && taken[1] - taken[0] >= 80, $"The window should draw at most once in 100 ms until the last translation is there; the captions came at {string.Join(" and ", taken)} ms.");
        stage.Release("reader");
        await stage.Until(() => stage.Asked().Contains(ShoutReadAgain), "the passage that was read again");
        var watch = Stopwatch.StartNew();
        await stage.Until(() => watch.ElapsedMilliseconds >= 20, "a moment of translation");
        long translating = watch.ElapsedMilliseconds;
        stage.Release(ShoutReadAgain);
        var final = await running ?? throw new Exception("A readable page gave no result.");

        Require(stage.Requests("reader").Single(Cleaning).GetProperty("known").EnumerateArray().Select(text => text.GetString()).SequenceEqual(new[] { Speech.Text })
            && final.Regions[^1].Cover.Parts[0].Patch is PatchState.NotNeeded, "Q7: the cleaner was not asked for exactly the art that the window would use.");
        Require(final.Styles!.Zip(final.Regions).All(pair => pair.First!.UnknownReasons!.Single() == pair.Second.Text),
            "Q3: a region has the styles of another one, or those of its first reading.");
        Require(final.CaptureMs == 17 && final.FrameHash.SequenceEqual(hash) && final.ScanStarted == 4711, "The finished page does not name the capture it was made from.");
        Require(final.OcrMs >= (long)(taken[1] - taken[0]) && final.TranslationMs >= translating,
            $"The finished page says {final.OcrMs} ms of reading and {final.TranslationMs} ms of translation, which is too little.");
        Require(bars.Resolve(bitmap, null) == (40, 900), "The bar that stays while the page scrolls was not found: the scan before was not looked at.");
        Require(Disposed(before) && !Disposed(bitmap), "Q10: the pass must release the scan before, and only that.");
        Console.WriteLine("PASS results: only the art that is used is cleaned, captions keep their pace, and the finished page names its capture, times and styles.");
        return final;
    }

    private static bool Disposed(Bitmap bitmap)
    {
        try { return bitmap.Width == 0; }
        catch (ArgumentException) { return true; }
    }

    /// <summary>A second look: what was proved is offered to the window again, the page is read in one go, and the loop learns of captions that are not drawn.</summary>
    private static async Task Again(Stage stage, PageFrame first)
    {
        using var bitmap = Scrolled(0);
        using (var graphics = Graphics.FromImage(bitmap)) graphics.FillRectangle(Brushes.White, Sign.Bounds);
        var page = first.Regions.Select((region, index) => Street[index] with { Text = region.Text }).ToArray();
        page[^1] = Sign with { Text = "もう進め" };
        Script(stage, Whole(page));
        var second = await stage.Run(bitmap, first) ?? throw new Exception("The second look gave no result.");
        var (regions, styles) = ((IReadOnlyList<TextRegion>, PreparedCaptionStyles))stage.Events[stage.At("retained")].Detail!;
        Require(regions.SequenceEqual(first.Regions.SkipLast(1)) && styles.Evidence.SequenceEqual(first.CaptionStyles!.Evidence.SkipLast(1)),
            "The styles of what still stands were not offered to the window again.");
        Require(stage.Requests("reader").Where(request => request.GetProperty("kind").GetString() == "read").Select(request => request.GetProperty("steps").GetBoolean())
            .SequenceEqual(new[] { true, false }), "Only the first look at a page is read in steps.");
        Require(stage.Events.All(item => item.What != "present") && second.TranslatedBlockCount == Street.Length
            && stage.Frames("publish").Last().TranslatedBlockCount == Street.Length, "The capture loop was not told of captions that wait for the last draw.");

        // A style that leaves the source visible marks what is still to come.
        Script(stage, Whole(Street));
        Require(await stage.Run(bitmap, hide: false) is not null && stage.At("pending") < stage.At("present"), "No marks stood beside the source while it was translated.");
        Console.WriteLine("PASS results: a second look reuses proved styles, is read in one go, and hands over captions that are not drawn yet.");
    }

    /// <summary>Q8: a page that turns during its translation, its cleaning or a look at a snapshot ends the pass, and neither worker is asked for more.</summary>
    private static async Task Replaced(Stage stage)
    {
        using var bitmap = Picture();
        // New texts, or the translator's cache would answer.
        foreach (var (busy, text) in new[] { ("translator", "白い鳥と赤い花"), ("cleaner", "青い空と赤い花") })
        {
            var box = Speech with { Text = text };
            stage.Script(new { read = Whole(new[] { box }), thai = Thai,
                clean = new object[] { "cleaner", new { regions = new[] { new Dictionary<string, object>(Json(box, true)) { ["patchMissing"] = "not-produced" } } } } });
            stage.Hold(busy);
            int cleaned = stage.Requests("reader").Count(Cleaning);
            var replaced = stage.Run(bitmap);
            await stage.Until(() => busy == "cleaner" ? stage.Requests("reader").Count(Cleaning) > cleaned : stage.Asked().Contains(text), $"a request to the {busy}");
            var sent = (stage.Requests("reader").Length, stage.Requests("translator").Length);
            stage.OnScreen++;
            stage.Release(busy);
            Require(await replaced is null && sent == (stage.Requests("reader").Length, stage.Requests("translator").Length),
                $"Q8: a page that was replaced while the {busy} worked went on.");
        }

        // The page turns while the second reading of it is measured, after a first request has left.
        Box one = LobeOne with { Text = "明日は雪が降るから" }, two = LobeTwo with { Text = "手袋を持って行こう" }, alone = Shout with { Text = "おはよう" };
        var evidence = stage.Evidence;
        int turned = stage.OnScreen + 1;
        stage.Evidence = region => { if (region.Text == two.Text) stage.OnScreen = turned; return evidence(region); };
        Script(stage, Reads(new[] { one, two, alone }, one, alone));
        stage.Hold("reader");
        var running = stage.Run(bitmap);
        await stage.Until(() => stage.Asked().Contains(alone.Text), "the first request");
        stage.Release("reader");
        Require(await running is null && stage.OnScreen == turned && !stage.Asked().Any(text => text.Contains(two.Text)),
            "Q8: a passage of a page that is gone was sent.");
        stage.Evidence = evidence;
        Console.WriteLine("PASS results: a page that is replaced during its translation, its cleaning or a look at a snapshot costs the workers nothing more.");
    }

    /// <summary>A translator that is lost in the middle of a page is asked only for what it still owes: a second translation of a caption that is up
    /// could read otherwise. A reply that proves nothing costs its own passage, and no process.</summary>
    private static async Task Lost(Stage stage)
    {
        stage.Evidence = _ => null;
        stage.Llm.Channel.Pauses = Enumerable.Repeat(TimeSpan.FromMilliseconds(20), 9).ToArray();
        int lost = 0, asked = stage.Asked().Length;
        stage.Llm.Lost = _ => System.Threading.Interlocked.Increment(ref lost);
        var page = Page.Select(box => box with { Text = box.Text + "か", Art = false }).ToArray();   // new texts, or the cache would answer
        stage.Script(new { read = Reads(page, page[2], page[5]), thai = Thai, exit = page[3].Text, unproved = page[4].Text });
        stage.Hold("reader");
        using var bitmap = Picture();
        var running = stage.Run(bitmap);
        await stage.Until(() => stage.Frames("present").Any(frame => frame.TranslatedBlockCount == 2), "the first captions on screen");
        // The loss waits for the caption of the passage before it: an answer that is not on screen yet goes with the process.
        stage.Hold(page[3].Text);
        stage.Release("reader");
        await stage.Until(() => stage.Frames("present").Any(frame => frame.TranslatedBlockCount == 4), "the captions before the loss");
        stage.Release(page[3].Text);
        var final = await running ?? throw new Exception("A page whose translator was lost gave no result.");
        string[] sent = stage.Asked()[asked..];
        Require(sent.Distinct().Count() == page.Length - 1 && sent.GroupBy(text => text).All(group => group.Count() == (group.Key == page[3].Text ? 2 : 1)),
            "After the loss more was sent again than the passage it fell on: " + string.Join(" | ", sent));
        int[] up = stage.Frames("present").Select(frame => frame.TranslatedBlockCount).ToArray();
        Require(lost == 1 && final.TranslatedBlockCount == page.Length - 1 && string.IsNullOrEmpty(final.Translations[4]) && up.SequenceEqual(up.Order()),
            $"The page lost more than the passage without proof, or the translator went {lost} times; captions: {string.Join(", ", up)}, at last {final.TranslatedBlockCount}.");
        Console.WriteLine("PASS results: a lost translator is asked only for what it still owes, and a reply without proof costs one passage.");
    }

    /// <summary>A pass that fails says why, on record and to whoever waits for one of its steps.</summary>
    private static async Task Failed(Stage stage)
    {
        using var bitmap = Picture();
        stage.Script(new { read = new object[] { new { error = "simulated" } }, thai = Thai });
        _ = stage.Run(bitmap);
        try { await stage.Until(() => false, "nothing"); }
        catch (InvalidOperationException error) when (error.Message.Contains("simulated")) { }
    }

    /// <summary>What the log says of a pass beside its start and end: why it failed, how busy the window was, and what was offered before it was sent.</summary>
    private static void Reasons(string session)
    {
        var lines = File.ReadAllLines(session).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
        string? Event(JsonElement line) => line.GetProperty("ev").GetString();
        Require(lines.Count(line => Event(line) == "fault" && line.GetProperty("data").GetProperty("class").GetString() == "pass"
            && line.GetProperty("err").GetProperty("message").GetString()!.Contains("simulated")) == 1, "A failed pass left no reason on record.");
        int sent = 0;
        foreach (var pass in lines.Where(line => line.TryGetProperty("pass", out var id) && id.GetInt32() > 0).GroupBy(line => line.GetProperty("pass").GetInt32()))
        {
            Require(pass.Count(line => Event(line) == "ui.busy") == 1, "A pass did not leave on record how busy the window was.");
            var offered = new HashSet<string?>();
            foreach (var line in pass.Where(line => Event(line) is "passage.offered" or "llm.passages"))
                foreach (var passage in line.GetProperty("data").GetProperty("passages").EnumerateArray())
                    if (Event(line) == "passage.offered") offered.Add(passage.GetString());
                    else if (!passage.GetProperty("accent").GetBoolean())
                    {
                        sent++;
                        Require(offered.Contains(passage.GetProperty("revision").GetString()), "A passage was sent that is not on record as offered.");
                    }
        }
        Require(sent > 0, "No passage is on record, so nothing was checked.");
        Console.WriteLine("PASS results: a failed pass says why, and every pass leaves on record what it offered and how busy the window was.");
    }
}
