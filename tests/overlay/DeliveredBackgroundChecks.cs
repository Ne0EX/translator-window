using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    // The box and its lettering mask are page coordinates, the source rectangle is not: here the page lies its own size away from the desktop's corner.
    private static void CheckClippedLetteringCover()
    {
        const int width = 220, height = 220;
        var page = new Drawing.Rectangle(0, 0, width, height);
        var text = new Drawing.Rectangle(70, 55, 60, 95);
        var capture = page; capture.Offset(300, 240);
        var source = text; source.Offset(capture.Location);
        var bytes = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        void Paint(int left, int top, int w, int h, byte shade)
        {
            for (int y = top; y < top + h; y++) for (int x = left; x < left + w; x++)
                for (int c = 0; c < 3; c++) bytes[(y * width + x) * 4 + c] = shade;
        }
        Paint(0, 0, width, height, 0); Paint(20, 20, 180, 180, 255);
        foreach (int y in new[] { 60, 85, 110 }) { Paint(80, y, 3, 16, 0); Paint(80, y + 5, 16, 3, 0); }
        Paint(131, 88, 5, 3, 0);
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bytes, width * 4);
        frame.Freeze();
        var region = new TextRegion("ordinary", text);
        foreach (var candidate in new[] { region, region with { StyleSupport = new OwnershipMask(page, Enumerable.Repeat((byte)1, width * height).ToArray()) } })
        {
            var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
            try
            {
                var cover = (System.Runtime.CompilerServices.ITuple?)typeof(SubtitleOverlay).GetMethod("SourceCoverForFrame", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(overlay, new object?[] { candidate, source, Drawing.Rectangle.Inflate(source, 5, 5), capture, bytes, frame, new[] { source },
                        new DisplayLettering?[1], new DisplayLettering?[1],
                        Activator.CreateInstance(typeof(SubtitleOverlay).GetNestedType("RenderWorkBudget", BindingFlags.NonPublic)!,
                            new object[] { (long)width * height, 1 }), default(System.Threading.CancellationToken), null, null, null, null });
                Require(cover?[4] is SourceCoverPlan plan && plan.Covers(81, 90) && plan.Covers(133, 89) == candidate.StyleSupport is not null,
                    "The balloon cover takes a stroke just outside its box exactly when the lettering mask has it, wherever the page lies.");
            }
            finally { overlay.Close(); }
        }
    }

    private static void CheckDeliveredBackground()
    {
        CheckClippedLetteringCover();
        const int width = 240, height = 240;
        var source = new Drawing.Rectangle(90, 75, 50, 90);
        var capture = new Drawing.Rectangle(0, 0, width, height);
        foreach (var scenario in new[] { "colored", "crossing-art", "white", "closed-colored", "closed-white", "missing", "stale", "partial", "multipart", "neighbor", "fringe-neighbor", "capture-offset" })
        {
            bool reconstructed = scenario is "colored" or "crossing-art" or "fringe-neighbor" or "capture-offset";
            var origin = scenario == "capture-offset" ? new Drawing.Point(37, 29) : Drawing.Point.Empty;
            var desktopCapture = capture; desktopCapture.Offset(origin);
            var desktopSource = source; desktopSource.Offset(origin);
            var patchBounds = reconstructed ? new Drawing.Rectangle(70, 55, 90, 130) : capture;
            bool white = scenario.Contains("white"), closed = scenario.StartsWith("closed");
            using var page = new Drawing.Bitmap(width, height, Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Drawing.Graphics.FromImage(page))
            {
                g.Clear(white ? Drawing.Color.White : Drawing.Color.FromArgb(176, 32, 81));
                if (scenario == "colored") g.FillRectangle(Drawing.Brushes.White, 0, 0, width, 32);
                if (closed) g.DrawRectangle(Drawing.Pens.Black, 65, 50, 100, 140);
                if (scenario == "crossing-art")
                {
                    using var line = new Drawing.SolidBrush(Drawing.Color.FromArgb(170, 28, 77));
                    g.FillRectangle(line, 0, 124, width, 2);
                }
                using var ink = new Drawing.SolidBrush(white ? Drawing.Color.Black : Drawing.Color.White);
                using var fringe = new Drawing.SolidBrush(Drawing.Color.FromArgb(196, 52, 101));
                for (int y = 80; y < 160; y += 20)
                {
                    if (reconstructed) g.FillRectangle(fringe, 103, y - 3, 20, 16);
                    g.FillRectangle(ink, 105, y, 16, 10);
                }
                if (reconstructed) g.FillRectangle(fringe, 79, 69, 3, 3);
                if (scenario == "fringe-neighbor") g.FillRectangle(Drawing.Brushes.Black, 75, 100, 6, 12);
                if (scenario == "neighbor") g.FillRectangle(Drawing.Brushes.Black, 138, 85, 5, 60);
            }
            var bytes = new byte[width * height * 4];
            var locked = page.LockBits(capture, Drawing.Imaging.ImageLockMode.ReadOnly, Drawing.Imaging.PixelFormat.Format32bppArgb);
            try { System.Runtime.InteropServices.Marshal.Copy(locked.Scan0, bytes, 0, bytes.Length); }
            finally { page.UnlockBits(locked); }
            using var art = new Drawing.Bitmap(patchBounds.Width, patchBounds.Height, Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Drawing.Graphics.FromImage(art))
            {
                g.Clear(Drawing.Color.FromArgb(120, 55, 100));
            }
            if (reconstructed)
                for (int y = 0; y < art.Height; y++) for (int x = 0; x < art.Width; x++)
                    art.SetPixel(x, y, Drawing.Color.FromArgb(120, y + patchBounds.Y, x + patchBounds.X));
            if (scenario == "crossing-art")
                using (var g = Drawing.Graphics.FromImage(art))
                using (var line = new Drawing.SolidBrush(Drawing.Color.FromArgb(170, 28, 77)))
                    g.FillRectangle(line, 0, 124 - patchBounds.Y, art.Width, 2);
            using var png = new MemoryStream();
            art.Save(png, Drawing.Imaging.ImageFormat.Png);
            using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { x = patchBounds.X, y = patchBounds.Y, png = Convert.ToBase64String(png.ToArray()) }));
            InpaintedArt.Clear();
            var accepted = InpaintedArt.Accept(page, source, payload.RootElement);
            Require(accepted is PatchState.Delivered, "Synthetic clean patch must pass production acceptance.");
            if (scenario == "stale") bytes[0] ^= 1;
            var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bytes, width * 4);
            frame.Freeze();
            var whole = new Drawing.Rectangle(0, 0, source.Width, source.Height);
            var part = new CoverPart(whole, whole, accepted);
            var sources = scenario == "neighbor" ? new[] { source, new Drawing.Rectangle(138, 85, 5, 60) }
                : scenario == "fringe-neighbor" ? new[] { source, new Drawing.Rectangle(75, 100, 6, 12) } : new[] { source };
            sources = sources.Select(area => { area.Offset(origin); return area; }).ToArray();

            (Brush Patch, Drawing.Rectangle Bounds, Brush Caption, Color Background, SourceCoverPlan? Plan, bool Complete, ResolvedCover Resolved, Drawing.Rectangle PaintBounds, bool ClosedContainer) Cover(RegionCover cover)
            {
                var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
                try
                {
                    var region = new TextRegion("ordinary", source) { Cover = cover };
                    InpaintedArt.Prepare(frame, new[] { region }, default);
                    var mask = desktopSource; mask.Inflate(5, 5);
                    var method = typeof(SubtitleOverlay).GetMethod("SourceCoverForFrame", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    var result = method.Invoke(overlay, new object?[] { region, desktopSource, mask, desktopCapture, bytes, frame, sources,
                        new DisplayLettering?[sources.Length], new DisplayLettering?[sources.Length],
                        Activator.CreateInstance(typeof(SubtitleOverlay).GetNestedType("RenderWorkBudget", BindingFlags.NonPublic)!,
                            new object[] { (long)width * height, sources.Length }), default(System.Threading.CancellationToken), null, null, null, null });
                    Require(result is not null, "The synthetic ordinary source must produce a cover: " + scenario);
                    return ((Brush, Drawing.Rectangle, Brush, Color, SourceCoverPlan?, bool, ResolvedCover, Drawing.Rectangle, bool))result!;
                }
                finally { overlay.Close(); }
            }
            var candidatePart = scenario == "missing" ? part with { Patch = new PatchState.Delivered("absent") } : part;
            var candidateCover = scenario == "partial"
                ? new RegionCover(new[] { part, part with { Patch = new PatchState.Pending() } })
                : RegionCover.Single(candidatePart);
            if (scenario == "multipart")
            {
                var deliveredParts = new CoverPart[2];
                for (int index = 0; index < 2; index++)
                {
                    var core = new Drawing.Rectangle(0, index * 45, 50, 45);
                    var absolute = core; absolute.Offset(source.Location);
                    using var siblingProtected = new Drawing.Bitmap(page);
                    using (var g = Drawing.Graphics.FromImage(siblingProtected))
                    using (var fill = new Drawing.SolidBrush(Drawing.Color.FromArgb(120, 55, 100)))
                        g.FillRectangle(fill, absolute);
                    using var encoded = new MemoryStream();
                    siblingProtected.Save(encoded, Drawing.Imaging.ImageFormat.Png);
                    using var body = JsonDocument.Parse(JsonSerializer.Serialize(new { x = 0, y = 0, png = Convert.ToBase64String(encoded.ToArray()) }));
                    var rebuilt = InpaintedArt.Accept(page, absolute, body.RootElement);
                    Require(rebuilt is PatchState.Delivered, "Each sibling-protected patch must be accepted.");
                    deliveredParts[index] = new CoverPart(core, core, rebuilt);
                }
                candidateCover = new RegionCover(deliveredParts);
            }
            var fallback = Cover(new RegionCover(candidateCover.Parts.Select(value => value with {
                Patch = new PatchState.Missing(PatchFailure.Disabled) }).ToArray()));
            var candidate = Cover(candidateCover);
            byte[] Raster(Brush brush, Drawing.Rectangle bounds)
            {
                bounds.Offset(-origin.X, -origin.Y);
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen()) dc.DrawRectangle(brush, null, new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height));
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var result = new byte[width * height * 4]; bitmap.CopyPixels(result, width * 4, 0); return result;
            }
            var before = Raster(fallback.Patch, fallback.PaintBounds);
            var after = Raster(candidate.Patch, candidate.PaintBounds);
            if (scenario == "neighbor")
                Require(candidate.Plan is null && fallback.Plan is null, "A neighbor cutting the core must retain the existing no-plan fallback.");
            else Require(candidate.Bounds == fallback.Bounds && candidate.Background == fallback.Background
                && candidate.Complete == fallback.Complete && candidate.Plan?.FootprintBounds == fallback.Plan?.FootprintBounds,
                "Background selection must preserve geometry and calibration: " + scenario);
            if (reconstructed)
            {
                Require(candidate.Resolved is ResolvedCover.Inpainted && !after.SequenceEqual(before),
                    "Delivered clean colored ground must replace the sampled erasure in production rendering.");
                int at = (85 * width + 110) * 4;
                Require(after[at] == 110 && after[at + 1] == 85 && after[at + 2] == 120 && after[at + 3] == 255,
                    "The rendered lettering pixel must equal the accepted clean background, not the source or sampled fill.");
                // The sampled mask now reaches the faint fringe itself; the accepted background must still replace it below.
                Require(fallback.Plan is not null && fallback.Bounds.Contains(110 + origin.X, 92 + origin.Y),
                    "The faint glyph fringe must fall inside the cover bounds.");
                at = (92 * width + 110) * 4;
                Require(after[at] == 110 && after[at + 1] == 92 && after[at + 2] == 120 && after[at + 3] == 255,
                    "Accepted background must replace the faint glyph fringe.");
                if (scenario == "crossing-art")
                {
                    at = (124 * width + 110) * 4;
                    Require(after[at] == 77 && after[at + 1] == 28 && after[at + 2] == 170 && after[at + 3] == 255,
                        "The accepted crossing artwork must survive at a pixel formerly occupied by lettering.");
                }
                Require(Enumerable.Range(0, width * height).Any(i => before[i * 4 + 3] == 0 && after[i * 4 + 3] == 255),
                    "Delivered background must cover sparse sampled-mask gaps inside the existing bounds.");
                var expectedPaint = patchBounds; expectedPaint.Offset(origin);
                Require(candidate.PaintBounds == expectedPaint && !candidate.Bounds.Contains(80 + origin.X, 70 + origin.Y),
                    "The bounded accepted patch must extend paint without expanding caption placement.");
                at = (70 * width + 80) * 4;
                Require(after[at] == 80 && after[at + 1] == 70 && after[at + 2] == 120 && after[at + 3] == 255,
                    "Reconstructed fringe outside the old bounds must retain its exact coordinates and color.");
                for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
                {
                    bool protectedNeighbor = scenario == "fringe-neighbor" && new Drawing.Rectangle(75, 100, 6, 12).Contains(x, y);
                    if (!patchBounds.Contains(x, y) || protectedNeighbor)
                        Require(after[(y * width + x) * 4 + 3] == 0, "Reconstruction must preserve the safe extent and neighboring lettering.");
                }
                if (scenario == "fringe-neighbor")
                {
                    at = (105 * width + 82) * 4;
                    Require(after[at] == 82 && after[at + 1] == 105 && after[at + 2] == 120 && after[at + 3] == 255,
                        "Safe pieces beside a clipped neighbor must retain the delivered patch coordinates.");
                }
            }
            else if (scenario == "neighbor")
            {
                for (int y = 85; y < 145; y++) for (int x = 138; x < 143; x++)
                    Require(after[(y * width + x) * 4 + 3] == 0, "Neighboring source lettering must remain uncovered.");
            }
            else Require(after.SequenceEqual(before), "Unqualified delivery must preserve the original rendered background: " + scenario);
            if (scenario == "colored")
            {
                var captionSource = new Drawing.Rectangle(80, 65, 70, 110);
                using var captionPage = new Drawing.Bitmap(page);
                using (var g = Drawing.Graphics.FromImage(captionPage))
                using (var ground = new Drawing.SolidBrush(Drawing.Color.FromArgb(230, 180, 200)))
                {
                    g.FillRectangle(ground, 0, 32, width, height - 32);
                    for (int y = 80; y < 160; y += 20) g.FillRectangle(Drawing.Brushes.Black, 105, y, 16, 10);
                }
                using var captionPng = new MemoryStream();
                captionPage.Save(captionPng, Drawing.Imaging.ImageFormat.Png);
                captionPng.Position = 0;
                var captionFrame = BitmapFrame.Create(captionPng, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                captionFrame.Freeze();
                var captionCore = new Drawing.Rectangle(0, 0, captionSource.Width, captionSource.Height);
                var captionPart = new CoverPart(captionCore, captionCore, InpaintedArt.Accept(captionPage, captionSource, payload.RootElement));
                (Rect Bounds, string Text, double Size, string Typeface, FontWeight Weight) RenderCaption(RegionCover cover)
                {
                    bool selectedBox = false;
                    var layer = new SubtitleOverlay { Opacity = 0, ShowActivated = false,
                        PlacementTrace = value => selectedBox |= value.Contains("wider selected") };
                    try
                    {
                        new System.Windows.Interop.WindowInteropHelper(layer).EnsureHandle();
                        InpaintedArt.Prepare(captionFrame, new[] { new TextRegion("heading", captionSource) { Cover = cover } }, default);
                        layer.RenderPrepared(capture, new[] { new TextRegion("\u7b2c1\u8a71", captionSource,
                            TextCompleteness: SourceCompleteness.Complete,
                            MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
                            MembershipConfidence: PassageMembershipConfidence.Confirmed) { Cover = cover } },
                            new[] { "ตอนที่ 1" }, SubtitleStyle.Overwrite, new SourceStyleEvidence?[] { null }, frame: captionFrame, japaneseToThai: true,
                            captionStyle: CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto)), schedulePreparation: false);
                        Require(selectedBox, "The chapter heading must select the Box layout route.");
                        var emittedCover = ((Canvas)layer.Content).Children.OfType<Border>()
                            .Single(value => value.Child is null && value.Tag is int index && index == 0);
                        var scale = PresentationSource.FromVisual(layer)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
                        var painted = new Rect(Canvas.GetLeft(emittedCover) / scale.M11, Canvas.GetTop(emittedCover) / scale.M22,
                            emittedCover.Width / scale.M11, emittedCover.Height / scale.M22);
                        Require(painted.Contains(new Rect(captionSource.X, captionSource.Y, captionSource.Width, captionSource.Height))
                            == (cover.Parts[0].Patch is PatchState.Delivered),
                            "Only delivered paint must contain the entire caption source rectangle.");
                        var caption = ((Canvas)layer.Content).Children.OfType<Border>()
                            .Single(value => value.Child is TextBlock && value.Tag is int index && index == 0);
                        var text = (TextBlock)caption.Child;
                        Require(new string(text.Text.Where(character => !char.IsWhiteSpace(character) && character != '\u200b').ToArray()) == "ตอนที่1",
                            "The caption must retain the supplied translation.");
                        return (new Rect(Canvas.GetLeft(caption), Canvas.GetTop(caption), caption.Width, caption.Height),
                            text.Text, text.FontSize, text.FontFamily.Source, text.FontWeight);
                    }
                    finally { layer.Close(); }
                }
                Require(!candidate.Bounds.Contains(source) && candidate.PaintBounds.Contains(source),
                    "The Box control must distinguish placement containment from full delivered paint containment.");
                Require(captionPart.Patch is PatchState.Delivered, "The caption patch must pass production acceptance.");
                var sampledCaption = RenderCaption(RegionCover.Single(captionPart with { Patch = new PatchState.Missing(PatchFailure.Disabled) }));
                var deliveredCaption = RenderCaption(RegionCover.Single(captionPart));
                Require(deliveredCaption == sampledCaption,
                    "Expanding background paint beyond the sampled footprint must preserve emitted caption bounds, lines and font.");
                var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
                try
                {
                    new System.Windows.Interop.WindowInteropHelper(overlay).EnsureHandle();
                    overlay.RenderPrepared(capture, new[] { new TextRegion("ordinary", source,
                        TextCompleteness: SourceCompleteness.Complete,
                        MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
                        MembershipConfidence: PassageMembershipConfidence.Confirmed) { Cover = candidateCover } },
                        new[] { "text" }, SubtitleStyle.Overwrite, new SourceStyleEvidence?[] { null }, frame: frame,
                        schedulePreparation: false);
                    var border = ((Canvas)overlay.Content).Children.OfType<Border>()
                        .Single(value => value.Child is null && value.Tag is int index && index == 0);
                    var transform = PresentationSource.FromVisual(overlay)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
                    var desktop = System.Windows.Forms.SystemInformation.VirtualScreen;
                    var actual = new Drawing.Rectangle(
                        (int)Math.Round(Canvas.GetLeft(border) / transform.M11) + desktop.X,
                        (int)Math.Round(Canvas.GetTop(border) / transform.M22) + desktop.Y,
                        (int)Math.Round(border.Width / transform.M11), (int)Math.Round(border.Height / transform.M22));
                    Require(actual == patchBounds, "Final cover emission and plain-cover trimming must retain the accepted paint extent.");
                    var rendered = Raster(border.Background, actual);
                    int at = (70 * width + 80) * 4;
                    Require(rendered[at] == 80 && rendered[at + 1] == 70 && rendered[at + 2] == 120 && rendered[at + 3] == 255,
                        "The final emitted cover must preserve the reconstructed fringe beyond the sampled plan.");
                }
                finally { overlay.Close(); }
            }
        }
        InpaintedArt.Clear();
        Console.WriteLine("PASS delivered background pixels and ordinary-cover fallback controls.");
        CheckSiblingPlate();
        CheckRepeatedDraws();
    }

    // sibling-plate: a short lower line in a tall framed plate cannot flood the plate from its own search window.
    private static void CheckSiblingPlate()
    {
        const int width = 480, height = 720;
        var capture = new Drawing.Rectangle(0, 0, width, height);
        var plate = Drawing.Color.FromArgb(230, 135, 127);
        var title = new Drawing.Rectangle(40, 40, 400, 560);
        foreach (var scenario in new[] { "sibling-plate", "glyph-crosses-frame", "line-first", "line-listed-first", "second-lender" })
        {
            // The line touches the title (as on the banner) and sits 4 px inside the frame, so the eraser refuses it.
            var line = scenario == "glyph-crosses-frame" ? new Drawing.Rectangle(38, 600, 404, 92) : new Drawing.Rectangle(38, 600, 404, 82);
            using var page = new Drawing.Bitmap(width, height, Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Drawing.Graphics.FromImage(page))
            using (var frameBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(220, 84, 72)))
            using (var plateBrush = new Drawing.SolidBrush(plate))
            {
                g.Clear(Drawing.Color.White);
                g.FillRectangle(frameBrush, 20, 20, 440, 680);
                g.FillRectangle(plateBrush, 34, 34, 412, 652);
                for (int y = 80; y < 560; y += 40)
                for (int x = 60; x < 400; x += 60) g.FillRectangle(Drawing.Brushes.White, x, y, 40, 10);
                for (int x = 50; x < 420; x += 30) g.FillRectangle(Drawing.Brushes.Black, x, x % 60 == 50 ? 625 : 650, 20, 6);
                // A glyph stroke running down into the frame joins the frame's outline; its box leaves the plate's bounds.
                if (scenario == "glyph-crosses-frame") g.FillRectangle(Drawing.Brushes.Black, 230, 640, 6, 52);
            }
            var bytes = new byte[width * height * 4];
            var locked = page.LockBits(capture, Drawing.Imaging.ImageLockMode.ReadOnly, Drawing.Imaging.PixelFormat.Format32bppArgb);
            try { System.Runtime.InteropServices.Marshal.Copy(locked.Scan0, bytes, 0, bytes.Length); }
            finally { page.UnlockBits(locked); }
            var patchBounds = Drawing.Rectangle.Inflate(line, 9, 9);
            using var art = new Drawing.Bitmap(patchBounds.Width, patchBounds.Height, Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Drawing.Graphics.FromImage(art)) g.Clear(Drawing.Color.FromArgb(222, 99, 87));
            using var png = new MemoryStream();
            art.Save(png, Drawing.Imaging.ImageFormat.Png);
            using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { x = patchBounds.X, y = patchBounds.Y, png = Convert.ToBase64String(png.ToArray()) }));
            InpaintedArt.Clear();
            var accepted = InpaintedArt.Accept(page, line, payload.RootElement);
            Require(accepted is PatchState.Delivered, "The lower line's model patch must pass production acceptance.");
            var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bytes, width * 4);
            frame.Freeze();
            var whole = new Drawing.Rectangle(0, 0, line.Width, line.Height);
            var titleRegion = new TextRegion("title", title);
            var lineRegion = new TextRegion("line", line) { Cover = RegionCover.Single(new CoverPart(whole, whole, accepted)) };
            var second = new Drawing.Rectangle(2, 2, 10, 10);
            var sources = scenario switch { "line-listed-first" => new[] { line, title }, "second-lender" => new[] { title, second, line }, _ => new[] { title, line } };
            var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
            (Brush Patch, Drawing.Rectangle Bounds, Brush Caption, Color Background, SourceCoverPlan? Plan, bool Complete, ResolvedCover Resolved, Drawing.Rectangle PaintBounds, bool ClosedContainer) lineCover;
            try
            {
                InpaintedArt.Prepare(frame, new[] { titleRegion, lineRegion }, default);
                var budget = Activator.CreateInstance(typeof(SubtitleOverlay).GetNestedType("RenderWorkBudget", BindingFlags.NonPublic)!,
                    new object[] { (long)width * height, sources.Length });
                var method = typeof(SubtitleOverlay).GetMethod("SourceCoverForFrame", BindingFlags.NonPublic | BindingFlags.Instance)!;
                object? Cover(TextRegion region) => method.Invoke(overlay, new object?[] { region, region.Bounds, Drawing.Rectangle.Inflate(region.Bounds, 5, 5),
                    capture, bytes, frame, sources, new DisplayLettering?[sources.Length], new DisplayLettering?[sources.Length],
                    budget, default(System.Threading.CancellationToken), null, null, null, null });
                if (scenario == "line-listed-first")
                {
                    // A later draw makes the covers anew from the kept plans, and by then every plan is known.
                    Cover(lineRegion); Cover(titleRegion);
                    ((System.Collections.IDictionary)typeof(SubtitleOverlay).GetField("sourceCoverCache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(overlay)!).Clear();
                }
                if (scenario.EndsWith("first")) { var first = Cover(lineRegion); Cover(titleRegion); lineCover = ((Brush, Drawing.Rectangle, Brush, Color, SourceCoverPlan?, bool, ResolvedCover, Drawing.Rectangle, bool))first!; }
                else
                {
                    var titleCover = ((Brush, Drawing.Rectangle, Brush, Color, SourceCoverPlan?, bool, ResolvedCover, Drawing.Rectangle, bool))Cover(titleRegion)!;
                    Require(titleCover.Item7 is ResolvedCover.Erased { Source: "container" } && titleCover.Item9,
                        "The title must qualify the framed plate as its closed container: " + titleCover.Item7);
                    if (scenario == "second-lender")
                    {
                        // An earlier draw measured the second lender before the title.
                        var plans = (System.Collections.IDictionary)typeof(SubtitleOverlay).GetField("sourcePlanCache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(overlay)!;
                        object kept = plans.Keys.Cast<object>().Single(), measured = plans[kept]!;
                        var small = ((SourceCoverPlan? Plan, SourceCoverPlan? Footprint))measured;
                        small.Plan = small.Plan!.Within(Drawing.Rectangle.Inflate(line, 1, 1), _ => { }, default);
                        plans.Clear(); plans.Add((second, second), small); plans.Add(kept, measured);
                    }
                    lineCover = ((Brush, Drawing.Rectangle, Brush, Color, SourceCoverPlan?, bool, ResolvedCover, Drawing.Rectangle, bool))Cover(lineRegion)!;
                    Require(lineCover.Resolved is not ResolvedCover.Erased || lineCover.PaintBounds.Bottom >= line.Bottom + 4,
                        "The first sibling of the list lends, not the first that was measured: " + lineCover.PaintBounds);
                }
            }
            finally { overlay.Close(); }
            if (scenario is not ("sibling-plate" or "second-lender"))
            {
                Require(lineCover.Resolved is ResolvedCover.Inpainted && !lineCover.ClosedContainer,
                    "Without a lendable sibling plate the line must keep its model patch: " + scenario + " " + lineCover.Resolved);
                continue;
            }
            Require(lineCover.Resolved is ResolvedCover.Erased { Source: "container" } && lineCover.ClosedContainer && lineCover.Complete,
                "The lower line must borrow the title's qualified plate: " + lineCover.Resolved);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
                dc.DrawRectangle(lineCover.Patch, null, new Rect(lineCover.PaintBounds.X, lineCover.PaintBounds.Y, lineCover.PaintBounds.Width, lineCover.PaintBounds.Height));
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var after = new byte[width * height * 4]; bitmap.CopyPixels(after, width * 4, 0);
            foreach (var (x, y) in new[] { (55, 627), (85, 652), (240, 670), (420, 610) })
            {
                int at = (y * width + x) * 4;
                Require(after[at] == plate.B && after[at + 1] == plate.G && after[at + 2] == plate.R && after[at + 3] == 255,
                    $"The borrowed plate must paint the plate colour over the line at {x},{y}.");
            }
            for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
            {
                bool framePixel = new Drawing.Rectangle(20, 20, 440, 680).Contains(x, y) && !new Drawing.Rectangle(34, 34, 412, 652).Contains(x, y);
                if (framePixel || title.Contains(x, y) || !Drawing.Rectangle.Inflate(line, 16, 16).Contains(x, y))
                    Require(after[(y * width + x) * 4 + 3] == 0, $"The borrowed plate must leave the frame and the title untouched at {x},{y}.");
            }
        }
        InpaintedArt.Clear();
        Console.WriteLine("PASS sibling-plate: a line borrows its first sibling's qualified plate; a frame-crossing, first-processed or first-listed line keeps its model patch.");
    }
}
