using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tsuzuki.Local;
using Colors = System.Windows.Media.Colors;
using PageFrame = Tsuzuki.Local.LiveTranslationSession.TranslatedFrame;

// What a newer list of the page does to the one before it, and how a pass ends.
internal static partial class Program
{
    private static async Task Lists(string python)
    {
        foreach (int jobs in new[] { 1, 2, 3 })
            using (var stage = new Stage(python, llmJobsWhileOcrActive: jobs)) await Limited(stage, jobs);
        using (var stage = new Stage(python))
        {
            await Swapped(stage);
            await Apart(stage);
            await Roles(stage);
            await CalledBack(stage);
            await Words(stage);
            await AtOnce(stage);
        }
        using (var stage = new Stage(python, inpainting: false) { Evidence = Evidence }) await Titled(stage);
    }

    private static int Canceled(Stage stage) => stage.Events.Count(item => item.What == "pipeline-translation-request-canceled");
    private static bool Holds(PageFrame frame, Box box) => frame.CanonicalPassages!.Any(passage => passage.Translation.Source.SourceText == box.Text);

    // Balloons side by side, each a passage of its own.
    private static Box[] Balloons(string name, int count) => Enumerable.Range(0, count)
        .Select(n => new Box(name + "が" + "一二三四五六"[n] + "つ", new(60 + n * 180, 500, 60, 150))).ToArray();

    /// <summary>S1 and Q9 with fewer translations beside the reader than the translator takes. A newer list takes over what is on its way, what has to
    /// wait leaves in page order, and the places are free again when the page is read or left.</summary>
    private static async Task Limited(Stage stage, int jobs)
    {
        using var bitmap = Picture();
        foreach (string name in new[] { "鳥", "魚", "花" })
        {
            var page = Balloons(name, jobs + 3);
            // The first two of the page are read last.
            Box[] first = page[2..(2 + jobs)], rest = page.Except(first).ToArray();
            // Held by a name of its own: the reader can still be at the page that was left when the next one is held.
            bool left = name == "鳥";
            Script(stage, new object[] { new { detected = page.Select(box => Json(box, false)) }, Batch(page, first), left ? "left" : "reader",
                Batch(page, rest), left ? "left" : "final", Whole(page)[0] });
            foreach (string held in left ? new[] { "left" } : new[] { "reader", "final", "translator" }) stage.Hold(held);
            int asked = stage.Asked().Length;
            using var turn = new CancellationTokenSource();
            var running = stage.Run(bitmap, token: turn.Token);
            await stage.Until(() => left ? stage.Frames("present").Any(frame => frame.TranslatedBlockCount == jobs) : Sent(stage) >= jobs, $"the first {jobs} beside the reader (page {name})");
            if (left)
            {
                turn.Cancel(); stage.Release("left");
                try { await running; throw new Exception("A cancelled pass returned a page."); } catch (OperationCanceledException) { }
                continue;
            }
            stage.Release("reader");
            await stage.Until(() => stage.Events.Count(item => item.What == "prepare") == 2, "a look at the second list");
            if (name == "魚")
            {
                await Task.Delay(100);
                Require(Sent(stage) == jobs && Canceled(stage) == 0, $"Limit {jobs}: {Sent(stage)} requests and {Canceled(stage)} called back while the first {jobs} were being translated beside the reader.");
                stage.Release("translator");
                await stage.Until(() => stage.Frames("present").Any(frame => frame.TranslatedBlockCount == page.Length), "the whole page on screen while it is still being read");
                stage.Release("final");
            }
            else
            {
                stage.Release("final");
                await stage.Until(() => Sent(stage) >= page.Length, "everything else, once the page is read");
                stage.Release("translator");
            }
            Require((await running)?.TranslatedBlockCount == page.Length, "The page lost a passage that had to wait.");
            string[] sent = stage.Asked()[asked..];
            Require(sent.Length == page.Length && Canceled(stage) == 0 && (name != "魚" || sent.SequenceEqual(first.Concat(rest).Select(box => box.Text))),
                $"Q9, limit {jobs}: {page.Length} passages were sent as {string.Join(" | ", sent)}, {Canceled(stage)} of them called back.");
        }
        Console.WriteLine($"PASS lists: with {jobs} beside the reader every passage is sent once and in page order, and a page that is left gives its places back.");
    }

    /// <summary>Lettering that is read again loses its caption, and a balloon that arrives then brings the page back to the same number of them.</summary>
    private static async Task Swapped(Stage stage)
    {
        Box early = new("もう朝だよ", new(300, 500, 60, 150)), late = new("ゆっくり行こう", new(500, 500, 60, 150));
        Box[] page = { early, Shout, late };
        stage.Evidence = Evidence;
        Script(stage, Reads(page, page));
        foreach (string name in new[] { "recover", late.Text, ShoutReadAgain }) stage.Hold(name);
        using var bitmap = Picture();
        var running = stage.Run(bitmap);
        await stage.Until(() => stage.Frames("present").Any(frame => Holds(frame, early) && Holds(frame, Shout)), "the first two captions");
        stage.Release("recover");
        await stage.Until(() => Sent(stage) == 4, "the lettering as it was read again");
        stage.Release(late.Text);
        await stage.Until(() => stage.Frames("publish").Any(frame => Holds(frame, late)), "the balloon's translation");
        stage.Release(ShoutReadAgain);
        Require((await running)?.TranslatedBlockCount == 3 && stage.Frames("present").Any(frame => Holds(frame, late) && frame.TranslatedBlockCount == 2),
            "A caption was not drawn because it took the place of another one.");
        Console.WriteLine("PASS lists: a caption that takes the place of another one is drawn.");
    }

    /// <summary>A title that is none any more once the whole page is read, and a text that reads differently after the reader has failed. The window
    /// refuses a page that still holds either translation.</summary>
    private static async Task Apart(Stage stage)
    {
        Box late = new("遅いから帰ろう", new(300, 500, 60, 150)), other = new("また明日ね", new(500, 500, 60, 150));
        Box[] page = { late, TitleOne with { Text = "夜明けの" }, TitleTwo with { Text = "約束" }, other }, again = { late, page[1], page[2], other with { Text = "また明日な" } };
        bool title = true;
        stage.Evidence = region => title ? Evidence(region) : null;
        Script(stage, Reads(page, page[1..])[..3].Append(new { once = "failed" }).ToArray());
        stage.Hold("reader");
        using var bitmap = Picture();
        var running = stage.Run(bitmap);
        await stage.Until(() => stage.Frames("present").Any(frame => frame.TranslatedBlockCount == 3), "the title and a balloon on screen");
        title = false;
        Script(stage, Reads(again, again));
        stage.Hold(page[1].Text);
        stage.Release("reader");
        await stage.Until(() => stage.Frames("present").Any(frame => Holds(frame, late)), "a caption while the parts of the title are still being translated");
        stage.Release(page[1].Text);
        var final = await running ?? throw new Exception("A readable page gave no result.");
        Require(final.TranslatedBlockCount == 4 && again.All(box => Holds(final, box)), "The page lost a passage that was read or joined differently.");
        Console.WriteLine("PASS lists: a title that is taken apart and a text that is read differently are translated anew, and the page is drawn meanwhile.");
    }

    /// <summary>Q3: a second look at the lettering can change every kind of title, so none of them is sent before it. What else was read is.</summary>
    private static async Task Roles(Stage stage)
    {
        var roles = new[] { LetteringRole.Title, LetteringRole.Heading, LetteringRole.Display, LetteringRole.Banner };
        var page = Balloons("星", 5);
        stage.Evidence = region => Array.FindIndex(page, 1, box => box.Text == region.Text) is > 0 and var n
            ? Evidence(region with { Text = Shout.Text })! with { Role = roles[n - 1] } : null;
        var again = page[1..].Select(box => box with { Text = box.Text + "よ" }).ToArray();
        stage.Script(new { read = Whole(page), thai = Thai, recover = new object[] { "recover", new { regions = again.Select(box => Json(box, true)) } } });
        stage.Hold("recover");
        int asked = stage.Asked().Length;
        using var bitmap = Picture();
        var running = stage.Run(bitmap);
        await stage.Until(() => stage.Asked().Length > asked && stage.Requests("reader")[^1].GetProperty("kind").GetString() == "recover", "the balloon beside the second look");
        await Task.Delay(50);
        Require(stage.Asked()[asked..].SequenceEqual(new[] { page[0].Text }), "Q3: lettering was sent before it was read again: " + string.Join(" | ", stage.Asked()[asked..]));
        stage.Release("recover");
        Require((await running)?.TranslatedBlockCount == page.Length && stage.Asked()[asked..].SequenceEqual(again.Prepend(page[0]).Select(box => box.Text)),
            "Lettering was not sent once, as it was read again: " + string.Join(" | ", stage.Asked()[asked..]));
        Console.WriteLine("PASS lists: a title, a heading, display lettering and a banner wait for the second look, a balloon does not.");
    }

    /// <summary>What nobody waits for any more is called back: a passage that the final list drops, and all of a page that is gone.</summary>
    private static async Task CalledBack(Stage stage)
    {
        stage.Evidence = _ => null;
        using var bitmap = Picture();
        foreach (bool gone in new[] { false, true })
        {
            // The reader's client drops the box inside the other one when the page is read.
            Box around = new(gone ? "晩ごはんを作る" : "朝ごはんを食べる", new(300, 400, 120, 140)), inside = new("ごはんを", new(310, 410, 50, 100));
            Script(stage, Reads(new[] { around, inside }, around, inside));
            stage.Hold("reader"); stage.Hold("translator");
            var running = stage.Run(bitmap);
            await stage.Until(() => Sent(stage) == 2, "both passages of the reading");
            if (gone) stage.OnScreen++;
            stage.Release("reader");
            await stage.Until(() => Canceled(stage) == (gone ? 2 : 1), gone ? "the end of the requests of a page that is gone" : "the end of a passage that the final list does not name");
            stage.Release("translator");
            var final = await running;
            Require(gone ? final is null : final?.TranslatedBlockCount == 1, gone ? "A pass of an old generation returned a page." : "The shorter list lost its passage.");
        }
        Console.WriteLine("PASS lists: a passage that the final list drops and the passages of a page that is gone are called back.");
    }

    /// <summary>Q12: the words in colour are asked for together, beside the cleaner. That is a head start only: when the rebuilt art shows none of them, or
    /// the cleaning fails, the pass ends while the translator is still at them.</summary>
    private static async Task Words(Stage stage)
    {
        stage.Evidence = region => new(Role: LetteringRole.Body, Accents: new[] { new SourceAccent(region.Text[..1], Colors.Red) });
        using var bitmap = Picture();
        foreach (bool fails in new[] { false, true })
        {
            var page = Balloons(fails ? "雲" : "月", 2);
            page[0] = page[0] with { Art = true };
            Script(stage, Reads(page, page), art: page[0]);
            stage.OnArt = evidence => fails ? throw new InvalidOperationException("simulated") : evidence! with { Accents = null };
            stage.Hold("reader"); stage.Hold("cleaner");
            var running = stage.Run(bitmap);
            await stage.Until(() => stage.Frames("present").Any(frame => frame.TranslatedBlockCount == 2), "both passages on screen");
            stage.Hold("translator"); stage.Release("reader");
            await stage.Until(() => Sent(stage) == 4, "the words in colour of both passages");
            stage.Release("cleaner");
            string end;
            try { end = (await running.WaitAsync(TimeSpan.FromSeconds(5)))?.TranslatedBlockCount == 2 ? "whole" : "not whole"; }
            catch (Exception error) when (error is TimeoutException or InvalidOperationException) { end = error is TimeoutException ? "still waiting after 5 s" : error.Message; }
            Require(end == (fails ? "simulated" : "whole") && stage.Llm.CanonicalCacheState.Inflight == 0,
                $"After the cleaning {(fails ? "failed" : "showed no word in colour")} the page was {end}, with {stage.Llm.CanonicalCacheState.Inflight} words on their way.");
            stage.Release("translator");
        }
        stage.OnArt = evidence => evidence;
        Console.WriteLine("PASS lists: the words in colour are asked for together, and a pass does not wait for those that the rebuilt art does not show.");
    }

    /// <summary>S1: the pace of the captions does not hold the cleaner back. The complete page is handed over and drawn once.</summary>
    private static async Task AtOnce(Stage stage)
    {
        stage.Evidence = _ => null;
        using var bitmap = Picture();
        var waits = new List<double>();
        foreach (string name in new[] { "犬", "猫", "馬" })
        {
            var page = Balloons(name, 2);
            Script(stage, Reads(page, page));
            stage.Hold(page[1].Text);
            var running = stage.Run(bitmap);
            await stage.Until(() => stage.Frames("present").Any() && IsRead(stage), "the first caption and the final list");
            stage.Release(page[1].Text);
            Require((await running)?.TranslatedBlockCount == 2, "The last translation did not reach the page.");
            double Ms(string what) => JsonSerializer.SerializeToElement(stage.Events[stage.At(what, last: true)].Detail).GetProperty("elapsedMs").GetDouble();
            waits.Add(Ms("pipeline-inpainting-gate") - Ms("pipeline-translation-request-complete"));
            Require(stage.Frames("publish").Count(frame => frame.TranslatedBlockCount == 2) == 1 && stage.Frames("present").Count(frame => frame.TranslatedBlockCount == 2) == 1,
                "The complete page was not handed over once and drawn once.");
        }
        string times = string.Join(", ", waits.Select(wait => wait.ToString("F0")));
        Require(waits.Min() < 50, $"The cleaning began {times} ms after the last translation: it waited for the next drawing beat.");
        Console.WriteLine($"PASS lists: the last caption is drawn at once; the cleaning began {times} ms after its translation.");
    }
}
