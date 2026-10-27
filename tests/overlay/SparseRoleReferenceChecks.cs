using System;
using System.Diagnostics;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Translumo.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static void CheckSparseRoleReference()
    {
        var regions = new[] { new TextRegion("????", new Rectangle(80, 50, 116, 376)) };
        SourceStyleEvidence? Classify(double height, bool estimate = false, double? reference = null)
            => SourceStyleCache.ForPage(new SourceStyleEvidence?[] {
                new SourceStyleEvidence(LetterHeight: height, ScaleIsEstimate: estimate) },
                regions, new bool[1], new bool[1], 600, bodyReference: reference)[0];
        Require(Classify(116, reference: 24) is { Role: LetteringRole.Title, RoleCue: "double-body-scale" },
            "A qualified lone 116px title versus independent 24px body reference meets the existing double-scale Title cue.");
        Require(Classify(116) is { Role: null }, "No supplied body reference preserves the sparse baseline role.");
        Require(Classify(35, reference: 24) is { Role: LetteringRole.Body, RoleCue: "body-scale" },
            "35px against 24px body does not reach the literal 1.5x display threshold.");
        Require(Classify(40, reference: 24) is { Role: LetteringRole.Display, RoleCue: "body-scale" },
            "40px against 24px body remains Display without an independent second Title cue.");
        Require(Classify(116, true, 24) is { Role: null }, "An estimated 116px height does not gain a Title role from fallback calibration.");
        Require(Classify(116, reference: double.NaN) is { Role: null }
            && Classify(116, reference: double.PositiveInfinity) is { Role: null }
            && Classify(116, reference: -1) is { Role: null }, "Non-finite or nonpositive body references are Unknown.");
        var dense = SourceStyleCache.ForPage(new SourceStyleEvidence?[] {
            new(LetterHeight: 30), new(LetterHeight: 20), new(LetterHeight: 20), new(LetterHeight: 20) },
            new[] { regions[0], new TextRegion("??", new Rectangle(20, 400, 20, 80)),
                new TextRegion("??", new Rectangle(250, 400, 20, 80)), new TextRegion("??", new Rectangle(300, 400, 20, 80)) },
            new bool[4], new bool[4], 600, bodyReference: 12);
        Require(dense[0] is { Role: LetteringRole.Display, RoleCue: "body-scale" }
            && dense[1]?.Role == LetteringRole.Body && dense[2]?.Role == LetteringRole.Body && dense[3]?.Role == LetteringRole.Body,
            "An independent supplied 12px fallback cannot replace an existing qualified 20px page median.");
    }

    private static void CheckPreparedBodyReference()
    {
        const int width = 800, height = 400;
        var regions = new[] { new TextRegion("大見出し", new Rectangle(20, 20, 400, 120)),
            new TextRegion("本文", new Rectangle(20, 250, 140, 70)),
            new TextRegion("本文", new Rectangle(250, 250, 140, 70)),
            new TextRegion("本文", new Rectangle(500, 250, 140, 70)) };
        var heights = new[] { 60, 18, 20, 22 };
        var evidence = new SourceStyleEvidence?[4];
        var pixels = new byte[width * height * 4]; Array.Fill(pixels, (byte)255);
        for (int region = 0; region < regions.Length; region++)
        {
            evidence[region] = new SourceStyleEvidence(LetterHeight: heights[region]);
            for (int glyph = 0; glyph < 3; glyph++)
                for (int y = regions[region].Bounds.Top + 10; y < regions[region].Bounds.Top + 10 + heights[region]; y++)
                    for (int x = regions[region].Bounds.Left + 10 + glyph * (region == 0 ? 80 : 35);
                        x < regions[region].Bounds.Left + 10 + glyph * (region == 0 ? 80 : 35) + (region == 0 ? 20 : 8); x++)
                    { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
        }
        var frame = BitmapSource.Create(width, height, 144, 144, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        var targets = new[] { "คำใหญ่", "คำ", "คำ", "คำ" };
        var profile = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto), new[] { "Leelawadee UI" })
            with { AutoStyling = true };
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        int BodyPixels()
        {
            var preparation = typeof(SubtitleOverlay).GetField("stylePreparation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(overlay)!;
            return (int)preparation.GetType().GetField("BodyPixels", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(preparation)!;
        }
        try
        {
            var cold = Stopwatch.StartNew();
            var prepared = overlay.PrepareCaptionStylesAsync(frame, regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            cold.Stop();
            Require(prepared.Profiles[0].DisplayFit is { BodySize: 19.5 },
                "18/20/22px plain-white body glyphs at 144 DPI calibrate 13 DIP = 19.5 capture pixels; the 60px display is excluded.");
            for (int i = 1; i < regions.Length; i++)
                Require(prepared.Evidence[i]?.LetterHeight == heights[i]
                    && prepared.Evidence[i] is { Role: LetteringRole.Body, Footprint: null, ScaleIsEstimate: false }
                    && prepared.Hierarchies[i] == CaptionHierarchy.Body,
                    "Independent body-floor calibration preserves each original body evidence and hierarchy.");
            int pixelsCold = BodyPixels();
            Require(pixelsCold is > 0 and <= SourceStyleCache.MaxFramePixels
                && overlay.StyleMatchingThreadId != Environment.CurrentManagedThreadId && cold.ElapsedMilliseconds < 3000,
                $"Body calibration stays off dispatcher within the frame pixel budget and 3000ms; got {pixelsCold}px/{cold.Elapsed.TotalMilliseconds:F1}ms.");
            var reused = Stopwatch.StartNew();
            var again = overlay.PrepareCaptionStylesAsync(frame, regions, targets, evidence, profile, default).GetAwaiter().GetResult();
            reused.Stop();
            Require(BodyPixels() == pixelsCold && again.Profiles[0].DisplayFit is { BodySize: 19.5 }
                && reused.ElapsedMilliseconds < 300,
                $"A repeated callback reuses body measurements without added pixels within 300ms; got {reused.Elapsed.TotalMilliseconds:F1}ms.");
            Console.WriteLine($"body-reference: literalCapturePx=19.5 sampledPixels={pixelsCold} coldMs={cold.Elapsed.TotalMilliseconds:F1} reusedMs={reused.Elapsed.TotalMilliseconds:F1}");
        }
        finally { overlay.Close(); }
    }
}
