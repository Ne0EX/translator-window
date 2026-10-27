using System;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckDisplayFit()
    {
        var style = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Auto, "Kanit", CaptionWeight.Bold,
            "#000000", CaptionEffect.None), Array.Empty<string>()) with { AutoStyling = true };
        DisplayFit Fit(string value, Rect footprint, double height = 40, LetteringRole role = LetteringRole.Banner,
            bool vertical = false, double angle = 0, double slant = 0)
            => DisplayFootprint.Fit(new SourceStyleEvidence(LetterHeight: height, Footprint: footprint,
                Role: role, Vertical: vertical, RotationDeg: angle, SlantDeg: slant), style, value, footprint, 18, 1,
                value.Split(' ', StringSplitOptions.None), CancellationToken.None)!;
        var roomy = Fit("กากา", new Rect(30, 40, 600, 300), 160);
        Require(roomy.Fits && roomy.FontSize is > 72 and <= 160, "A roomy Banner can exceed 72, but never 160 px.");
        var heading = Fit("กากา", new Rect(30, 40, 600, 300), 160, LetteringRole.Heading);
        Require(!heading.Fits || heading.FontSize <= 72, "Heading retains its 72 px cap.");
        var rotated = Fit("กากา", new Rect(30, 40, 300, 100), angle: -30, slant: 6);
        Require(rotated.Fits && rotated.Rotation == -30 && rotated.Skew == 6,
            "The inclusive rotation/slant boundaries are copied literally.");
        var horizontal = Fit("กากา", new Rect(30, 40, 300, 100), angle: 30.01, slant: 5.99);
        Require(horizontal.Rotation == 0 && horizontal.Skew == 0 && horizontal.Steps.Contains("rotation-out-of-range"),
            "An unsupported angle is horizontal and reported; sub-threshold slant is not copied.");
        var impossible = Fit("กากากากากากากากากากากากากากากากา", new Rect(0, 0, 20, 20));
        Require(!impossible.Fits && impossible.FontSize == 18 && impossible.Steps.Contains("display-unfit"),
            "No fit may cross the page body floor; impossible footprints report display-unfit.");
        var column = Fit("กา กา กา", new Rect(0, 0, 90, 280), vertical: true);
        Require(column.Fits && column.Text.Split('\n').Length is 2 or 3 && column.Compression >= .85,
            "Vertical source becomes two or three horizontal rows within its column.");
        var geometricColumn = DisplayFootprint.Fit(new SourceStyleEvidence(LetterHeight: 40,
            Footprint: new Rect(0, 0, 90, 280), Role: LetteringRole.Title), style, "กา กา กา",
            new Rect(0, 0, 90, 280), 18, 1, new[] { "กา ", "กา ", "กา" }, default)!;
        Require(geometricColumn.Fits && geometricColumn.Text.Split('\n').Length is 2 or 3,
            "A measured tall column can use horizontal rows without inventing the worker's missing vertical flag.");
        var paddedColumn = DisplayFootprint.Fit(new SourceStyleEvidence(LetterHeight: 40,
            Footprint: new Rect(15, 0, 90, 280), Role: LetteringRole.Title), style, "กา กา กา",
            new Rect(0, 0, 150, 280), 18, 1, new[] { "กา ", "กา ", "กา" }, default)!;
        Require(paddedColumn.Fits && paddedColumn.Text.Split('\n').Length is 2 or 3,
            "OCR padding does not turn a measured tall lettering footprint into a horizontal line.");
        var oneWordColumn = Fit("กา", new Rect(0, 0, 90, 280), vertical: true);
        Require(oneWordColumn.Fits && oneWordColumn.Text == "กา",
            "A one-word target fits a vertical source as one horizontal row without inventing an illegal break.");
        var compressed = Fit("กากากากากากากากา", new Rect(0, 0, 220, 90));
        Require(compressed.Fits && compressed.Steps.Contains("compress") && compressed.Compression is >= .85 and < 1,
            $"A wide single line uses compression no lower than .85: {compressed}.");
        var wrapped = Fit("กากากา กากากา", new Rect(0, 0, 120, 100));
        Require(wrapped.Fits && wrapped.Steps.Contains("wrap2") && wrapped.Text.Split('\n').Length == 2,
            $"Two legal words wrap before crossing the preferred floor: {wrapped}.");
        var floor = Fit("กากากากากากากากา", new Rect(0, 0, 180, 90));
        Require(floor.Fits && floor.Steps.Contains("floor") && floor.FontSize is >= 24 and < 30,
            $"The last shrink stops at .6 source height or the body floor: {floor}.");
        Require(roomy == roomy with { Footprint = new Rect(30, 40, 600, 300) },
            "Prepared display fit values compare by value, including their footprint.");
        var limited = Fit("กากากากากากากากา", new Rect(0, 0, 145, 90));
        Require(limited.Fits && limited.Steps.Contains("fit-limited") && limited.FontSize is >= 18 and < 24,
            $"A proven physical limit can reduce the source-relative floor, never the body floor: {limited}.");
        var limitedWrap = Fit("กากากากากา กากากากากา", new Rect(0, 0, 150, 180), 100);
        Require(limitedWrap.Fits && limitedWrap.Steps.Contains("fit-limited")
            && limitedWrap.Text.Split('\n').Length == 2 && limitedWrap.FontSize > 25,
            $"Below the source-relative floor, choose the larger feasible two-line result: {limitedWrap}.");
        var heightLimitedWrap = Fit("กากากา กากากา", new Rect(0, 0, 200, 55), 100, vertical: true);
        Require(heightLimitedWrap.Fits && heightLimitedWrap.Text.Split('\n').Length == 2
            && heightLimitedWrap.Compression == 1 && heightLimitedWrap.PaintedExtent.Height <= 55,
            "A height-limited legal wrap retains its selected size and uses available width without needless compression.");
        var outlined = style with { Paint = new CaptionPaint(Colors.Black, null, null, 0,
            new Stroke(Colors.White, .07), null, null, null, Terminal.Rounded) };
        var headingEvidence = new SourceStyleEvidence(LetterHeight: 54, Footprint: new Rect(0, 0, 60, 188),
            Role: LetteringRole.Heading);
        DisplayFit Native(double ppd) => DisplayFootprint.Fit(headingEvidence, outlined, "สารบัญ",
            new Rect(0, 0, 60, 188), 20, 1, new[] { "สารบัญ" }, default, ppd)!;
        var actualDpi = Native(1.5);
        Require(actualDpi.Fits && actualDpi.PixelsPerDip == 1.5 && actualDpi.FontSize > 21.321882
            && actualDpi.LetterHeight is > 18.37946 and < 18.4 && actualDpi.PaintedExtent.Width <= 60 && actualDpi.BodySize == 20,
            $"A 96-DPI capture on a 144-DPI display uses the complete actual shape and paint, within its source footprint: {actualDpi}.");
        var otherDpi = Native(1);
        Require(otherDpi.Fits && otherDpi.PixelsPerDip == 1 && otherDpi.PaintedExtent.Width <= 60
            && actualDpi != otherDpi, "Host DPI is part of the fitted value and cannot alias a retained fit.");
        var timing = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 8; i++)
            Require(Native(1.5) == actualDpi, "Repeated native-DPI fits retain every measured value.");
        timing.Stop();
        Require(timing.Elapsed.TotalMilliseconds < 1000,
            $"Eight warm, uncached native-DPI display fits stay under 1000 ms: {timing.Elapsed.TotalMilliseconds:F1} ms.");
        Console.WriteLine($"PASS native-DPI fit: 8 warm uncached captions {timing.Elapsed.TotalMilliseconds:F1} ms; capture 96 / display 144.");
        var failedBody = impossible with { BodySize = 23.5, Footprint = new Rect(123, 456, 30, 200) };
        var body = DisplayFootprint.FitBodyFallback(failedBody, style, "กากากา", new[] { "กา", "กา", "กา" }, default);
        Require(body.BodyFallback && !body.Fits && body.FontSize == 23.5 && body.BodySize == 23.5
            && body.Compression == 1 && body.Text == "กา\nกา\nกา",
            "A narrow body fallback uses three legal rows at the exact page size, with no compression or font shrink.");
        Require(body.Footprint == new Rect(123, 456, 30, 200)
            && Math.Abs(body.PaintedExtent.X + body.PaintedExtent.Width / 2) < 1e-8
            && Math.Abs(body.PaintedExtent.Y + body.PaintedExtent.Height / 2) < 1e-8
            && new Rect(0, 0, body.Width, body.Height).Contains(body.Ink),
            "Body fallback retains the source centre and allocates the complete ink, including Thai marks.");
        var oneBody = DisplayFootprint.FitBodyFallback(failedBody with { Footprint = new Rect(123, 456, 1000, 25) },
            style, "กากากา", new[] { "กา", "กา", "กา" }, default);
        Require(oneBody.Text == "กากากา" && oneBody.FontSize == 23.5,
            "A contained single body row wins over overflowing multi-line alternatives.");
        var overflowBody = DisplayFootprint.FitBodyFallback(failedBody with { Footprint = new Rect(123, 456, 1, 1) },
            style, "กา กา กา", new[] { "กา ", "กา ", "กา" }, default);
        Require(overflowBody.BodyFallback && !overflowBody.Fits && overflowBody.FontSize == 23.5
            && overflowBody.Text.Replace("\n", "") == "กา กา กา"
            && overflowBody.Text.Split('\n').Length is >= 1 and <= 3
            && overflowBody.Steps.Contains("display-unfit;fit-limited:body-floor"),
            "An impossible body footprint retains exact source text and size, and explicitly reports its fallback.");
        Require(body == body with { BodyFallback = true }
            && body != body with { BodyFallback = false }, "The fallback flag participates in value equality.");
        var alternateBase = style with { Typeface = "Sriracha", Weight = FontWeights.Normal };
        var alternateBody = DisplayFootprint.FitBodyFallback(failedBody with { Footprint = new Rect(0, 0, 1000, 200) },
            alternateBase, "กา", new[] { "กา" }, default);
        var originalBody = DisplayFootprint.FitBodyFallback(failedBody with { Footprint = new Rect(0, 0, 1000, 200) },
            style, "กา", new[] { "กา" }, default);
        Require(alternateBody.FontSize == 23.5 && originalBody.FontSize == 23.5
            && Math.Abs(alternateBody.Ink.Width - 23.124) < .001
            && Math.Abs(originalBody.Ink.Width - 23.735) < .001,
            $"Fallback geometry uses the supplied base face; it does not silently select the display default ({alternateBody.Ink.Width:R}/{originalBody.Ink.Width:R}).");
        bool partitionRejected = false;
        try { DisplayFootprint.FitBodyFallback(failedBody, style, "กา กา", new[] { "กา", "กา" }, default); }
        catch (ArgumentException) { partitionRejected = true; }
        Require(partitionRejected, "A partition that drops a source space is rejected.");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        bool fallbackCancelled = false;
        try { DisplayFootprint.FitBodyFallback(failedBody, style, "กา", new[] { "กา" }, cancelled.Token); }
        catch (OperationCanceledException) { fallbackCancelled = true; }
        Require(fallbackCancelled, "Body fallback preparation observes cancellation before shaping.");
        Console.WriteLine("PASS display-fit: cap, floor, transform boundaries, horizontal Thai and value equality.");
    }
}
