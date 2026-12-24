using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using Tsuzuki.Local;
using Color = System.Windows.Media.Color;
using PageFrame = Tsuzuki.Local.LiveTranslationSession.TranslatedFrame;

// One page pass from end to end without a model, a GPU or a window: PagePass and the app's own worker clients, against
// scripted workers and a scripted window. Q1 to Q12 are the invariants of docs/plans/pipeline/run-structure.md, section 3.
internal static partial class Program
{
    private sealed record Box(string Text, Rectangle Bounds, string? Passage = null, int Order = 0, int Count = 1, bool Art = false, double? Score = null, bool Failed = false);

    private static readonly Box LobeOne = new("今日は雨が降るから", new(100, 100, 60, 150), "balloon", 0, 2);
    private static readonly Box LobeTwo = new("傘を持って行こう", new(180, 100, 60, 150), "balloon", 1, 2);
    private static readonly Box Speech = new("あの赤い花がきれいだ", new(400, 100, 60, 150), Art: true);
    // Two columns of one title, right to left.
    private static readonly Box TitleOne = new("続きの", new(700, 100, 60, 200)), TitleTwo = new("物語", new(630, 100, 60, 200));
    private static readonly Box Shout = new("まてえ", new(900, 100, 60, 150));
    private static readonly Box[] Page = { LobeOne, LobeTwo, Speech, TitleOne, TitleTwo, Shout };
    private const string ShoutReadAgain = "まてよ";

    private static readonly Dictionary<string, string> Thai = new() {
        [""] = "คำแปลอื่น", [LobeOne.Text + "\n" + LobeTwo.Text] = "วันนี้ฝนจะตก เอาร่มไปด้วยกันเถอะ", [Speech.Text] = "ดอกไม้สีแดงนั้นสวยจัง",
        [TitleOne.Text + "\n" + TitleTwo.Text] = "เรื่องราว ที่ดำเนินต่อ", [Shout.Text] = "คอยก่อน", [ShoutReadAgain] = "เดี๋ยวก่อน" };

    private static async Task<int> Main(string[] args)
    {
        if (args.Length != 1) throw new ArgumentException("Pass the local Python executable path.");
        string log = Path.Combine(Path.GetTempPath(), "tsuzuki-pipeline-log-" + Guid.NewGuid().ToString("N"));
        EventLog.Open(log);
        string session = EventLog.FilePath ?? throw new Exception("The event log did not open.");
        try
        {
            Deliveries();
            await ChannelChecks.Run(args[0]);
            using (var stage = new Stage(args[0]))
            {
                await Order(stage);
                await Ahead(stage);
                await Titled(stage);
                await Rescan(stage);
                await Merged(stage);
                await Stale(stage);
                await Again(stage);
                await Faults(stage);
                await Unsure(stage);
            }
            await Alone(args[0]);
            EventLog.Close();
            Record(session);
            await Results(args[0], log);
            await Lists(args[0]);
        }
        finally { EventLog.Close(); if (Directory.Exists(log)) Directory.Delete(log, true); }
        return 0;
    }

    private static Bitmap Picture()
    {
        var bitmap = new Bitmap(1200, 900);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(System.Drawing.Color.White);
        for (int n = 0; n < Page.Length; n++)
            graphics.FillRectangle(System.Drawing.Brushes.Black, Page[n].Bounds.X + 10, Page[n].Bounds.Y + 10 + n * 7, 20, 30);
        return bitmap;
    }

    private static Dictionary<string, object> Json(Box box, bool read, bool final = false)
    {
        var region = new Dictionary<string, object> { ["x"] = box.Bounds.X, ["y"] = box.Bounds.Y, ["width"] = box.Bounds.Width, ["height"] = box.Bounds.Height,
            ["vertical"] = true, ["textCompleteness"] = "Complete", ["containerCompleteness"] = "Complete", ["membershipConfidence"] = "Confirmed",
            ["membershipEvidence"] = box.Passage is null ? "IndependentDetection" : "ObservedContainerConnection" };
        if (read) Reading(box, region);
        if (box.Passage is { } passage) { region["passageId"] = passage; region["passageOrder"] = box.Order; region["passageCount"] = box.Count; }
        if (box.Art)
        {
            region["needsPatch"] = true;
            region["letteringBounds"] = new[] { box.Bounds.X - 4, box.Bounds.Y - 4, box.Bounds.Width + 8, box.Bounds.Height + 8 };
            if (final) region["patchMissing"] = "disabled";
        }
        return region;
    }

    private static Dictionary<string, object> Reading(Box box, Dictionary<string, object> item)
    {
        item["text"] = box.Text;
        if (box.Score is { } score) { item["recognitionScore"] = score; item["titleUnreadable"] = score <= TitleLettering.UnsureReading; }
        return item;
    }

    // A reader that finds every box, reads them in two batches with a pause between, and repeats them all at the end.
    private static object[] Reads(Box[] page, params Box[] first) => new object?[] {
        new { detected = page.Select(box => Json(box, false)) }, Batch(page, first), "reader",
        first.Length < page.Length ? Batch(page, page.Except(first).ToArray()) : null, Whole(page)[0] }.OfType<object>().ToArray();
    // A second look asks for no progress.
    private static object[] Whole(Box[] page) => new object[] { new { regions = page.Select(box => Json(box, true, true)), reused = 0 } };
    private static object Batch(Box[] page, Box[] read) => new { recognized = read.Select(box => Reading(box, new() { ["index"] = Array.IndexOf(page, box) })) };

    // The second look flags only what it could not read. It tells how sure it was of the rest, and the app compares.
    private static void Script(Stage stage, object[] read, Dictionary<string, string>? thai = null, object? cleaner = null, Box? art = null, bool broken = false, params Box[] again) => stage.Script(new { read, thai = thai ?? Thai,
        recover = broken ? new object[] { new { error = "simulated" } } : new object[] { "recover", new { regions = again.DefaultIfEmpty(Shout with { Text = ShoutReadAgain }).Select(box => new Dictionary<string, object>(Json(box, true)) { ["titleUnreadable"] = box.Failed }) } },
        clean = new object[] { cleaner ?? "cleaner", new { regions = new[] { new Dictionary<string, object>(Json(art ?? Speech, true)) { ["patchMissing"] = "not-produced" } } } } });

    private static SourceStyleEvidence? Evidence(TextRegion region)
    {
        SourceStyleEvidence Lettering(LetteringRole role) => new(Foreground: Colors.Red, Outline: Colors.White, LetterHeight: 50, Role: role,
            Footprint: new System.Windows.Rect(region.Bounds.X + 3, region.Bounds.Y + 5, region.Bounds.Width - 6, region.Bounds.Height - 10));
        if (region.Bounds == TitleOne.Bounds || region.Bounds == TitleTwo.Bounds)
            return Lettering(LetteringRole.Title) with { Foreground = null, GroupingColor = Colors.Red, GroupingStrokeMin = .06, GroupingStrokeMax = .09 };
        if (region.Text == Shout.Text) return Lettering(LetteringRole.Display);
        return region.Bounds == Speech.Bounds ? new(Role: LetteringRole.Body, Accents: new[] { new SourceAccent("赤い", Colors.Red) }) : null;
    }

    /// <summary>With no translation beside the reader the first request leaves after the last reading, so nothing is sent twice.</summary>
    private static async Task Alone(string python)
    {
        using var stage = new Stage(python, llmJobsWhileOcrActive: 0) { Evidence = Evidence };
        Script(stage, Reads(Page, LobeOne, Speech, TitleOne, Shout));
        stage.Hold("reader");
        using var bitmap = Picture();
        var running = stage.Run(bitmap);
        await stage.Until(() => stage.Events.Any(item => item.What == "prepare" && ((IReadOnlyList<TextRegion>)item.Detail!).Any(region => region.Text == Speech.Text)),
            "a look at the first batch");
        stage.Release("reader");
        var final = await running;
        Require(stage.At("pipeline-lettering-recovery-end") < stage.At("pipeline-translation-request-dispatched") && final?.TranslatedBlockCount == Page.Length
            && !stage.Asked().Contains(Shout.Text), "A passage was sent while the page was being read: " + string.Join(" | ", stage.Asked()));
        Console.WriteLine("PASS alone: with no translation beside the reader every passage waits for the last reading.");
    }

    /// <summary>Q1 to Q5, Q9 and Q12 on one dense page, and the page state the pass hands out.</summary>
    private static async Task Order(Stage stage)
    {
        stage.Evidence = Evidence;
        Script(stage, Reads(Page, LobeOne, Speech, TitleOne, Shout));
        foreach (string name in new[] { "reader", "recover", "cleaner" }) stage.Hold(name);
        stage.Unproved = 2;
        // The rebuilt art shows that another word is the one in colour.
        stage.OnArt = evidence => evidence?.Accents is null ? evidence : evidence with { Accents = new[] { new SourceAccent("花", Colors.Red) } };
        using var bitmap = Picture();
        var running = stage.Run(bitmap);
        await stage.Until(() => stage.Frames("present").Any(frame => frame.TranslatedBlockCount == 2), "the first batch on screen");
        // Half a balloon and half a title have text by now, and neither has been sent.
        Require(stage.Asked().SequenceEqual(new[] { Speech.Text, Shout.Text }), "Q1/Q2: an incomplete passage or title was sent: " + string.Join(" | ", stage.Asked()));
        Require(stage.At("evidence") < stage.At("prepare") && stage.At("prepare") < stage.At("pipeline-translation-request-dispatched"),
            "Q2: a request left before the styles of the whole page were known.");
        stage.Release("reader");
        string[] texts = { Speech.Text, Shout.Text, LobeOne.Text + "\n" + LobeTwo.Text, TitleOne.Text + "\n" + TitleTwo.Text, ShoutReadAgain };
        await stage.Until(() => stage.Asked().Length == 4 && stage.Requests("reader").Any(request => request.GetProperty("kind").GetString() == "recover"),
            "everything that is read, beside the second look at the lettering");
        await Task.Delay(50);
        Require(stage.Asked().SequenceEqual(texts[..4]), "Q3: lettering was sent again before it was read again: " + string.Join(" | ", stage.Asked()));
        stage.Release("recover");
        await stage.Until(() => stage.Asked().Length == texts.Length + 1 && stage.Requests("reader").Any(request => request.GetProperty("kind").GetString() == "clean"),
            "the word in colour beside the cleaning request");
        Require(stage.Asked()[..^1].SequenceEqual(texts), "Q9: each passage is sent once, whole and in page order; sent: " + string.Join(" | ", stage.Asked()));
        Require(stage.Requests("translator")[..^1].Select(request => request.GetProperty("scope").GetString())
            .SequenceEqual(new[] { "independent", "independent", "joined:2", "joined:2", "independent" }), "A connected balloon or title was not sent as one passage.");
        int recovered = stage.At("pipeline-lettering-recovery-end");
        Require(recovered < stage.At("evidence-recovered") && recovered < stage.At("pipeline-translation-request-dispatched", last: true),
            "Q3: lettering was translated before it was read again.");
        var complete = stage.Frames("present").Last();
        Require(complete.TranslatedBlockCount == Page.Length, "The complete page was not on screen while the art was rebuilt.");
        stage.Release("cleaner");
        var final = await running ?? throw new Exception("A readable page gave no result.");

        Require(stage.At("pipeline-inpainting-end") < stage.At("prepare", last: true)
            && stage.At("prepare", last: true) < stage.At("pipeline-translation-request-dispatched", last: true)
            && stage.Asked().Length == texts.Length + 2 && stage.Asked()[^2].Contains("<em>赤い</em>花が") && stage.Asked()[^1].Contains("<em>花</em>")
            && stage.Requests("translator")[^2..].All(request => request.GetProperty("plain").GetBoolean()) && final.CaptionStyles!.AccentMappings![2].Single().SourceText == "花",
            "Q12: the words in colour are not those of the last preparation: " + string.Join(" | ", stage.Asked()[texts.Length..]));
        stage.OnArt = evidence => evidence;
        Require(stage.Events[stage.At("pipeline-inpainting-end")..].Count(item => item.What == "prepare") == 3 && !final.CaptionStyles!.PendingInpaint,
            "The pass ended while some rebuilt art was still unproved.");
        foreach (var frame in stage.Frames("publish").Concat(stage.Frames("present")).Append(final))
        {
            var targets = SubtitleOverlay.CaptionTargets(frame.Regions, frame.Translations, frame.CanonicalPassages);
            foreach (var group in frame.Regions.Select((region, index) => (region, index)).Where(item => item.region.PassageId is not null).GroupBy(item => item.region.PassageId))
                Require(group.Select(item => string.IsNullOrEmpty(targets[item.index])).Distinct().Count() == 1, "Q5: a page state held half a passage.");
        }
        Require(final.Regions.Select(region => region.Text).SequenceEqual(new[] { LobeOne.Text, LobeTwo.Text, Speech.Text, TitleOne.Text, TitleTwo.Text, ShoutReadAgain })
            && final.TranslatedBlockCount == Page.Length && final.Translations[2] == Thai[Speech.Text] && final.Translations[5] == Thai[ShoutReadAgain]
            && final.CaptionStyles!.Targets.All(target => target.Length > 0) && final.CaptionStyles.AccentMappings is not null, "The final page state is not the page that was read.");
        Require(final.Regions[2].Cover.Parts[0].Patch is PatchState.Missing { Reason: PatchFailure.NotProduced }, "The cleaning result did not reach the final page state.");
        Require(stage.At("publish") < stage.At("present") && stage.Frames("publish").First().CanonicalPassages!.Count == 0, "The capture loop was not told of the page before its captions.");
        Require(stage.Events.Where(item => item.What is "publish" or "present").Select(item => ((PageFrame)item.Detail!).Regions).All(regions => regions is not TextRegion[] array
            || !ReferenceEquals(array, final.Regions)), "A page state handed out earlier is the final one.");
        // The capture loop compares these with hashes it makes from later captures.
        var fingerprints = (LiveTranslationSession.RegionFingerprint[])typeof(LiveTranslationSession).GetMethod("FingerprintRegions", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { bitmap, final.Regions })!;
        var proofs = ScrollAlignment.FingerprintOcrInputs(bitmap, final.Regions);
        Require(final.RegionFingerprints.Zip(fingerprints).All(pair => pair.First.Bounds == pair.Second.Bounds && pair.First.Hash.SequenceEqual(pair.Second.Hash))
            && final.OcrProofs.Zip(proofs).All(pair => pair.First.CropBounds == pair.Second.CropBounds && pair.First.Hash.SequenceEqual(pair.Second.Hash)),
            "The pass and the capture loop hash the same pixels differently.");
        shown = final;
        Console.WriteLine("PASS: a page is read, joined, read again, translated, cleaned and given its accents in the order of Q1 to Q5, Q9 and Q12.");
    }

    private static int Sent(Stage stage) => stage.Events.Count(item => item.What == "pipeline-translation-request-dispatched");
    // Whether the pass has the reader's final list. Without lettering to be read again it then waits for the translator only.
    private static bool IsRead(Stage stage) => stage.Events.Any(item => item.Detail is string status && status.StartsWith("Translating complete"));

    /// <summary>S1: what can be sent does not wait for an answer or a draw. A passage that two lists name is one request, and a title on
    /// its way is not called back for a second look at other lettering.</summary>
    private static async Task Ahead(Stage stage)
    {
        // New texts, or the cache would answer. It does for the lettering that is read again.
        var page = Page.Select(box => box == Shout ? box : box with { Text = box.Text + "な" }).ToArray();
        Script(stage, Reads(page, page[2], page[5]));
        stage.Hold("reader"); stage.Hold("translator");
        int asked = stage.Asked().Length;
        using var bitmap = Picture();
        var running = stage.Run(bitmap);
        await stage.Until(() => Sent(stage) == 1, "the passage of the first reading");
        stage.Release("reader");
        await stage.Until(() => Sent(stage) == 3, "the balloon and the title, while the translator is still at the first passage");
        await stage.Until(() => stage.Events.Any(item => item.What == "evidence-recovered"), "the second look at the lettering");
        await Task.Delay(200);
        stage.Release("translator");
        var final = await running ?? throw new Exception("A readable page gave no result.");
        string[] sent = stage.Asked()[asked..].Where(text => !text.Contains("<em>")).ToArray();
        Require(final.TranslatedBlockCount == page.Length && sent.Length == 3 && sent.Distinct().Count() == 3,
            "Q9: a passage that the next list names too was not taken from its first request: " + string.Join(" | ", sent));
        Console.WriteLine("PASS: passages are sent as soon as they are read, whatever the translator is still busy with, and only once.");
    }

    /// <summary>A title that was joined and translated during the reading. The final list, which adds nothing, does not know that it is one. No
    /// translation brings that list to the screen, so the pass draws it at the end.</summary>
    private static async Task Titled(Stage stage)
    {
        Box[] page = { TitleOne with { Text = "終わりの" }, TitleTwo with { Text = "始まり" }, Speech with { Text = "また来年の春に会おう" } };
        Script(stage, Reads(page, page));
        stage.Hold("reader");
        using var bitmap = Picture();
        var running = stage.Run(bitmap);
        await stage.Until(() => stage.Frames("present").Any(frame => frame.TranslatedBlockCount == 3), "the whole page on screen");
        stage.Release("reader");
        var final = await running ?? throw new Exception("A readable page gave no result.");
        foreach (var frame in stage.Frames("present").Append(final))
            Require(frame.CaptionStyles!.Targets.SequenceEqual(SubtitleOverlay.CaptionTargets(frame.Regions, frame.Translations, frame.CanonicalPassages)),
                "The captions of a joined title were prepared part by part.");
        bool cleaner = stage.Ocr.Reading.Inpainting;
        Require(ReferenceEquals(stage.Frames("present").Last().Regions, (cleaner ? stage.Frames("unused").Last() : final).Regions),
            "The final list was not on screen when every translation was there.");
        Console.WriteLine($"PASS: a title that is translated already keeps its captions when the final list adds nothing, and that list is drawn {(cleaner ? "before the cleaner begins" : "also without a cleaner")}.");
    }

    private static PageFrame? shown;

    /// <summary>A second look at a page whose captions are up: what still stands is neither read, sent nor drawn again.</summary>
    private static async Task Rescan(Stage stage)
    {
        Script(stage, Whole(shown!.Regions.Select((region, index) => Page[index] with { Text = region.Text }).ToArray()));
        int asked = stage.Asked().Length;
        using (var same = Picture())
        {
            var result = await stage.Run(same, shown) ?? throw new Exception("The rescan gave no result.");
            Require(stage.Requests("reader").Last(request => request.GetProperty("kind").GetString() == "read").GetProperty("known").GetArrayLength() == Page.Length,
                "An unchanged page was read again.");
            Require(!stage.Events.Any(item => item.What == "present"), "A rescan that adds nothing was drawn before its final result.");
            Require(stage.At("keep-calibration") > 0 && result.TranslatedBlockCount == Page.Length, "The rescan lost captions or the measured sizes.");
        }
        Require(stage.Asked().Length <= asked + 1, "A rescan translated a held passage again."); // Accents are asked for once more: the cache answers.
        // A balloon, half of the title and the lettering that needs a second look have changed.
        using var changed = Picture();
        using (var graphics = Graphics.FromImage(changed))
            foreach (var box in new[] { Speech, TitleOne, Shout }) graphics.FillRectangle(System.Drawing.Brushes.Black, box.Bounds.X + 5, box.Bounds.Y + 100, 40, 40);
        Box other = Speech with { Text = "もう帰る時間だ" }, title = TitleOne with { Text = "最後の" };
        Script(stage, Whole(new[] { LobeOne, LobeTwo, other, title, TitleTwo, Shout }));
        stage.Hold("recover");
        var running = stage.Run(changed, shown);
        await stage.Until(() => stage.Asked()[^1] == other.Text && stage.Requests("reader")[^1].GetProperty("kind").GetString() == "recover",
            "the changed balloon beside the second look at the lettering");
        await Task.Delay(50);
        Require(stage.Asked()[^1] == other.Text, "Q3: a title was sent while a part of the lettering was read again: " + stage.Asked()[^1]);
        stage.Release("recover");
        var second = await running ?? throw new Exception("The changed page gave no result.");
        Require(stage.Requests("reader").Last(request => request.GetProperty("kind").GetString() == "read").GetProperty("known").GetArrayLength() == Page.Length - 3
            && stage.Asked().Count(text => text == other.Text) == 1 && stage.Asked().Count(text => text == title.Text + "\n" + TitleTwo.Text) == 1
            && stage.Asked().Count(text => text == LobeOne.Text + "\n" + LobeTwo.Text) == 1
            && second.TranslatedBlockCount == Page.Length && second.Translations[2] == Thai[""], "Only the changed text should have been read and sent.");
        Console.WriteLine("PASS: a rescan reuses what still stands and sends only what changed, a title after the second look at the lettering.");
    }

    /// <summary>Q4: a final list that is shorter than the progressive one drops every earlier delivery.</summary>
    private static async Task Merged(Stage stage)
    {
        stage.Evidence = _ => null;
        // The reader's client drops a box that repeats part of the box around it, once the whole page is read.
        Box around = new("静かな夜に星が見える", new(300, 400, 120, 140)), inside = new("星が見える", new(310, 410, 50, 100)), after = new("また明日", new(600, 400, 60, 140));
        var page = new[] { around, inside, after };
        Script(stage, Reads(page, around, inside), new() { [""] = "คำแปลอื่น", [after.Text] = "เจอกันพรุ่งนี้" });
        int asked = stage.Asked().Length;
        using var bitmap = Picture();
        var final = await stage.Run(bitmap) ?? throw new Exception("The merged page gave no result.");
        Require(stage.Frames("publish").Concat(stage.Frames("present")).Any(frame => frame.Regions.Count == 3) && final.Regions.Count == 2,
            "The progressive list was not longer than the final one, so nothing was checked.");
        Require(final.CanonicalPassages!.Select(passage => (passage.RegionIndices[0], passage.Translation.Source.SourceText)).Order()
            .SequenceEqual(new[] { (0, around.Text), (1, after.Text) }) && final.Translations.SequenceEqual(new[] { "คำแปลอื่น", "เจอกันพรุ่งนี้" }),
            "Q4: a delivery for the longer list was kept at its old index.");
        Require(stage.Asked()[asked..].Distinct().Count() == stage.Asked().Length - asked, "Q9: a passage was sent twice after the lists were joined.");
        Console.WriteLine("PASS: a shorter final list is translated under its own numbers, and nothing is sent twice.");
    }

    /// <summary>Q8: a page that is gone stops the pass, and nothing of it reaches the window.</summary>
    private static async Task Stale(Stage stage)
    {
        string[] visible = { "publish", "present", "pending", "clear", "keep-calibration" };
        stage.Evidence = Evidence;
        using var bitmap = Picture();
        int before, asked;
        // A rescan replaces the generation without cancelling, while a worker is still busy with the page. New texts, or the cache would answer.
        foreach (string busy in new[] { "reader", "translator" })
        {
            var old = Page.Select(box => box with { Text = box.Text + busy }).ToArray();
            Script(stage, Reads(old, old[2]));
            stage.Hold(busy);
            asked = stage.Asked().Length;
            var replaced = stage.Run(bitmap);
            if (busy == "reader") await stage.Until(() => stage.Events.Any(item => item.What == "present"), "the first caption");
            else await stage.Until(() => stage.Asked().Length > asked && IsRead(stage), "a request to the translator, and the final list");
            stage.OnScreen++;
            before = stage.Events.Length;
            stage.Release(busy);
            Require(await replaced is null, "A pass of an old generation returned a page.");
            Require(!stage.Events[before..].Any(item => visible.Contains(item.What)), "Q8: an old generation reached the window.");
            Require(!stage.Events[before..].Any(item => item.What is "prepare" or "evidence"), $"A pass of an old generation went on working after the {busy} answered.");
        }

        // A page turn cancels; the translator does not answer for a while.
        var page = Page.Select(box => box with { Text = box.Text + "ね" }).ToArray();
        Script(stage, Reads(page, page[2]));
        stage.Hold("translator");
        asked = stage.Asked().Length;
        using (var turn = new CancellationTokenSource())
        {
            var canceled = stage.Run(bitmap, token: turn.Token);
            await stage.Until(() => stage.Asked().Length > asked && IsRead(stage), "a request to the translator, and the final list");
            before = stage.Events.Length;
            stage.OnScreen++; turn.Cancel();
            try { await canceled.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("A cancelled pass returned a page."); }
            catch (OperationCanceledException) { }
            Require(!stage.Events[before..].Any(item => visible.Contains(item.What)), "Q8: a cancelled pass reached the window.");
        }
        stage.Release("translator");
        Script(stage, Reads(Page, Speech));
        var next = await stage.Run(bitmap) ?? throw new Exception("The page after a turn gave no result.");
        Require(next.Version == stage.OnScreen && next.Translations[2] == Thai[Speech.Text], "The page after a turn holds a reply meant for the page before it.");
        Console.WriteLine("PASS: a replaced or cancelled page stops, reaches nothing, and leaves the workers ready for the next one.");
    }

    /// <summary>A reader that fails or is lost in the middle of a page begins it anew. The captions stay, and nothing is sent twice.</summary>
    private static async Task Again(Stage stage)
    {
        stage.Evidence = _ => null;
        stage.Ocr.Channel.Pauses = Enumerable.Repeat(TimeSpan.FromMilliseconds(20), 9).ToArray();
        var lost = new List<bool>();
        stage.Ocr.Lost = lost.Add;
        using var bitmap = Picture();
        foreach (string end in new[] { "failed", "exit" })
        {
            var page = Page.Select(box => box with { Text = box.Text + end }).ToArray();   // new texts, or the cache would answer
            var read = Reads(page, page[2], page[5]);
            Script(stage, read[..3].Append(new { once = end }).Concat(read[3..]).ToArray(), cleaner: end == "exit" ? new { once = "exit while cleaning" } : null, art: page[2]);
            stage.Hold("reader");
            int asked = stage.Asked().Length, reads = stage.Requests("reader").Length;
            var running = stage.Run(bitmap);
            await stage.Until(() => stage.Frames("present").Any(frame => frame.TranslatedBlockCount == 2), "the first batch on screen");
            stage.Release("reader");
            var final = await running ?? throw new Exception("A page that was read again gave no result.");
            int[] shown = stage.Frames("present").Select(frame => frame.TranslatedBlockCount).ToArray();
            Require(final.TranslatedBlockCount == page.Length && shown.SequenceEqual(shown.Order()), $"Captions went away while the page was read again ({end}): " + string.Join(", ", shown));
            Require(stage.Requests("reader")[reads..].Count(request => request.GetProperty("kind").GetString() == "read") == 2
                && stage.Asked()[asked..].Distinct().Count() == stage.Asked().Length - asked, $"The page was not read twice, or a passage was sent twice ({end}).");
            Require(stage.Requests("reader")[reads..].Count(request => request.GetProperty("kind").GetString() == "clean") == (end == "exit" ? 2 : 1)
                && final.Regions[2].Cover.Parts[0].Patch is PatchState.Missing { Reason: PatchFailure.NotProduced }, $"The cleaning did not say what became of it ({end}).");
        }
        Require(lost.SequenceEqual(new[] { true, true }), "The two losses of the reader were not told: " + string.Join(", ", lost));
        stage.Ocr.Lost = null;
        Console.WriteLine("PASS: a reader that fails or is lost begins the page anew; the captions stay, and nothing is sent twice.");
    }

    private static async Task Faults(Stage stage)
    {
        using var bitmap = Picture();
        var unread = new { regions = new[] { Json(Speech with { Art = false }, false) }, reused = 0 };
        stage.Script(new { read = new object[] { new { detected = new[] { Json(Speech with { Art = false }, false) } }, unread }, thai = Thai });
        Require(await stage.Run(bitmap) is null && Equals(stage.Events[stage.At("clear")].Detail, "clear-ocr-no-readable-text"), "A page with nothing to read must clear the captions.");
        // A style that leaves the source visible asks for no progress and keeps watching.
        stage.Script(new { read = new object[] { new { regions = Array.Empty<object>(), reused = 0 } }, thai = Thai });
        Require(await stage.Run(bitmap, hide: false) is { Frame: null, Regions.Count: 0 }, "A page without text must still be compared with the next capture.");
        stage.Script(new { read = new object[] { new { error = "simulated" } }, thai = Thai });
        try { await stage.Run(bitmap); throw new Exception("A failed reader returned a page."); }
        catch (InvalidOperationException error) when (error.Message.Contains("simulated")) { }
        Require(!stage.Events.Any(item => item.What is "publish" or "present" or "clear"), "A failed read changed the window.");
        Console.WriteLine("PASS: an unreadable page clears the captions, and a failed read leaves the window alone.");
    }

    /// <summary>A reading that is held back is done with: the art stays, nothing waits for it, and it is not read again while it stands.</summary>
    private static async Task Unsure(Stage stage)
    {
        stage.Evidence = Evidence;
        Box one = LobeOne with { Text = "なぞのもじ", Score = -.7, Art = true }, two = LobeTwo with { Text = "よめないもじ", Score = -.7, Art = true }, shout = Shout with { Score = -.9 };
        var page = new[] { one, two, Speech, shout };
        using var bitmap = Picture();
        JsonElement[] Reader(string kind) => stage.Requests("reader").Where(request => request.GetProperty("kind").GetString() == kind).ToArray();
        string[] Known(string kind) => Reader(kind)[^1].GetProperty("known").EnumerateArray().Select(text => text.GetString()!).ToArray();
        // The second look at the shout finds nothing, then something even less sure, then something surer.
        foreach (var again in new[] { shout with { Failed = true }, shout with { Text = ShoutReadAgain, Score = -.95 }, shout with { Text = ShoutReadAgain, Score = -.2 } })
        {
            bool better = again.Score == -.2;
            Script(stage, Reads(page, one, two, Speech), again: again);
            stage.Hold("reader");
            int asked = stage.Asked().Length;
            var running = stage.Run(bitmap);
            // By now everything the first batch has for the translator is on its way.
            await stage.Until(() => stage.Frames("present").Any(), "the first batch on screen");
            stage.Release("reader");
            var final = await running ?? throw new Exception("A page with unsure lettering gave no result.");
            Require(final.Regions.Select(region => (region.Text, region.RecognitionScore, region.KeepOriginal)).SequenceEqual(new[] { (one.Text, one.Score, true), (two.Text, two.Score, true),
                (Speech.Text, null, false), better ? (again.Text, again.Score, false) : (shout.Text, shout.Score, true) }), "Held back or not: " + string.Join(" | ", final.Regions));
            Require(!stage.Asked()[asked..].Any(text => text.Contains(one.Text) || text.Contains(two.Text) || text == shout.Text),
                "Unsure lettering was sent to the translator: " + string.Join(" | ", stage.Asked()[asked..]));
            Require(Known("clean").SequenceEqual(new[] { Speech.Text }), "Art that stays was cleaned.");
            Require(final.TranslatedBlockCount == (better ? 2 : 1) && final.UnreadableCount == 0 && !final.CaptionStyles!.PendingInpaint, "The page waits for lettering that is held back.");
            if (better) continue;

            int looks = Reader("recover").Length;
            Script(stage, Whole(page), again: again);
            var second = await stage.Run(bitmap, final) ?? throw new Exception("The rescan gave no result.");
            Require(Known("read").Length == page.Length && Reader("recover").Length == looks && second.Regions.Select(region => (region.Text, region.KeepOriginal))
                .SequenceEqual(final.Regions.Select(region => (region.Text, region.KeepOriginal))), "Lettering that is held back was read again.");
            // More of a title may be in view than when its second look failed.
            await stage.Run(bitmap, final with { Regions = final.Regions.Select((region, index) => region with { SecondLookFailed = index == 3 }).ToArray() });
            Require(!Known("read").Contains(shout.Text), "A title is not read again after its second look failed.");
        }
        // A second look that breaks is none. The next scan has it.
        Script(stage, Whole(page), broken: true);
        var unlooked = await stage.Run(bitmap) ?? throw new Exception("A page whose second look broke gave no result.");
        Script(stage, Whole(page), again: shout with { Text = ShoutReadAgain, Score = -.2 });
        var looked = await stage.Run(bitmap, unlooked) ?? throw new Exception("The scan after a broken second look gave no result.");
        Require(unlooked.Regions[3] is { KeepOriginal: true, Text: var held } && held == shout.Text && looked.Regions[3] is { KeepOriginal: false, Text: ShoutReadAgain },
            "A second look that broke counts as done: " + string.Join(" | ", looked.Regions));
        // Half a title is held back. Then the other half comes into view.
        stage.Evidence = region => Evidence(region) is { Role: LetteringRole.Title } title ? title with { Foreground = Colors.Red } : null;
        Box right = TitleOne with { Score = -.9 }, left = TitleTwo with { Score = -.9 };
        Script(stage, Reads(new[] { Speech, right }, Speech), again: right with { Failed = true });
        var half = await stage.Run(bitmap) ?? throw new Exception("Half a title gave no result.");
        Script(stage, Whole(new[] { Speech, right, left }), again: new[] { right with { Score = -.1 }, left with { Score = -.1 } });
        var whole = await stage.Run(bitmap, half) ?? throw new Exception("The whole title gave no result.");
        Require(half.Regions[1].KeepOriginal && whole.Regions.Skip(1).All(region => region is { KeepOriginal: false, PassageCount: 2 }), "A title gets no second look when the rest of it comes into view.");
        Console.WriteLine("PASS: unsure lettering keeps its art, is neither sent, cleaned nor read again, and gives way only to a surer second look.");
    }

    /// <summary>Q11: a translation is taken only while its passage stands as it was sent.</summary>
    private static void Deliveries()
    {
        TextRegion Region(string text, int x, string? passage = null, int order = 0, int count = 1) => new(text, new Rectangle(x, 0, 50, 100), passage, order, count,
            SourceCompleteness.Complete, SourceCompleteness.Complete, passage is null ? PassageMembershipEvidence.IndependentDetection : PassageMembershipEvidence.SharedLettering,
            PassageMembershipConfidence.Confirmed);
        CanonicalPassageResult[] Translated(PageState state) => CanonicalPassages.Bind(state.Regions).Select(passage => new CanonicalPassageResult(
            new CanonicalTranslation(passage.Source, "ja-comic", "th", "c", "p", "g", "stop", "แปล " + passage.Source.Blocks[0]), passage.RegionIndices, passage.SourceOrders, passage.AssociationId)).ToArray();
        PageState Deliver(PageState now, PageState sent, IEnumerable<CanonicalPassageResult> arrived, out int taken)
            => now.Deliver(arrived.Select(passage => (passage, sent)), out taken);
        int Taken(PageState now, PageState sent, IEnumerable<CanonicalPassageResult> arrived) { Deliver(now, sent, arrived, out int taken); return taken; }

        TextRegion a = Region("ひとつ", 0), b = Region("ふたつ", 100), c = Region("みっつ", 200);
        var sent = PageState.Unread.Read(new[] { a, b, c });
        var arrived = Translated(sent);
        var taken = Deliver(sent, sent, arrived, out int all);
        Require(all == 3 && taken.Translated == 3 && ReferenceEquals(taken, Deliver(taken, sent, arrived, out int again)) && again == 0, "A delivery is taken once.");
        Require(sent.Passages.Count == 0 && sent.Translations.All(string.IsNullOrEmpty), "A delivery changed a state that was already handed out.");

        Require(Taken(sent.Finish(new[] { a, c }), sent, arrived) == 0 && taken.Finish(new[] { a, c }) is { Translated: 0, Passages.Count: 0 },
            "Q4/Q11: after a change of count no earlier delivery stands, not even at an index that looks right.");
        var again2 = sent.Finish(new[] { a, c });
        Require(Taken(again2, again2, Translated(again2)) == 2, "The shorter list must take its own translations.");

        // The final list replaces the progressive regions in place: the same numbers, and one text that was corrected.
        var corrected = taken.Finish(new[] { a, b with { Text = "ふたり" }, c });
        Require(corrected.Translated == 3 && Taken(sent.Finish(new[] { a, b with { Text = "ふたり" }, c }), sent, arrived) == 2,
            "Q4/Q11: held passages stay on an equal count, and a late one for a corrected text is refused.");
        PageState Styled(PageState state, params SourceStyleEvidence?[] evidence) => state with { Captions = new PreparedCaptionStyles(evidence,
            Array.Empty<CaptionStyleProfile>(), Array.Empty<string>(), Array.Empty<CaptionHierarchy>(), Array.Empty<string>()) };
        Require(Styled(corrected, null, null, null).Group() is { Translated: 2 } left && left.Translations[1] == "" && left.Translations[0] == taken.Translations[0],
            "Q11: a held translation outlived the text it was made from.");

        var joined = new[] { a, b with { PassageId = "lettering:x", PassageCount = 2 }, c with { PassageId = "lettering:x", PassageOrder = 1, PassageCount = 2 } };
        Require(Taken(sent.Read(joined), sent, arrived) == 1, "Q11: a translation of one part of a title was taken after the parts were joined.");
        // Two titles swap a part: every order and count stays, only the partner is another.
        PageState Titles(string second, string fourth) => PageState.Unread.Read(new[] { Region("ひとつ", 0, "x", 0, 2), Region("ふたつ", 100, second, 1, 2),
            Region("みっつ", 200, "y", 0, 2), Region("よっつ", 300, fourth, 1, 2) });
        var titles = Titles("x", "y");
        Require(Taken(titles, titles, Translated(titles)) == 2 && Taken(titles.Read(Titles("y", "x").Regions), titles, Translated(titles)) == 0,
            "Q11: a translation of a title was taken after its parts had another partner.");

        TextRegion one = Region(TitleOne.Text, 700) with { Bounds = TitleOne.Bounds }, two = Region(TitleTwo.Text, 630) with { Bounds = TitleTwo.Bounds };
        var apart = PageState.Unread.Read(new[] { one, two });
        var styled = Styled(Deliver(apart, apart, Translated(apart), out _), Evidence(one), Evidence(two));
        var title = styled.Group();
        Require(styled.Translated == 2 && title.Regions.All(region => region.PassageCount == 2) && title.Passages.Count == 0 && title.Translations.All(string.IsNullOrEmpty)
            && Taken(title, apart, Translated(apart)) == 0, "Q11: a joined title kept the translations of its parts.");
        // The reader's next list never knows the title. It keeps its translation as long as it is one.
        var next = Deliver(title, title, Translated(title), out _).Read(new[] { one, two });
        Require(Styled(next, Evidence(one), Evidence(two)).Group() is { Translated: 2 } && Styled(next, null, null).Group() is { Passages.Count: 0 } parts
            && parts.Translations.All(string.IsNullOrEmpty), "Q11: a title lost its translation, or its parts kept it after they were taken apart.");

        var reread = sent.Amend(new[] { a, b with { Text = "ふたつめ" }, c });
        Require(Taken(reread, sent, arrived) == 2 && taken.Amend(new[] { a, b with { Text = "ふたつめ" }, c }) is { Translated: 2 } kept
            && kept.Translations[1] == "" && kept.Translations[0] == taken.Translations[0], "Q3/Q11: a translation of the earlier reading was taken or kept.");
        // The same text, now proved to be a title, is sent in another way.
        Require(taken.Amend(new[] { a, b with { TitleSubstitution = new(b.Text, b.Text, 0, 0, "glyph-components") }, c }) is { Translated: 2 },
            "Q3/Q11: a translation from before the lettering was proved was kept.");
        Require(Taken(sent.Read(new[] { a, b, c with { Cover = RegionCover.Single(new CoverPart(new Rectangle(0, 0, 50, 100), new Rectangle(0, 0, 50, 100), new PatchState.Pending())) } }), sent, arrived) == 3,
            "A change of the art under the lettering must not refuse its translation.");
        Console.WriteLine("PASS: a translation in flight is refused after a change of count, a regroup, a second reading or a corrected text, and taken otherwise.");
    }

    /// <summary>Every pass is on record once, with one end, and its events name it.</summary>
    private static void Record(string session)
    {
        var lines = File.ReadAllLines(session).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
        string? Event(JsonElement line) => line.GetProperty("ev").GetString();
        var passes = lines.Where(line => line.TryGetProperty("pass", out var pass) && pass.GetInt32() > 0).GroupBy(line => line.GetProperty("pass").GetInt32()).ToArray();
        string[] outcomes = passes.Select(pass => {
            Require(pass.Count(line => Event(line) == "pass.start") == 1 && pass.Count(line => Event(line) == "pass.end") == 1, "A pass must have one start and one end on record.");
            return pass.Single(line => Event(line) == "pass.end").GetProperty("data").GetProperty("outcome").GetString()!;
        }).ToArray();
        Require(outcomes.SequenceEqual(new[] { "ready", "ready", "ready", "ready", "ready", "ready", "dropped", "dropped", "canceled", "ready", "ready", "ready", "dropped", "ready", "failed" }
            .Concat(Enumerable.Repeat("ready", 12))),
            "The outcomes on record are not those of the passes that ran: " + string.Join(", ", outcomes));
        Require(lines.Where(line => Event(line)!.StartsWith("llm.request", StringComparison.Ordinal) || Event(line)!.StartsWith("ocr.", StringComparison.Ordinal) && Event(line) != "ocr.worker-start")
            .All(line => line.TryGetProperty("pass", out var pass) && pass.GetInt32() > 0), "A worker request on record does not name its pass.");
        // By id: the lines of requests that leave together may mix.
        Dictionary<long, int> Passages(string name, Func<JsonElement, int> count) => lines.Where(line => Event(line) == name)
            .ToDictionary(line => line.GetProperty("id").GetInt64(), line => count(line.GetProperty("data")));
        var sent = Passages("llm.request-dispatched", data => data.GetProperty("count").GetInt32());
        var named = Passages("llm.passages", data => data.GetProperty("passages").GetArrayLength());
        Require(sent.Count > 0 && sent.Values.Concat(named.Values).All(count => count == 1) && sent.Keys.ToHashSet().SetEquals(named.Keys),
            "A translation request on record does not name its one passage.");
        Console.WriteLine("PASS: every pass is on record with one start, one end and its requests.");
    }

    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
