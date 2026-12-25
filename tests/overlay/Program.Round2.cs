using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    private static void CheckRound2()
    {
        var automatic = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto)) with { AutoStyling = true };
        var cream = Color.FromRgb(252, 253, 238);
        var copied = CaptionStyles.FromSource(automatic, new SourceStyleEvidence(cream, Colors.Black));
        var readable = CaptionStyles.OnCover(copied, Colors.White);
        Require(readable.Foreground == Colors.Black && readable.EffectColor == cream,
            "Copied cream on a white cover must move to the outline, leaving a contrasting fill.");
        Require(CaptionStyles.OnCover(copied, Colors.DarkGreen) == copied,
            "Copied light ink that contrasts with rebuilt dark art keeps its polarity.");
        var explicitInk = copied with { Choices = new CaptionStyleOptions(CaptionRole.Auto, Foreground: "#FFFCFDEE", Effect: CaptionEffect.None) };
        Require(CaptionStyles.OnCover(explicitInk, Colors.White) == explicitInk,
            "A cover contrast correction must retain explicit Custom properties.");
        var noEffect = CaptionStyles.FromSource(automatic with { Effect = CaptionEffect.None,
            Choices = new CaptionStyleOptions(CaptionRole.Auto, Effect: CaptionEffect.None) },
            new SourceStyleEvidence(Colors.Black, Colors.White));
        var plainReadable = CaptionStyles.OnCover(noEffect, Color.FromRgb(100, 100, 100));
        Require(plainReadable.Foreground == Colors.White && plainReadable.Effect == CaptionEffect.None
            && plainReadable.Paint is null,
            "Ordinary automatic no-effect ink retains background contrast after the late style pass.");
        Require(CaptionStyles.OnCover(noEffect with {
                Choices = new CaptionStyleOptions(CaptionRole.Auto, Foreground: "#000000", Effect: CaptionEffect.None)
            }, Color.FromRgb(100, 100, 100)).Foreground == Colors.Black,
            "An explicit no-effect foreground remains unchanged.");
        var measured = noEffect with { Paint = new CaptionPaint(Colors.Black, null, null, 0,
            new Stroke(Colors.White, .07), null, null, null, null) };
        Require(CaptionStyles.OnCover(measured, Color.FromRgb(100, 100, 100)) == measured,
            "Layered ink retains its measured contrasting ring independently of the legacy effect enum.");
        var outlinedPatch = copied with { Paint = new CaptionPaint(cream, null, null, 0,
            new Stroke(Colors.Black, .07), null, null, null, null) };
        Require(CaptionStyles.OnCover(outlinedPatch, Colors.White, patchEvidence: true) == outlinedPatch
            && CaptionStyles.OnCover(outlinedPatch, Colors.White) == outlinedPatch,
            "A qualified fill remains visible against its contrasting outline and cover, independently of evidence origin.");
        var yellow = Color.FromRgb(255, 255, 134);
        var pink = Color.FromRgb(250, 81, 110);
        var banner = outlinedPatch with { Foreground = yellow, Paint = outlinedPatch.Paint! with {
            Start = yellow, Inner = new Stroke(pink, .07) } };
        var guarded = CaptionStyles.OnCover(banner, Color.FromRgb(190, 190, 190), patchEvidence: true);
        Require(guarded.Foreground == yellow && guarded.Paint is { Start: var coreColor, Inner.Color: var ring, Outer.Color: var guard }
            && coreColor == yellow && ring == pink && guard == Colors.White
            && guarded.Paint.Outer!.Width == banner.Paint!.Inner!.Width,
            "A patch's yellow core and pink ring survive on similar ground with a contrasting outer guard.");
        Require(CaptionStyles.OnCover(guarded, Color.FromRgb(190, 190, 190)) == guarded,
            "A repeated contrast pass preserves an existing qualified outer guard and its source fill.");
        var distinctCore = banner with { Foreground = Color.FromRgb(240, 240, 240), Paint = banner.Paint! with {
            Start = Color.FromRgb(240, 240, 240), Inner = new Stroke(Color.FromRgb(120, 120, 120), .07) } };
        var coreGuard = CaptionStyles.OnCover(distinctCore, Color.FromRgb(170, 170, 170));
        Require(coreGuard == distinctCore,
            "A contrasting core stays readable when only its ring blends into uniform ground.");
        var unevenCore = distinctCore with { Foreground = Color.FromRgb(230, 230, 230), Paint = distinctCore.Paint! with {
            Start = Color.FromRgb(230, 230, 230) } };
        var unevenGround = Color.FromRgb(160, 160, 160);
        var unevenGuard = CaptionStyles.OnCover(unevenCore, unevenGround, backgroundUnevenness: 20);
        Require(CaptionStyles.OnCover(unevenCore, unevenGround) == unevenCore
            && unevenGuard.Foreground == unevenCore.Foreground && unevenGuard.Paint!.Inner == unevenCore.Paint!.Inner
            && unevenGuard.Paint.Outer is { Color: var unevenGuardColor, Width: .07 } && unevenGuardColor == Colors.White
            && CaptionStyles.OnCover(unevenGuard, unevenGround, backgroundUnevenness: 20) == unevenGuard
            && CaptionStyles.OnCover(unevenCore with { Choices = new CaptionStyleOptions(Effect: CaptionEffect.Outline) },
                unevenGround, backgroundUnevenness: 20).Paint == unevenCore.Paint,
            "Ground variation can obscure a ring despite mean contrast, without replacing known or explicit layers.");
        foreach (var ink in new[] { Colors.Black, Colors.White })
        {
            var edgeColor = ink == Colors.Black ? Colors.White : Colors.Black;
            var neutral = banner with { Foreground = ink, Paint = banner.Paint! with { Start = ink, Inner = new Stroke(edgeColor, .07) } };
            Require(CaptionStyles.OnCover(neutral, Colors.Gray, backgroundUnevenness: 100) == neutral,
                "Black and white cannot both lose contrast against the same ground, so their pair needs no extra ring.");
        }
        var crossing = CaptionStyles.FromSource(automatic, new SourceStyleEvidence(Outline: Colors.Gray,
            ForegroundGradient: (Colors.Black, Colors.White), Role: LetteringRole.Title));
        var crossingFix = CaptionStyles.OnCover(crossing, Colors.Gray);
        Require(crossingFix.Foreground != crossing.Foreground && crossingFix.Paint?.End is null,
            "A gradient crossing its own ring colour cannot use endpoint contrast to bypass the readable fill fallback.");
        Require(CaptionStyles.OnCover(outlinedPatch with { Paint = outlinedPatch.Paint! with { Inner = null } }, Colors.White, true).Foreground == Colors.Black
            && CaptionStyles.OnCover(outlinedPatch with { Paint = outlinedPatch.Paint! with { Inner = new Stroke(Colors.White, .07) } }, Colors.White, true).Foreground == Colors.Black
            && CaptionStyles.OnCover(outlinedPatch with { Paint = outlinedPatch.Paint! with { Inner = new Stroke(Colors.Black, 0) } }, Colors.White, true).Foreground == Colors.Black
            && CaptionStyles.OnCover(outlinedPatch with { Paint = outlinedPatch.Paint! with { Inner = new Stroke(Color.FromArgb(128, 0, 0, 0), .07) } }, Colors.White, true).Foreground == Colors.Black,
            "Missing, low-contrast, zero-width or translucent outlines keep the contrast fallback.");
        var fineRing = outlinedPatch with { Paint = outlinedPatch.Paint! with { Inner = new Stroke(Colors.Black, .01) } };
        Require(CaptionStyles.OnCover(fineRing, Colors.White).Foreground == Colors.Black,
            "An opaque hairline below the one-DIP body-scale floor cannot carry low-contrast fill.");
        Require(CaptionStyles.OnCover(automatic with { AutoStyling = false }, Colors.Black).Foreground == Colors.Black,
            "Base polarity remains the separately tested near-black-ground floor.");

        const int width = 180, height = 260;
        var pixels = new byte[width * height * 4];
        void Paint(int x, int y, byte shade)
        { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = shade; pixels[at + 3] = 255; }
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++) Paint(x, y, (byte)(18 + y / 5));
        var core = new Drawing.Rectangle(50, 45, 80, 170);
        for (int y = 55; y < 205; y++) for (int x = 60; x < 120; x++)
            if ((y - 55) % 35 < 24 && ((x - 60) % 28 < 5 || (y - 55) % 35 is >= 9 and < 14)) Paint(x, y, 255);
        var erased = LetteringEraser.Erase(pixels, width, height, core, default);
        Require(erased is { FlatBackground: true }, "A gentle dark band is reconstructable without LaMa or a white square.");
        Require(LetteringEraser.Erase(pixels, width, height, core, default, requireFlat: true) is { } flatOnly
            && flatOnly.Patch.SequenceEqual(erased!.Patch), "Flat-only style preparation preserves the exact qualified reconstruction.");
        int at = ((60 - erased!.Bounds.Y) * erased.Bounds.Width + 60 - erased.Bounds.X) * 4;
        Require(Math.Abs(erased.Patch[at] - 30) <= 3, "The band must retain its slope under erased glyphs.");
        for (int y = 0; y < height; y += 2) for (int x = 0; x < width; x++) Paint(x, y, (byte)(36 + y / 5));
        Require(LetteringEraser.Erase(pixels, width, height, core, default) is { FlatBackground: false },
            "A similar pale texture must not become a smooth-band erase.");
        Require(LetteringEraser.Erase(pixels, width, height, core, default, requireFlat: true) is null,
            "Style preparation rejects textured reconstruction before doing unused ink/paint work.");

        CheckContainerPatch(automatic);
        CheckContainerFringe();
        CheckColoredFrame();
        CheckContourAnchor();
        CheckBlankColumn();
        CheckPendingNeighbourCover();
        CheckKeptMark();
        CheckOverlappingBadge();
        CheckNarrowBlock(48, new Drawing.Rectangle(350, 100, 60, 220), "รับผิดชอบ");
        CheckNarrowBlock(100, new Drawing.Rectangle(380, 104, 34, 216), "ข้อความภาษาไทยยาวหลายคำ");
        CheckPassageClearance();
        CheckLargeFreeLabel(automatic);
        CheckFreeLabels(automatic);
        Console.WriteLine("PASS round-2: decided-cover contrast, smooth dark band, texture rejection and closed container protection.");
    }

    private static void CheckLargeFreeLabel(CaptionStyleProfile automatic)
    {
        const int width = 900, height = 420;
        using var bitmap = new Drawing.Bitmap(width, height);
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            g.Clear(Drawing.Color.Gray);
            for (int y = 0; y < height; y += 6) g.FillRectangle(Drawing.Brushes.LightGray, 0, y, width, 2);
            g.FillRectangle(Drawing.Brushes.Black, 278, 40, 3, 320);
            for (int i = 0; i < 3; i++)
            {
                g.FillEllipse(Drawing.Brushes.White, 500 + i * 125, 40, 110, 230);
                for (int y = 80; y < 220; y += 28) g.FillRectangle(Drawing.Brushes.Black, 545 + i * 125, y, 18, 18);
            }
            for (int y = 100; y < 260; y += 40) g.FillRectangle(Drawing.Brushes.Black, 310, y, 30, 30);
        }
        using var png = new MemoryStream(); bitmap.Save(png, Drawing.Imaging.ImageFormat.Png); png.Position = 0;
        var frame = BitmapFrame.Create(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad); frame.Freeze();
        var evidence = new Drawing.Rectangle(250, 60, 200, 280);
        TextRegion Region(string text, Drawing.Rectangle bounds, Drawing.Rectangle? area = null) => new(text, bounds,
            TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
            MembershipConfidence: PassageMembershipConfidence.Confirmed, SourceEvidenceBounds: area);
        var regions = Enumerable.Range(0, 3).Select(i => Region("普通の文字", new(545 + i * 125, 80, 18, 140)))
            .Append(Region("大きい文字", new(305, 95, 40, 170), evidence) with {
                Cover = RegionCover.Single(new CoverPart(new(0, 0, 40, 170), new(-4, -4, 48, 178),
                    new PatchState.Missing(PatchFailure.Disabled))) }).ToArray();
        var overlay = new SubtitleOverlay();
        try
        {
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), regions,
                new[] { "ข้อความ", "ข้อความ", "ข้อความ", "ภูเขาของกษัตริย์" }, SubtitleStyle.Overwrite, 6, frame,
                japaneseToThai: true, captionStyle: automatic);
            var captions = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Where(border => border.Child is TextBlock && border.Uid != "association-badge").ToDictionary(border => (int)border.Tag);
            var label = captions[3];
            var dpi = VisualTreeHelper.GetDpi(overlay);
            var desktop = System.Windows.Forms.SystemInformation.VirtualScreen;
            var bounds = new Drawing.Rectangle((int)Math.Round(Canvas.GetLeft(label) * dpi.DpiScaleX) + desktop.Left,
                (int)Math.Round(Canvas.GetTop(label) * dpi.DpiScaleY) + desktop.Top,
                (int)Math.Round(label.Width * dpi.DpiScaleX), (int)Math.Round(label.Height * dpi.DpiScaleY));
            double body = captions.Where(item => item.Key != 3).Select(item => ((TextBlock)item.Value.Child).FontSize).Order().ElementAt(1);
            Require(((TextBlock)label.Child).FontSize >= body * 1.2
                && evidence.Contains(bounds) && bounds.Left > 280
                && (long)bounds.Width * bounds.Height <= 8L * regions[3].Bounds.Width * regions[3].Bounds.Height,
                $"Large free lettering must try page size within its evidence, clear of the panel rule and area cap: size={((TextBlock)label.Child).FontSize}, body={body}, bounds={bounds}.");
        }
        finally { overlay.Close(); }
    }

    // Where a caption goes that has no clean place in a balloon of its own.
    private static void CheckFreeLabels(CaptionStyleProfile automatic)
    {
        const int width = 520, height = 340;
        (Drawing.Rectangle Bounds, double Size) Placed(string target, Drawing.Rectangle source, Action<Drawing.Graphics> paint)
        {
            using var bitmap = new Drawing.Bitmap(width, height);
            using (var g = Drawing.Graphics.FromImage(bitmap))
            {
                g.Clear(Drawing.Color.White);
                paint(g);
                bool level = source.Width > source.Height;
                for (int i = 0; i < 4; i++)
                {
                    // Strokes, not blocks: a solid piece counts as artwork.
                    int x = source.X + 4 + (level ? 24 * i : 0), y = source.Y + 3 + (level ? 0 : 24 * i);
                    foreach (int row in new[] { 0, 8, 17 }) g.FillRectangle(Drawing.Brushes.Black, x, y + row, 18, 3);
                    g.FillRectangle(Drawing.Brushes.Black, x + 7, y, 4, 20);
                }
            }
            using var png = new MemoryStream(); bitmap.Save(png, Drawing.Imaging.ImageFormat.Png); png.Position = 0;
            var frame = BitmapFrame.Create(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad); frame.Freeze();
            var region = new TextRegion("山の王様", source, TextCompleteness: SourceCompleteness.Complete,
                MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed);
            var overlay = new SubtitleOverlay();
            try
            {
                overlay.Render(new Drawing.Rectangle(0, 0, width, height), new[] { region }, new[] { target },
                    SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true, captionStyle: automatic);
                var label = ((Canvas)overlay.Content).Children.OfType<Border>()
                    .Single(border => border.Child is TextBlock && border.Uid != "association-badge");
                var dpi = VisualTreeHelper.GetDpi(overlay);
                var desktop = System.Windows.Forms.SystemInformation.VirtualScreen;
                return (new((int)Math.Round(Canvas.GetLeft(label) * dpi.DpiScaleX) + desktop.Left,
                    (int)Math.Round(Canvas.GetTop(label) * dpi.DpiScaleY) + desktop.Top,
                    (int)Math.Round(label.Width * dpi.DpiScaleX), (int)Math.Round(label.Height * dpi.DpiScaleY)), ((TextBlock)label.Child).FontSize);
            }
            finally { overlay.Close(); }
        }
        void Balloon(Drawing.Graphics g, Drawing.Rectangle area)
        {
            g.Clear(Drawing.Color.Gray);
            for (int y = 0; y < height; y += 6) g.FillRectangle(Drawing.Brushes.LightGray, 0, y, width, 2);
            g.FillEllipse(Drawing.Brushes.White, area);
            using var pen = new Drawing.Pen(Drawing.Color.Black, 3); g.DrawEllipse(pen, area);
        }
        const string king = "ภูเขาลูกนี้เป็นของกษัตริย์องค์เก่า", people = king + "ที่ทุกคนรัก";
        Drawing.Rectangle level = new(200, 150, 100, 26), upright = new(237, 113, 26, 100);
        // Panel borders nearer to the lettering than the margin a box starts with, one below it and one to its left.
        var above = Placed(king, level, g => g.FillRectangle(Drawing.Brushes.Black, 20, 177, 480, 2)).Bounds;
        var beside = Placed(king, level, g => g.FillRectangle(Drawing.Brushes.Black, 197, 20, 2, 300)).Bounds;
        Require(above.Bottom <= 177 && beside.Left >= 199,
            $"A caption never crosses the panel border right beside its lettering: rows {above.Top} to {above.Bottom}, border 177; columns {beside.Left} to {beside.Right}, border 197.");
        // More text than the balloon holds: a size smaller stays near it, the largest size makes a tower of narrow rows.
        var narrow = new Drawing.Rectangle(200, 101, 100, 124);
        var near = Placed(people, upright, g => Balloon(g, narrow)).Bounds;
        Require(Drawing.Rectangle.Inflate(narrow, 12, 12).Contains(near), $"A caption with no clean place stays near its own ground: {near} at {narrow}.");
        // A balloon that holds the words only where the end of a row touches its outline.
        var round = new Drawing.Rectangle(188, 101, 124, 124);
        var touched = Placed(people, level, g => Balloon(g, round)).Bounds;
        Require(round.Contains(touched), $"An outline that is only touched is better than rows beyond it: {touched} in {round}.");
    }

    // Upright lettering between ruled lines, with blank paper above and below it.
    private static void CheckBlankColumn()
    {
        const int width = 700, height = 500;
        var sources = new[] { new Drawing.Rectangle(280, 245, 76, 84), new Drawing.Rectangle(488, 157, 58, 83) };
        var page = new DrawingVisual();
        using (var dc = page.RenderOpen())
        {
            var white = Brushes.White; var black = Brushes.Black;
            dc.DrawRectangle(white, null, new System.Windows.Rect(0, 0, width, height));
            void Line(double x0, double y0, double x1, double y1, double w)
                => dc.DrawLine(new Pen(black, w), new System.Windows.Point(x0, y0), new System.Windows.Point(x1, y1));
            Line(226, 228.5, 497, 228.5, 1); Line(264.5, 231, 264.5, 449, 2); Line(130, 306.5, 274, 306.5, 1);
            Line(360, 306.5, 506, 306.5, 2); Line(338, 229.5, 482, 229.5, 2); Line(548, 229.5, 696, 229.5, 2);
            foreach (var source in sources)
            {
                double glyph = Math.Min(24, Math.Max(12, source.Width * (source.Width > 44 ? .45 : .85)));
                for (double x = source.Right - glyph; x >= source.Left - 1; x -= glyph + 3)
                    for (double y = source.Top; y + glyph <= source.Bottom + 1; y += glyph + 2)
                        dc.DrawText(new FormattedText("あ", System.Globalization.CultureInfo.GetCultureInfo("ja-JP"),
                            System.Windows.FlowDirection.LeftToRight, new Typeface("Yu Gothic"), glyph * .92, black, 1),
                            new System.Windows.Point(x, y - glyph * .2));
            }
        }
        var frame = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        frame.Render(page); frame.Freeze();
        var regions = sources.Select(source => new TextRegion("本文のことば", source, TextCompleteness: SourceCompleteness.Complete,
            MembershipEvidence: PassageMembershipEvidence.IndependentDetection, MembershipConfidence: PassageMembershipConfidence.Confirmed)).ToArray();
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            overlay.RenderPrepared(new(0, 0, width, height), regions, new[] { "เอ๊ะ?!", "ความรู้สึกแบบนี้คืออะไรกันแน่" }, SubtitleStyle.Overwrite,
                new SourceStyleEvidence[2], 6, frame, japaneseToThai: true,
                captionStyle: CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto)), schedulePreparation: false);
            var text = (TextBlock)((Canvas)overlay.Content).Children
                .OfType<Border>().Single(b => b.Child is TextBlock && Equals(b.Tag, 1)).Child;
            Require(text.Text.Split('\n').Length <= 3, "Blank paper beside lettering must not turn a three-line block into a column: "
                + text.Text.Replace("\r", "").Replace('\n', '|') + " at " + text.FontSize);
        }
        finally { overlay.Close(); InpaintedArt.Clear(); }
    }

    private static void CheckContourAnchor()
    {
        var area = new Drawing.Rectangle(0, 0, 200, 200);
        var mask = Enumerable.Repeat(true, area.Width * area.Height).ToArray();
        SourceCoverPlan Plan() => new(SourceCoverClass.Plain, area, area, area, mask,
            new byte[mask.Length * 4], mask.Count(covered => covered));
        var source = new Drawing.Point(50, 80);
        Require(SubtitleOverlay.ContourAnchor(new[] { Plan() }, area, area, source, _ => { }, default)
            == new Drawing.Point(98, 98), "An off-centre source moves toward the measured contour centroid.");
        Require(SubtitleOverlay.ContourAnchor(new[] { Plan() }, area, area, source, _ => { }, default, maximumShift: 3)
            == new Drawing.Point(53, 83), "A tiny source bounds the shift even inside a large shared contour.");
        for (int y = 0; y < 200; y++) for (int x = 80; x < 92; x++) mask[y * 200 + x] = false;
        var held = SubtitleOverlay.ContourAnchor(new[] { Plan() }, area, area, source, _ => { }, default);
        Require(held.X < 77, "A caption anchor must not cross an uncovered neck to reach another lobe.");
        var group = SubtitleOverlay.ContourAnchor(new[] { Plan(), Plan() }, area, area,
            new Drawing.Point(85, 80), _ => { }, default);
        Require(group.X > 92, "A shared passage's centre can cross the empty partition between its individually checked blocks.");
        Array.Fill(mask, false);
        Require(SubtitleOverlay.ContourAnchor(new[] { Plan() }, area, area, source, _ => { }, default) == source,
            "Missing contour evidence keeps the Japanese-box anchor.");
        var neckArea = new Drawing.Rectangle(0, 0, 240, 120);
        var neckMask = new bool[240 * 120];
        for (int y = 0; y < 120; y++) for (int x = 0; x < 240; x++)
            neckMask[y * 240 + x] = x < 80 ? y is >= 20 and < 100 : x < 100 ? y is >= 50 and < 70 : true;
        var neck = new SourceCoverPlan(SourceCoverClass.Plain, neckArea, neckArea, neckArea, neckMask,
            new byte[neckMask.Length * 4], neckMask.Count(covered => covered));
        Require(SubtitleOverlay.ContourAnchor(new[] { neck }, neckArea, neckArea, new Drawing.Point(60, 58), _ => { }, default)
                == new Drawing.Point(79, 58),
            "A wide traversable neck must stop the anchor where its lobe narrows, before reaching the neck's centre.");
        var uprightArea = new Drawing.Rectangle(0, 0, 120, 240);
        var uprightMask = new bool[120 * 240];
        for (int y = 0; y < 240; y++) for (int x = 0; x < 120; x++) uprightMask[y * 120 + x] = neckMask[x * 240 + y];
        var upright = new SourceCoverPlan(SourceCoverClass.Plain, uprightArea, uprightArea, uprightArea, uprightMask,
            new byte[uprightMask.Length * 4], uprightMask.Count(covered => covered));
        Require(SubtitleOverlay.ContourAnchor(new[] { upright }, uprightArea, uprightArea, new Drawing.Point(58, 60), _ => { }, default)
                == new Drawing.Point(58, 79), "The same narrowing rule must protect a vertical balloon neck.");
        const string compound = "พระมหากษัตริย์";
        var relaxed = SubtitleOverlay.ThaiWords(compound, allowCompoundBreaks: true);
        Require(string.Concat(relaxed) == compound && relaxed.Length > 1
            && Enumerable.Range(0, relaxed.Length - 1).Any(at => SubtitleLayout.BreakPenalty(relaxed, at) >= .5),
            "A narrow balloon can expose penalised dictionary breaks without changing its Thai compound.");
        Require(SubtitleOverlay.ThaiWords(compound, new[] { compound }, allowCompoundBreaks: true).SequenceEqual(new[] { compound }),
            "Emergency compound breaks must preserve protected target units.");
    }

    private static void CheckPendingNeighbourCover()
    {
        const int width = 240, height = 240;
        var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        void Ink(int left, int top, int right, int bottom)
        {
            for (int y = top; y < bottom; y++) for (int x = left; x < right; x++)
            { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
        }
        Ink(84, 90, 92, 160);
        Ink(133, 110, 140, 130);
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        frame.Freeze();
        var overlay = new SubtitleOverlay();
        try
        {
            var regions = new[] {
                new TextRegion("ready", new Drawing.Rectangle(70, 70, 80, 100),
                    TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
                    MembershipConfidence: PassageMembershipConfidence.Confirmed, SourceEvidenceBounds: new Drawing.Rectangle(60, 60, 110, 130)),
                new TextRegion("pending", new Drawing.Rectangle(130, 100, 20, 40),
                    TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
                    MembershipConfidence: PassageMembershipConfidence.Confirmed) };
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), regions,
                new[] { "Ready", "" }, SubtitleStyle.Overwrite, 6, frame, allowMissingTranslations: true);
            var covers = ((Canvas)overlay.Content).Children.OfType<Border>().Where(border => border.Child is null).ToArray();
            Require(covers.Length == 1 && Equals(covers[0].Tag, 0),
                $"Only the translated source has a painted cover: covers={covers.Length}, outcomes={string.Join(';', overlay.Outcomes)}.");
            var cover = covers[0];
            var dpi = VisualTreeHelper.GetDpi(overlay);
            var desktop = System.Windows.Forms.SystemInformation.VirtualScreen;
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen()) context.DrawRectangle(cover.Background, null,
                new Rect(Canvas.GetLeft(cover) * dpi.DpiScaleX + desktop.Left, Canvas.GetTop(cover) * dpi.DpiScaleY + desktop.Top,
                    cover.Width * dpi.DpiScaleX, cover.Height * dpi.DpiScaleY));
            var painted = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            painted.Render(drawing);
            var result = new byte[pixels.Length]; painted.CopyPixels(result, width * 4, 0);
            Require(result[(115 * width + 135) * 4 + 3] == 0 && result[(94 * width + 86) * 4 + 3] == 255,
                "The ready cover must erase its own glyph and leave the overlapping pending neighbour's glyph uncovered.");
            regions[0] = regions[0] with { Cover = RegionCover.Single(new CoverPart(new(0, 0, 80, 100), new(0, 0, 80, 100), new PatchState.Pending())) };
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), regions, new[] { "Ready", "" },
                SubtitleStyle.Overwrite, 6, frame, allowMissingTranslations: true);
            Require(((Canvas)overlay.Content).Children.OfType<Border>().Count(border => border.Child is null) == 0,
                "An incomplete assessed cover cannot replace clipped lettering with a paper mask over a pending neighbour.");
            // Translations arrive one by one: a page with one still pending shows the caption it has, in either caption style.
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), regions, new[] { "Ready", "" },
                SubtitleStyle.Overlay, 6, frame, allowMissingTranslations: true);
            var beside = ((Canvas)overlay.Content).Children.OfType<Border>().Select(border => border.Child).OfType<TextBlock>().Select(text => text.Text).ToArray();
            Require(beside.SequenceEqual(new[] { "Ready" }),
                $"Beside the text, a page with one translation pending shows the one ready caption: {string.Join(" | ", beside)}.");
        }
        finally { overlay.Close(); }
        Require(SubtitleLayout.Excluding(new Drawing.Rectangle(130, 100, 20, 40), new Drawing.Rectangle(64, 64, 92, 112)).Length == 0,
            "Placement obstacles still exclude the caption's own footprint, independently of cover safety.");
    }

    // The box of a small mark that stays is often a pixel or two short of its ink; the balloon's cover must not take the rest.
    private static void CheckKeptMark()
    {
        Drawing.Rectangle mark = new(100, 100, 6, 12), near = new(110, 100, 40, 80);
        Require(CoverPolicy.Kept(mark, near) == Drawing.Rectangle.FromLTRB(94, 94, 108, 118)
            && CoverPolicy.Kept(mark, new(100, 114, 40, 80)) == Drawing.Rectangle.FromLTRB(94, 94, 112, 113)
            && CoverPolicy.Kept(mark, new(104, 104, 40, 80)) == mark && CoverPolicy.Kept(default, near) == default(Drawing.Rectangle),
            "A kept mark is left a rim up to the middle of the gap, none where the boxes overlap.");
        const int width = 300, height = 300;
        var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        void Ink(Drawing.Rectangle area)
        {
            for (int y = area.Top; y < area.Bottom; y++) for (int x = area.Left; x < area.Right; x++)
            { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
        }
        for (int i = 0; i < 720; i++)
        {
            double turn = i * Math.PI / 360;
            Ink(new((int)(150 + 118 * Math.Cos(turn)), (int)(150 + 128 * Math.Sin(turn)), 3, 3));
        }
        // Strokes, not blocks: a solid piece counts as artwork.
        for (int y = 116; y < 230; y += 30)
        { Ink(new(140, y, 20, 3)); Ink(new(140, y + 8, 20, 3)); Ink(new(140, y + 17, 20, 3)); Ink(new(148, y, 4, 20)); }
        var ink = new Drawing.Rectangle(146, 62, 9, 14);
        Ink(new(146, 62, 9, 2)); Ink(new(153, 62, 2, 7)); Ink(new(149, 67, 6, 2)); Ink(new(149, 67, 2, 4)); Ink(new(149, 73, 2, 3));
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4); frame.Freeze();
        TextRegion Region(string text, Drawing.Rectangle bounds) => new(text, bounds, TextCompleteness: SourceCompleteness.Complete,
            MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed);
        var regions = TextRegion.ClassifySourceText(new[] { Region("本当なの", new(136, 112, 28, 118)), Region("?", new(148, 64, 6, 11)) }, "ja").ToArray();
        Require(regions[1].KeepOriginal && !regions[0].KeepOriginal, "The mark beside the sentence stays as it is.");
        var overlay = new SubtitleOverlay();
        try
        {
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), regions, new[] { "จริงเหรอ", "" }, SubtitleStyle.Overwrite, 6, frame,
                japaneseToThai: true, allowMissingTranslations: true);
            var covers = ((Canvas)overlay.Content).Children.OfType<Border>().Where(border => border.Child is null).ToArray();
            var dpi = VisualTreeHelper.GetDpi(overlay);
            var desktop = System.Windows.Forms.SystemInformation.VirtualScreen;
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen())
                foreach (var cover in covers) context.DrawRectangle(cover.Background, null,
                    new Rect(Canvas.GetLeft(cover) * dpi.DpiScaleX + desktop.Left, Canvas.GetTop(cover) * dpi.DpiScaleY + desktop.Top,
                        cover.Width * dpi.DpiScaleX, cover.Height * dpi.DpiScaleY));
            var painted = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); painted.Render(drawing);
            var result = new byte[pixels.Length]; painted.CopyPixels(result, width * 4, 0);
            int taken = 0;
            for (int y = ink.Top; y < ink.Bottom; y++) for (int x = ink.Left; x < ink.Right; x++) if (result[(y * width + x) * 4 + 3] != 0) taken++;
            Require(covers.Length == 1 && result[(126 * width + 150) * 4 + 3] == 255, $"The balloon's cover takes the sentence: covers={covers.Length}.");
            Require(taken == 0, $"The balloon's cover took {taken} pixels of the mark that stays.");
        }
        finally { overlay.Close(); }
    }

    private static void CheckOverlappingBadge()
    {
        var source = new Drawing.Rectangle(1727, 1772, 575, 72);
        var ownMask = Drawing.Rectangle.Inflate(source, 9, 9);
        var neighbor = new Drawing.Rectangle(2221, 1838, 89, 24);
        Require(!SubtitleLayout.Excluding(neighbor, ownMask).Any(source.IntersectsWith),
            "The overlapping source demonstrates the clipped-obstacle collision.");
        Require(SubtitleLayout.PlacementObstacles(neighbor, ownMask, true).Any(source.IntersectsWith)
            && !SubtitleLayout.PlacementObstacles(neighbor, ownMask, false).Any(source.IntersectsWith),
            "A possible badge reserves its actual source corner; a pending neighbor has no badge.");
    }

    // A block boxed in on every side. Its long word is wider than its column until a compound breaks into its parts, and a
    // neighbour's lettering that runs into one side of its box keeps that strip.
    private static void CheckNarrowBlock(int columnWidth, Drawing.Rectangle beside, string value)
    {
        const int width = 900, height = 420;
        using var bitmap = new Drawing.Bitmap(width, height);
        using (var g = Drawing.Graphics.FromImage(bitmap)) g.Clear(Drawing.Color.White);
        using var png = new MemoryStream(); bitmap.Save(png, Drawing.Imaging.ImageFormat.Png); png.Position = 0;
        var frame = BitmapFrame.Create(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad); frame.Freeze();
        var sources = new[] { new Drawing.Rectangle(300, 100, columnWidth, 220), beside, new Drawing.Rectangle(200, 100, 100, 220),
            new Drawing.Rectangle(200, 30, 300, 66), new Drawing.Rectangle(200, 328, 300, 60) };
        var regions = sources.Select(source => new TextRegion("本文本文", source, TextCompleteness: SourceCompleteness.Complete,
            MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
            MembershipConfidence: PassageMembershipConfidence.Confirmed)).ToArray();
        var overlay = new SubtitleOverlay();
        try
        {
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), regions,
                sources.Select((_, at) => at == 0 ? value : "เมือง").ToArray(), SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var label = ((Canvas)overlay.Content).Children.OfType<Border>()
                .SingleOrDefault(border => border.Child is TextBlock && Equals(border.Tag, 0));
            Require(overlay.Outcomes[0].Placement == "local" && label is not null,
                $"A boxed-in column of {columnWidth} pixels keeps its Thai in place.");
            var dpi = VisualTreeHelper.GetDpi(overlay);
            int right = (int)Math.Round((Canvas.GetLeft(label!) + label!.Width) * dpi.DpiScaleX)
                + System.Windows.Forms.SystemInformation.VirtualScreen.Left;
            Require(right <= beside.Left + 1, $"The caption stops where the neighbour's lettering begins: {right} > {beside.Left}.");
        }
        finally { overlay.Close(); }
    }

    private static void CheckPassageClearance()
    {
        var area = new Drawing.Rectangle(0, 0, 100, 100);
        var mask = new bool[100 * 100];
        for (int y = 10; y < 90; y++) for (int x = 10; x < 90; x++) mask[y * 100 + x] = true;
        var plan = new SourceCoverPlan(SourceCoverClass.Plain, area, area, area, mask, new byte[40000], 6400);
        var budgetType = typeof(SubtitleOverlay).GetNestedType("RenderWorkBudget", System.Reflection.BindingFlags.NonPublic)!;
        var budget = Activator.CreateInstance(budgetType, new object[] { 10000L, 1 })!;
        var fit = typeof(SubtitleOverlay).GetMethod("LinesFitCover", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var text = new TextBlock { Text = "ink", FontSize = 16, Foreground = Brushes.Black };
        bool Fits(Drawing.Rectangle bounds, int clearance) => (bool)fit.Invoke(null, new object?[] {
            text, bounds, area, plan, Array.Empty<SourceCoverPlan>(), 1d, 1d, 0d, budget,
            default(System.Threading.CancellationToken), null, 10d,
            new System.Collections.Generic.Dictionary<string, double> { ["ink"] = 20 }, clearance })!;
        Require(Fits(new Drawing.Rectangle(12, 20, 22, 10), 0)
            && !Fits(new Drawing.Rectangle(12, 20, 22, 10), 3)
            && Fits(new Drawing.Rectangle(13, 20, 22, 10), 3),
            "A moved passage line needs three pixels of horizontal clearance, not merely covered ink.");
        Require(!Fits(new Drawing.Rectangle(20, 12, 22, 10), 3)
            && Fits(new Drawing.Rectangle(20, 13, 22, 10), 3),
            "The passage clearance also protects the outline above the moved line.");
    }

    private static void CheckContainerPatch(CaptionStyleProfile automatic)
    {
        const int width = 480, height = 380;
        using var bitmap = new Drawing.Bitmap(width, height);
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            g.Clear(Drawing.Color.Gray);
            var points = Enumerable.Range(0, 24).Select(i => {
                double angle = i * Math.PI / 12, radius = i % 2 == 0 ? 155 : 125;
                return new Drawing.PointF((float)(240 + Math.Cos(angle) * radius), (float)(190 + Math.Sin(angle) * radius));
            }).ToArray();
            g.FillPolygon(Drawing.Brushes.White, points);
            using var pen = new Drawing.Pen(Drawing.Color.Black, 3);
            g.DrawPolygon(pen, points);
            for (int y = 110; y < 260; y += 30) g.FillRectangle(Drawing.Brushes.Black, 226, y, 28, 12);
        }
        using var png = new MemoryStream(); bitmap.Save(png, Drawing.Imaging.ImageFormat.Png); png.Position = 0;
        var frame = BitmapFrame.Create(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad); frame.Freeze();
        var core = new Drawing.Rectangle(220, 100, 40, 170);
        var region = new TextRegion("source", core, TextCompleteness: SourceCompleteness.Complete,
            MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)
            { Cover = RegionCover.Single(new CoverPart(new(0, 0, 40, 170),
            new(-8, -8, 56, 186), new PatchState.Delivered("unavailable"))) };
        var overlay = new SubtitleOverlay();
        try
        {
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), new[] { region }, new[] { "ข้อความ" },
                SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true, captionStyle: automatic);
            Require(overlay.Outcomes.Single() is { CoverKind: "erased", CoverReason: "container" },
                $"A closed spiky container wins over an assessed art patch: {overlay.Outcomes.Single()}.");
            var cover = ((Canvas)overlay.Content).Children.OfType<Border>().Single(b => Equals(b.Tag, 0) && b.Child is null);
            Require(cover.Background is ImageBrush, "The closed interior must retain its masked paper cover.");
        }
        finally { overlay.Close(); }
    }

    private static void CheckContainerFringe()
    {
        const int width = 240, height = 240;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            byte shade = x is >= 49 and <= 191 && y is >= 49 and <= 191 ? (byte)0 : (byte)128;
            if (x is >= 51 and < 190 && y is >= 51 and < 190) shade = 255;
            if (x is >= 100 and < 128 && y is >= 65 and < 175 && (y - 65) % 30 < 12) shade = 0;
            int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = shade; pixels[at + 3] = 255;
        }
        var source = new Drawing.Rectangle(96, 50, 36, 130);
        var cover = SourceCover.TryCreateBubble(pixels, width, height, source, new Drawing.Rectangle(0, 0, width, height),
            null, new[] { source }, _ => true, default);
        Require(cover is not null && cover.Covers(110, 70) && !cover.Covers(110, 50),
            "One pixel of OCR outline fringe must not reject the closed interior or paint its border.");
    }

    private static void CheckColoredFrame()
    {
        const int width = 240, height = 240;
        var pixels = new byte[width * height * 4];
        void Paint(int x, int y, byte r, byte g, byte b)
        { int at = (y * width + x) * 4; pixels[at] = b; pixels[at + 1] = g; pixels[at + 2] = r; pixels[at + 3] = 255; }
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            if (x is >= 54 and < 186 && y is >= 54 and < 186) Paint(x, y, 230, 135, 127);
            else if (x is >= 44 and < 196 && y is >= 44 and < 196) Paint(x, y, 220, 84, 72);
            else Paint(x, y, 255, 255, 255);
        }
        for (int row = 0; row < 2; row++) for (int col = 0; col < 3; col++)
            for (int y = 0; y < 46; y++) for (int x = 0; x < 36; x++)
                if (x < 12 || x >= 24 || y is >= 16 and < 30) Paint(60 + col * 40 + x, 62 + row * 60 + y, 255, 255, 255);
        Paint(120, 180, 255, 255, 255);
        var source = new Drawing.Rectangle(50, 58, 140, 120);
        var cover = SourceCover.TryCreateBubble(pixels, width, height, source, new Drawing.Rectangle(0, 0, width, height),
            null, new[] { source }, _ => true, default);
        Require(cover is not null && cover.ContainsLettering(pixels, width, source, _ => { }, default)
            && cover.Covers(65, 70) && !cover.Covers(50, 70),
            "Dense light lettering in a colored frame must use its interior fill, preserving the frame.");
        var rebuilt = cover!.Apply(pixels, width, height, width * 4);
        Require(rebuilt[(70 * width + 65) * 4 + 2] == 230 && rebuilt[(70 * width + 50) * 4 + 2] == 220,
            "The frame and its differently colored paper must not be replaced with white.");
    }
}
