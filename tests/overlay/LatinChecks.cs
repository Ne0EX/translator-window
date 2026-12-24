using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using Rectangle = System.Drawing.Rectangle;
using Forms = System.Windows.Forms;

internal static partial class Program
{
    private static void CheckLatin()
    {
        byte[] LetterCells(int cellWidth)
        {
            var pixels = Enumerable.Repeat((byte)255, 160 * 36 * 4).ToArray();
            for (int cell = 0; cell < 6; cell++)
                for (int y = 10; y < 24; y++) for (int x = 10 + cell * 24; x < 10 + cell * 24 + cellWidth; x++)
                { int at = (y * 160 + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
            return pixels;
        }
        Require(SourceScriptCrossCheck.PossibleLatin(LetterCells(7),160,36)
            && !SourceScriptCrossCheck.PossibleLatin(LetterCells(14),160,36),
            "The cheap script trigger admits repeated half-em shapes but skips a row of square glyphs; it makes no keep decision.");
        Require(SourceScriptCrossCheck.TrimPlainBorder(LetterCells(7),160,36,8) == new Rectangle(2,2,143,30),
            "Only exactly uniform margins may be trimmed from a script-proof crop; glyph pixels and padding stay intact.");
        var cropPixels=LetterCells(7); cropPixels[3]=127;
        foreach(var box in new[] { new Rectangle(0,0,160,36),new Rectangle(7,8,29,20),new Rectangle(159,35,1,1) })
        {
            using var crop=SourceScriptCrossCheck.CropPixels(cropPixels,160,36,box,144,120);
            Require(crop.HorizontalResolution==144 && crop.VerticalResolution==120,
                "Buffered native-script crops preserve source DPI.");
            for(int y=0;y<box.Height;y++) for(int x=0;x<box.Width;x++)
                Require(crop.GetPixel(x,y).ToArgb()==BitConverter.ToInt32(cropPixels,((box.Y+y)*160+box.X+x)*4),
                    "Buffered native-script crops preserve every BGRA byte, including alpha and edge pixels.");
        }
        var mixedCells = Enumerable.Repeat((byte)255, 260 * 36 * 4).ToArray();
        for (int cell = 0; cell < 10; cell++)
            for (int y = 10; y < 24; y++) for (int x = 10 + cell * 24; x < 10 + cell * 24 + (cell < 4 ? 7 : 14); x++)
            { int at = (y * 260 + x) * 4; mixedCells[at] = mixedCells[at + 1] = mixedCells[at + 2] = 0; }
        Require(SourceScriptCrossCheck.PossibleLatin(mixedCells,260,36),
            "A Latin word in a mixed-script row needs checking even when most glyphs are square.");
        var hallucination = new TextRegion("ここでは文章です", new Rectangle(20, 30, 400, 120));
        var english = new[] { new TextRegion("All rights reserved", new Rectangle(10, 10, 200, 20)) };
        var kept = SourceScriptCrossCheck.Apply(hallucination, english, english);
        Require(kept.Count == 1 && kept[0].KeepOriginal && kept[0].ScriptEvidence?.Decision == "latin-agreement",
            "Independent Latin reads must stop a Japanese hallucination before translation.");
        var nativeHeading = new TextRegion("日本語の見出し", new Rectangle(10, 40, 180, 30));
        var mixed = SourceScriptCrossCheck.Apply(hallucination, english.Append(nativeHeading).ToArray(), english);
        Require(mixed.Any(region => region.Text == nativeHeading.Text && !region.KeepOriginal)
            && mixed.Any(region => region.KeepOriginal) && mixed.All(region => region.Bounds != hallucination.Bounds),
            "Mixed script paragraphs preserve Japanese translation and protect only the Latin line bounds.");
        Require(SourceScriptCrossCheck.Apply(hallucination, new[] { nativeHeading }, english).Single() == hallucination,
            "English guesses cannot override native Japanese ink without independent Latin agreement.");
        var icon = new TextRegion("の", new Rectangle(10,10,12,20));
        Require(SourceScriptCrossCheck.Apply(hallucination, english.Append(icon).Append(nativeHeading).ToArray(), english)
            .All(region => region.Text != icon.Text), "A one-symbol native read contained by agreed Latin must not create a new Japanese caption.");
        Require(SourceScriptCrossCheck.Apply(hallucination, english.Append(icon with { Bounds = new(230,10,12,20) }).ToArray(), english)
            .Single() == hallucination, "An unexplained native symbol outside agreed Latin cannot justify splitting a paragraph.");
        Require(SourceScriptCrossCheck.NeedsLatinWitness(new[] { icon }, english)
            && !SourceScriptCrossCheck.NeedsLatinWitness(new[] { nativeHeading }, english)
            && !SourceScriptCrossCheck.NeedsLatinWitness(new[] { icon with { Bounds = new(230,10,12,20) } }, english),
            "A third Latin reader may resolve an embedded symbol, never an independent Japanese line.");
        foreach (var (text, expected) in new[] {
            ("Kineingotame_Nokichoneが", SourceTextDisposition.LatinKept),
            ("©Ryu Hidari", SourceTextDisposition.LatinKept), ("123", SourceTextDisposition.LatinKept),
            ("12345が", SourceTextDisposition.LatinKept), ("1234が", SourceTextDisposition.None),
            ("abcdが", SourceTextDisposition.LatinMixed), ("abcdeが", SourceTextDisposition.LatinKept),
            ("abcd  が", SourceTextDisposition.LatinMixed),
            ("abcdefghがの", SourceTextDisposition.LatinMixed), ("abcdefghiがの", SourceTextDisposition.LatinKept),
            ("abcdefghijklmnopがのは", SourceTextDisposition.LatinMixed),
            ("Bobが来た", SourceTextDisposition.LatinMixed), ("Annへ", SourceTextDisposition.LatinMixed),
            ("ＡＢＣＤが", SourceTextDisposition.LatinMixed), ("caféが", SourceTextDisposition.LatinMixed),
            ("\U00020000Bob", SourceTextDisposition.LatinMixed), ("😀abcdが", SourceTextDisposition.LatinKept),
            ("20261027年", SourceTextDisposition.LatinKept), ("日本語。", SourceTextDisposition.None),
            ("12:30〜15:00に", SourceTextDisposition.None), ("12:30〜15:00", SourceTextDisposition.LatinKept),
            ("AM 12:30〜15:00に", SourceTextDisposition.LatinMixed),
            ("", SourceTextDisposition.None), ("  \u3000", SourceTextDisposition.None) })
        {
            Require(TextRegion.ClassifySourceText(text, "ja-comic") == expected, $"Literal Latin classification: {text} -> {expected}.");
            Require(TextRegion.ClassifySourceText(text, "en-comic") == SourceTextDisposition.None,
                "Other source languages retain their translation behavior.");
        }
        TextRegion Region(string text, Rectangle? bounds = null) => new(text, bounds ?? new(10, 10, 100, 30),
            TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.IndependentDetection,
            MembershipConfidence: PassageMembershipConfidence.Confirmed);
        var pauseMarks = new[] { ".", "...", "…", "・", "･", "·", "。", "．", "﹒", "｡", "︒", "︙",
            "\t . … ・ ･ · 。\r\n\u3000" };
        foreach (string text in pauseMarks)
        {
            var source = Region(text);
            var marks = TextRegion.ClassifySourceText(new[] { source }, "ja-comic");
            Require(marks[0].KeepOriginal && !TextRegion.TranslationReady(marks)[0]
                && CanonicalPassages.Bind(marks).IsEmpty, $"Pause marks stay visible without a translation: {text}.");
            Require(marks[0].Text == source.Text && marks[0].Bounds == source.Bounds
                && marks[0].ContentRevision == source.ContentRevision
                && ReferenceEquals(marks, TextRegion.ClassifySourceText(marks, "ja-comic")),
                "Keeping marks must preserve their exact source, bounds and identity without normalization.");
            Require(TextRegion.ClassifySourceText(text, "en-comic") == SourceTextDisposition.None,
                "Pause-mark classification retains the Japanese source-language scope.");
        }
        foreach (string text in new[] { "ん", "え", "っ", "が", "あ…", "ホッ", "失敬…", "失敬...",
                     "・が", "が。", "a・", "1。", "１・", "\U00020000・", "\u3099", "\u309a", "ﾞ", "ﾟ", "ー", "々" })
        {
            var lexical = TextRegion.ClassifySourceText(new[] { Region(text, new(10, 10, 2, 2)) }, "ja-comic");
            Require(!lexical[0].KeepOriginal && TextRegion.TranslationReady(lexical)[0]
                && CanonicalPassages.Bind(lexical).Single().Source.SourceText == text,
                $"Lexical text, digits and unsupported marks cannot use the pause-only rule, regardless of size: {text}.");
        }
        var original = new[] { Region("Next"), Region("Bobが来た"), Region("行く") };
        var times = TextRegion.ClassifySourceText(new[] { Region("12:30〜15:00に"), Region("AM 12:30〜15:00に"),
            Region("12:30〜15:00") }, "ja");
        Require(TextRegion.TranslationReady(times).SequenceEqual(new[] { true, true, false })
            && CanonicalPassages.Bind(times).Select(binding => binding.Source.SourceText)
                .SequenceEqual(new[] { "12:30〜15:00に", "AM 12:30〜15:00に" }),
            "Numeric ranges with Japanese meaning reach translation, while a range alone stays visible.");
        var classified = TextRegion.ClassifySourceText(original, "ja-comic");
        Require(classified.Select(region => region.LatinDisposition).SequenceEqual(new string?[] { "latin-kept", "latin-mixed", null })
            && TextRegion.TranslationReady(classified).SequenceEqual(new[] { false, true, true })
            && CanonicalPassages.Bind(classified).Select(binding => binding.Source.SourceText).SequenceEqual(new[] { "Bobが来た", "行く" }),
            "Only translatable source reaches canonical translation; original indices remain stable.");
        Require(ReferenceEquals(classified, TextRegion.ClassifySourceText(classified, "ja-comic"))
            && classified[0] == TextRegion.ClassifySourceText(original, "ja-comic")[0]
            && classified[0].GetHashCode() == TextRegion.ClassifySourceText(original, "ja-comic")[0].GetHashCode()
            && classified[0].ContentRevision == original[0].ContentRevision
            && classified[0].Bounds == original[0].Bounds,
            "Classification is stable, has value equality, preserves source pixels/identity, and never drops protection bounds.");
        Require(TextRegion.TranslationReady(original).All(value => value),
            "Fixed-caption fixtures that bypass recognition keep their existing contract.");
        Require(TextRegion.ClassifySourceText(classified, "en").All(region => region.Disposition == SourceTextDisposition.None),
            "Changing away from Japanese cannot retain a keep decision.");

        var grouped = new[] { "OK", "行く", "急げ" }.Select((text, order) => Region(text) with {
            PassageId = "joined", PassageOrder = order, PassageCount = 3,
            MembershipEvidence = PassageMembershipEvidence.ObservedContainerConnection
        }).ToArray();
        var separated = TextRegion.ClassifySourceText(grouped, "ja");
        Require(separated[0] is { KeepOriginal: true, PassageId: null, PassageOrder: 0, PassageCount: 1 }
            && separated[1] is { PassageId: "joined", PassageOrder: 0, PassageCount: 2 }
            && separated[2] is { PassageId: "joined", PassageOrder: 1, PassageCount: 2 }
            && CanonicalPassages.Bind(separated).Single().Source.Blocks.SequenceEqual(new[] { "行く", "急げ" })
            && ReferenceEquals(separated, TextRegion.ClassifySourceText(separated, "ja")),
            "A complete group detaches kept regions, retains Japanese order, and stabilizes after one classification.");
        var pair = TextRegion.ClassifySourceText(grouped.Take(2).Select(region => region with { PassageCount = 2 }).ToArray(), "ja");
        Require(pair[1] is { PassageId: null, PassageCount: 1, PassageOrder: 0 }
            && CanonicalPassages.Bind(pair).Single().Source.SourceText == "行く",
            "One remaining Japanese block becomes an independent translatable passage.");
        var marksAndReply = TextRegion.ClassifySourceText(new[] {
            grouped[0] with { Text = "・", PassageCount = 2 },
            grouped[1] with { Text = "が", PassageCount = 2 }
        }, "ja-comic");
        Require(marksAndReply[0] is { KeepOriginal: true, PassageId: null }
            && TextRegion.TranslationReady(marksAndReply).SequenceEqual(new[] { false, true })
            && CanonicalPassages.Bind(marksAndReply).Single().Source.SourceText == "が",
            "A kept marks lobe must not suppress or duplicate its joined one-kana reply.");
        var heldBack = grouped.Skip(1).Select((region, order) => region with { PassageOrder = order, PassageCount = 2, TitleUnreadable = true }).ToArray();
        Require(ReferenceEquals(heldBack, TextRegion.ClassifySourceText(heldBack, "ja")) && CanonicalPassages.Bind(heldBack).IsEmpty,
            "A balloon that is held back whole stays one balloon, and nothing of it is translated.");
        foreach (var incomplete in new[] { grouped.Take(2).ToArray(),
                     new[] { grouped[0], grouped[1], grouped[2] with { Text = "", TextCompleteness = SourceCompleteness.Unknown } } })
        {
            var keptIncomplete = TextRegion.ClassifySourceText(incomplete, "ja");
            Require(keptIncomplete.All(region => region.PassageId == "joined" && region.PassageCount == 3)
                && CanonicalPassages.Bind(keptIncomplete).IsEmpty,
                "Incomplete or unknown groups remain withheld without inventing unseen membership.");
        }

        const int width = 600, height = 300;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            int at = (y * width + x) * 4;
            byte shade = x is >= 200 and < 400 && y is >= 40 and < 260 ? (byte)(40 + (y - 40) * 4 / 5) : (byte)255;
            pixels[at] = pixels[at + 1] = pixels[at + 2] = shade; pixels[at + 3] = 255;
        }
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4); frame.Freeze();
        var latin = Region("Next", new(330, 90, 30, 120));
        var japanese = Region("本文", new(280, 90, 40, 120)) with {
            Cover = RegionCover.Single(new CoverPart(new(0, 0, 40, 120), new(-5, -5, 80, 130),
                new PatchState.Missing(PatchFailure.Disabled)))
        };
        var overlay = new SubtitleOverlay();
        try
        {
            foreach (var (keptRegion, reason) in pauseMarks.Prepend("Next").Select(text => (latin with { Text = text }, "latin-kept")).Concat(new[] {
                (latin with { Text = "本文", TitleUnreadable = true }, "unsure-reading"),
                (latin with { Text = "本文", TitleUnreadable = true, SecondLookFailed = true }, "title-unreadable") }))
            foreach (var role in new[] { CaptionRole.Auto, CaptionRole.Dialogue })
            {
                var observed = TextRegion.ClassifySourceText(new[] { japanese, keptRegion }, "ja");
                overlay.Render(new(0, 0, width, height), observed, new[] { "ดี", "must not appear" },
                    SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true,
                    captionStyle: CaptionStyles.ResolveInstalled(new CaptionStyleOptions(role)));
                var borders = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
                Require(borders.All(border => !Equals(border.Tag, 1))
                    && overlay.Outcomes[1] is { Cover: "visible-source", CoverKind: "none" } outcome && (outcome.Placement, outcome.CoverReason) == (reason, reason),
                    $"Kept source has neither a caption nor an erase in Auto or explicit body style: {keptRegion.Text} ({reason}).");
                var desktop = Forms.SystemInformation.VirtualScreen;
                var scale = PresentationSource.FromVisual(overlay)!.CompositionTarget!.TransformFromDevice;
                foreach (var border in borders)
                {
                    var bounds = new Rectangle((int)Math.Round(Canvas.GetLeft(border) / scale.M11) + desktop.X,
                        (int)Math.Round(Canvas.GetTop(border) / scale.M22) + desktop.Y,
                        (int)Math.Round(border.Width / scale.M11), (int)Math.Round(border.Height / scale.M22));
                    Require(!bounds.IntersectsWith(latin.Bounds), "Neighbor captions and covers must preserve the kept region's bounds.");
                }
            }
        }
        finally { overlay.Close(); }

        var crowded = Enumerable.Range(0, 30).Select(_ => Region(new string('a', 1000) + "がのは")).ToArray();
        TextRegion.ClassifySourceText(crowded, "ja");
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < 100; i++) TextRegion.ClassifySourceText(crowded, "ja");
        double milliseconds = timer.Elapsed.TotalMilliseconds / 100;
        Require(milliseconds < 10, $"Classifying 30,090 source characters must take <10 ms/frame; observed {milliseconds:F3} ms.");
        Console.WriteLine($"PASS: Latin literals, grouping, protected covers and value equality; 30-region classification {milliseconds:F3} ms/frame (<10 ms).");
    }
}
