using System;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using Tsuzuki.Local;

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
        var banner = Fit("\u0e01\u0e32\u0e01\u0e32\u0e01\u0e32\u0e01\u0e32", new Rect(30, 40, 600, 80), height: 80, angle: 15);
        var painted = new RotateTransform(banner.Rotation).TransformBounds(banner.PaintedExtent);
        Require(!banner.Fits || painted.Width <= 600 && painted.Height <= 80,
            "A 15-degree 600x80 banner keeps its rotated paint inside its source footprint.");
        var horizontal = Fit("กากา", new Rect(30, 40, 300, 100), angle: 30.01, slant: 5.99);
        Require(horizontal.Rotation == 0 && horizontal.Skew == 0 && horizontal.Steps.Contains("rotation-out-of-range"),
            "An unsupported angle is horizontal and reported; sub-threshold slant is not copied.");
        var impossible = Fit("กากากากากากากากากากากากากากากากา", new Rect(0, 0, 20, 20));
        Require(!impossible.Fits && impossible.FontSize == 18 && impossible.Steps.Contains("display-unfit"),
            "No fit may cross the page body floor; impossible footprints report display-unfit.");
        var column = Fit("กา กา กา", new Rect(0, 0, 90, 280), vertical: true);
        Require(column.Fits && column.Text.Split('\n').Length is 2 or 3 && column.Compression >= .85,
            "Vertical source becomes two or three horizontal rows within its column.");
        var verticalEvidence = new SourceStyleEvidence(LetterHeight: 40, Footprint: new Rect(0, 0, 90, 280),
            Role: LetteringRole.Banner, Vertical: true);
        var verticalWords = new[] { "กา", "กา", "กา" };
        var neutralColumn = DisplayFootprint.Fit(verticalEvidence, style, "กากากา", verticalEvidence.Footprint!.Value,
            18, 1, verticalWords, default)!;
        var pricedColumn = DisplayFootprint.Fit(verticalEvidence, style, "กากากา", verticalEvidence.Footprint!.Value,
            18, 1, verticalWords, default, boundaryCosts: new[] { .9, .2 })!;
        Require(neutralColumn.Fits && pricedColumn.Fits && pricedColumn.LetterHeight >= neutralColumn.LetterHeight,
            "Vertical boundary costs cannot displace a taller completed fit.");
        var tiedEvidence = verticalEvidence with { Footprint = new Rect(0, 0, 150, 280) };
        var tied = DisplayFootprint.Fit(tiedEvidence, style, "กากากา", tiedEvidence.Footprint!.Value,
            18, 1, verticalWords, default, boundaryCosts: new[] { .9, 0d })!;
        // Use a forced two-row candidate set to keep single-line admission out of the tie comparison.
        var tiedLeft = DisplayFootprint.Fit(tiedEvidence, style, "กากากา", tiedEvidence.Footprint!.Value,
            18, 1, new[] { "กา", "กากา" }, default)!;
        var tiedRight = DisplayFootprint.Fit(tiedEvidence, style, "กากากา", tiedEvidence.Footprint!.Value,
            18, 1, new[] { "กากา", "กา" }, default)!;
        Require(tiedLeft.Fits && tiedRight.Fits && tiedLeft.LetterHeight == tiedRight.LetterHeight
            && tiedLeft.FontSize == tiedRight.FontSize && tied.Text == tiedRight.Text, "Equal-height and equal-size fits choose the cleaner boundary.");
        var missingOrientation = new SourceStyleEvidence(LetterHeight: 40.4035,
            Footprint: new Rect(0, 0, 225, 315), Role: LetteringRole.Banner);
        var missing = DisplayFootprint.Fit(missingOrientation, style, "กากากา", new Rect(0, 0, 247, 398),
            18, 1, verticalWords, default, boundaryCosts: new[] { .9, .2 })!;
        var explicitHorizontal = DisplayFootprint.Fit(missingOrientation with { Vertical = false }, style, "กากากา",
            new Rect(0, 0, 247, 398), 18, 1, verticalWords, default, boundaryCosts: new[] { .9, .2 })!;
        Require(missing == explicitHorizontal,
            "The saved 225x315 null-orientation geometry stays nonvertical; portrait dimensions alone do not supply orientation.");
        var geometricColumn = DisplayFootprint.Fit(new SourceStyleEvidence(LetterHeight: 40,
            Footprint: new Rect(0, 0, 90, 280), Role: LetteringRole.Title), style, "กา กา กา",
            new Rect(0, 0, 90, 280), 18, 1, new[] { "กา ", "กา ", "กา" }, default)!;
        Require(geometricColumn.Fits && geometricColumn.Text.Split('\n').Length is 2 or 3,
            "A measured tall column can use horizontal rows without inventing the worker's missing vertical flag.");
        // A portrait footprint without the vertical flag (a short shout, オハヨ!!) may stack three syllable rows when they
        // set larger than two.
        var portrait = DisplayFootprint.Fit(new SourceStyleEvidence(LetterHeight: 40, Footprint: new Rect(0, 0, 102, 186),
            Role: LetteringRole.Banner), style, "โอฮายโย!!", new Rect(0, 0, 102, 186), 18, 1, new[] { "โอ", "ฮาย", "โย!!" }, default)!;
        Require(portrait.Fits && portrait.Text.Split('\n').Length == 3,
            $"A portrait one-word shout stacks on its syllables: {portrait.Text.Replace('\n', '|')} at {portrait.FontSize:F1}.");
        var portraitTwo = DisplayFootprint.Fit(new SourceStyleEvidence(LetterHeight: 40, Footprint: new Rect(0, 0, 102, 186),
            Role: LetteringRole.Banner), style, "โอฮายโย!!", new Rect(0, 0, 102, 186), 18, 1,
            new[] { "โอฮาย", "โย!!" }, default)!;
        Require(portraitTwo.Fits && portrait.FontSize > portraitTwo.FontSize,
            "The portrait stack improves a successful completed two-row control.");
        // A landscape title footprint at least three source letters tall (the four-row banner) may stack three rows.
        DisplayFit Landscape(double height, params string[] parts) => DisplayFootprint.Fit(new SourceStyleEvidence(LetterHeight: 40,
            Footprint: new Rect(0, 0, 200, height), Role: LetteringRole.Banner, Vertical: false), style, "กากากา กากากา กากากา",
            new Rect(0, 0, 200, height), 18, 1, parts, default)!;
        var tallThree = Landscape(150, "กากากา ", "กากากา ", "กากากา");
        var tallTwo = Landscape(150, "กากากา กากากา ", "กากากา");
        var shortLandscape = Landscape(110, "กากากา ", "กากากา ", "กากากา");
        Require(tallThree.Fits && tallThree.Text.Split('\n').Length == 3 && tallTwo.Fits && tallThree.FontSize > tallTwo.FontSize
            && shortLandscape.Fits && shortLandscape.Text.Split('\n').Length == 2,
            $"A landscape footprint three letters tall stacks three larger rows; under three letters it keeps two: {tallThree.FontSize:F1} > {tallTwo.FontSize:F1}, {shortLandscape.Text.Replace('\n', '|')}.");
        // Long, short, short, long, long: the two short words share a row, and four rows set larger than three where the footprint has the height.
        DisplayFit Tall(double height, double[]? costs, params string[] parts) => DisplayFootprint.Fit(new SourceStyleEvidence(LetterHeight: 40,
            Footprint: new Rect(0, 0, 200, height), Role: LetteringRole.Title, Vertical: false), style, "กากากา กาก กาก กากากา กากากา",
            new Rect(0, 0, 200, height), 18, 1, parts, default, boundaryCosts: costs)!;
        var words = new[] { "กากากา ", "กาก ", "กาก ", "กากากา ", "กากากา" };
        var four = Tall(200, null, words); var three = Tall(200, null, "กากากา กาก ", "กาก ", "กากากา ", "กากากา");
        var low = Tall(130, null, words); var kept = Tall(200, new[] { .9, 0, 0, 0 }, words);
        Require(four.Fits && four.Text.Split('\n').Length == 4 && three.Fits && three.Text.Split('\n').Length == 3 && four.FontSize > three.FontSize
            && low.Fits && low.Text.Split('\n').Length < 4 && kept.Fits && kept.Text.Split('\n').Length < 4,
            $"A title with the height for it takes a fourth row, unless that breaks a word group: {four.Text.Replace('\n', '|')} at {four.FontSize:F1} > {three.FontSize:F1}, {low.Text.Replace('\n', '|')}, {kept.Text.Replace('\n', '|')}.");
        foreach (double dpi in new[] { 1d, 1.5 })
        {
            var phraseEvidence = new SourceStyleEvidence(LetterHeight: 40, Footprint: new Rect(0, 0, 102, 186),
                Role: LetteringRole.Banner, Vertical: false);
            var phrase = DisplayFootprint.Fit(phraseEvidence, style, "จะแต่งงานหรือไม่?", phraseEvidence.Footprint!.Value,
                18, 1, new[] { "จะ", "แต่งงาน", "หรือไม่?" }, default, dpi, boundaryCosts: new[] { .2, .05 })!;
            Require(phrase.Fits && phrase.Text == "จะแต่งงาน\nหรือไม่?" && phrase.PixelsPerDip == dpi,
                "An ordinary phrase keeps the cleaner two-row fit after native-DPI completion.");
        }
        var narrowEvidence = new SourceStyleEvidence(LetterHeight: 40, Footprint: new Rect(0, 0, 40, 100),
            Role: LetteringRole.Banner, Vertical: false);
        var narrow = DisplayFootprint.Fit(narrowEvidence, style, "กากากากากา", narrowEvidence.Footprint!.Value,
            18, 1, new[] { "กากา", "กากา", "กา" }, default)!;
        var narrowVertical = DisplayFootprint.Fit(narrowEvidence with { Vertical = true }, style, "กากากากากา",
            narrowEvidence.Footprint!.Value, 18, 1, new[] { "กากา", "กากา", "กา" }, default)!;
        Require(!narrow.Fits && narrowVertical.Fits && narrowVertical.Text.Split('\n').Length == 3,
            "Portrait-only wrap3 cannot rescue a legacy abstention; vertical stacking still can.");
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
        var sixWords = new[] { "กา", "กา", "กา", "กา", "กา", "กา" };
        var parallelBody = DisplayFootprint.FitBodyFallback(failedBody with { Footprint = new Rect(0, 0, 50, 200) },
            style, "กากากากากากา", sixWords, default);
        Require(parallelBody.Text == "กากา\nกากา\nกากา" && parallelBody.FontSize == 23.5,
            "The parallel fallback chooses the contained balanced three-row partition at the original body size.");
        var parallelSingle = DisplayFootprint.FitBodyFallback(failedBody with { Footprint = new Rect(0, 0, 1000, 25) },
            style, "กากากากากากา", sixWords, default);
        Require(parallelSingle.Text == "กากากากากากา" && parallelSingle.FontSize == 23.5,
            "The parallel fallback keeps a contained single row when multiple rows overflow.");
        var tiedBody = DisplayFootprint.FitBodyFallback(failedBody with { Footprint = new Rect(0, 0, 25, 200) },
            style, "กากากากา", new[] { "กา", "กา", "กา", "กา" }, default);
        Require(tiedBody.Text == "กา\nกา\nกากา" && tiedBody.FontSize == 23.5,
            "Equal-overlap fallback partitions in different lanes retain the earliest original partition.");
        var overflowBody = DisplayFootprint.FitBodyFallback(failedBody with { Footprint = new Rect(123, 456, 1, 1) },
            style, "กา กา กา", new[] { "กา ", "กา ", "กา" }, default);
        foreach (var (probeStyle, footprint, skew, expected, width, height) in new[] {
            (style, new Rect(0, 0, 1, 1), 0d, "กา กา กา", 84.130, 12.925),
            (outlined, new Rect(0, 0, 40, 100), 12d, "กา \nกา \nกา", 23.735, 62.272),
            (outlined with { Paint = outlined.Paint! with { Terminals = Terminal.Pointed } }, new Rect(0, 0, 160, 50), -15d,
                "กา \nกา กา", 53.933, 37.598)
        })
        {
            var actual = DisplayFootprint.FitBodyFallback(failedBody with { Footprint = footprint, Skew = skew },
                probeStyle, "กา กา กา", new[] { "กา ", "กา ", "กา" }, default);
            Require(actual.Text == expected && actual.FontSize == 23.5 && actual.Skew == skew
                && Math.Abs(actual.Ink.Width - width) < .001 && Math.Abs(actual.Ink.Height - height) < .001,
                $"Exact fallback selection and ink geometry must survive containment, round and pointed outlines: {actual}.");
        }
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
