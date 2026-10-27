using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Rectangle = System.Drawing.Rectangle;
using Forms = System.Windows.Forms;

internal static partial class Program
{
    private static void CheckLatin()
    {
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
        var observed = TextRegion.ClassifySourceText(new[] { japanese, latin }, "ja");
        var overlay = new SubtitleOverlay();
        try
        {
            foreach (var role in new[] { CaptionRole.Auto, CaptionRole.Dialogue })
            {
                overlay.Render(new(0, 0, width, height), observed, new[] { "ดี", "must not appear" },
                    SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true,
                    captionStyle: CaptionStyles.ResolveInstalled(new CaptionStyleOptions(role)));
                var borders = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
                Require(borders.All(border => !Equals(border.Tag, 1)), "Kept Latin has neither a caption nor a cover in Auto or explicit body style.");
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
