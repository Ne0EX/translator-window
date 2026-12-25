using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Tsuzuki.Local;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

internal static partial class Program
{
    // Outlined lettering whose pale halo meets pale art at the box edge: the halo and the glyph it holds are kept as art,
    // so the eraser rebuilds the whole box instead of leaving that glyph beside the Thai.
    private static void CheckErasedHalo()
    {
        const int width = 120, height = 120;
        var page = new byte[width * height * 4];
        void Paint(int left, int top, int right, int bottom, byte shade)
        {
            for (int y = top; y < bottom; y++)
                for (int x = left; x < right; x++) { int at = (y * width + x) * 4; page[at] = page[at + 1] = page[at + 2] = shade; page[at + 3] = 255; }
        }
        Paint(0, 0, width, height, 128);
        Paint(40, 0, 52, 70, 255);
        Paint(43, 50, 49, 70, 20);
        Paint(66, 50, 76, 70, 20);
        var erased = LetteringEraser.Erase(page, width, height, new Drawing.Rectangle(38, 46, 42, 28), System.Threading.CancellationToken.None);
        Require(erased is not null, "Lettering over grey art must be erased.");
        int glyph = ((60 - erased!.Bounds.Top) * erased.Bounds.Width + 46 - erased.Bounds.Left) * 4;
        Require(Math.Abs(erased.Patch[glyph] - 128) < 40, "A glyph joined to art through its halo must not survive the erase.");
        Console.WriteLine("PASS: lettering kept with art at the box edge is rebuilt with the whole box.");

        // Black glyphs ringed in thick white over dark art are mostly lighter than their ring, like a balloon, but they are
        // lettering to erase; a white balloon interior far from its few glyphs is still left alone.
        Paint(0, 0, width, height, 60);
        for (int x = 30; x < 90; x += 20) { Paint(x, 30, x + 16, 90, 255); Paint(x + 5, 35, x + 11, 85, 15); }
        Require(LetteringEraser.Erase(page, width, height, new Drawing.Rectangle(30, 30, 56, 60), System.Threading.CancellationToken.None)
            is not null, "White-outlined lettering over dark art must be erased.");
        Paint(20, 20, 100, 100, 255);
        Paint(55, 55, 60, 65, 15);
        Require(LetteringEraser.Erase(page, width, height, new Drawing.Rectangle(25, 25, 70, 70), System.Threading.CancellationToken.None)
            is null, "A box over a light balloon interior must not rebuild it from the dark ring.");
        Console.WriteLine("PASS: haloed lettering over dark art is erased; a light balloon interior is not.");
        Paint(0, 0, width, height, 255);
        for (int y = 0; y < height; y += 2) Paint(0, y, width, y + 1, 238);
        for (int x = 35; x < 85; x += 20) Paint(x, 45, x + 10, 75, 0);
        Require(LetteringEraser.Erase(page, width, height, new Drawing.Rectangle(30, 40, 60, 40), default)
            is { FlatBackground: false }, "Pale texture must not qualify as flat paper after edge smoothing.");
    }

    private static void CheckCoverPolicy()
    {
        var fallback = (Bounds: new Drawing.Rectangle(100, 100, 40, 120), Complete: true);
        var notNeeded = new PatchState.NotNeeded();
        var pending = new PatchState.Pending();
        var delivered = new PatchState.Delivered("k");
        foreach (var (patch, art, eraser, paperMask, expected) in new (PatchState, bool, EraserVerdict, bool, ResolvedCover)[] {
                     (notNeeded, false, EraserVerdict.Textured, false, new ResolvedCover.Erased("eraser")),
                     (notNeeded, false, EraserVerdict.None, true, new ResolvedCover.Erased("paper-mask")),
                     (notNeeded, false, EraserVerdict.None, false,
                         new ResolvedCover.FallbackSquare(fallback.Bounds, PatchFailure.Rejected, true)),
                     (pending, false, EraserVerdict.Textured, false, new ResolvedCover.Erased("eraser")),
                     (pending, false, EraserVerdict.None, false, new ResolvedCover.None("pending")),
                     (delivered, true, EraserVerdict.Textured, false, new ResolvedCover.Inpainted()),
                     (delivered, true, EraserVerdict.Flat, false, new ResolvedCover.Erased("eraser")),
                     (delivered, false, EraserVerdict.Textured, false,
                         new ResolvedCover.FallbackSquare(new(100, 100, 40, 120), PatchFailure.ArtUnavailable, true)),
                     (delivered, false, EraserVerdict.Flat, false, new ResolvedCover.Erased("eraser")),
                     (new PatchState.Missing(PatchFailure.Disabled), false, EraserVerdict.Textured, true,
                         new ResolvedCover.FallbackSquare(new(100, 100, 40, 120), PatchFailure.Disabled, true)),
                     (new PatchState.Missing(PatchFailure.Disabled), false, EraserVerdict.Flat, false, new ResolvedCover.Erased("eraser")),
                     (new PatchState.Missing(PatchFailure.LoadFailed), false, EraserVerdict.None, false,
                         new ResolvedCover.FallbackSquare(new(100, 100, 40, 120), PatchFailure.LoadFailed, true)) })
        {
            var decided = CoverPolicy.Decide(patch, art, eraser, paperMask, fallback);
            Require(decided == expected, $"Cover for {patch} art={art} eraser={eraser} paperMask={paperMask}: expected {expected}, got {decided}.");
        }
        foreach (var patch in new PatchState[] { pending })
            foreach (var eraser in Enum.GetValues<EraserVerdict>())
                foreach (bool paperMask in new[] { false, true })
                    Require(CoverPolicy.Decide(patch, false, eraser, paperMask, fallback) is not ResolvedCover.FallbackSquare,
                        $"Only a missing patch may fall back to the white square ({patch}, {eraser}).");
        Require(new ResolvedCover.FallbackSquare(Drawing.Rectangle.Empty, PatchFailure.WeightsMissing, true) is { Kind: "fallback-square", Cause: "weights-missing" }
            && new ResolvedCover.None("pending").Kind == "none" && new ResolvedCover.Inpainted().Kind == "inpainted",
            "The cover kind and reason are derived from the decided variant.");
        Require(new ResolvedCover[] { new ResolvedCover.Inpainted(), new ResolvedCover.Inpainted(false) }
                .MaxBy(CoverPolicy.Severity) is ResolvedCover.Inpainted { Complete: false },
            "A complete art part cannot hide another part clipped into its source core.");

        var capture = new Drawing.Rectangle(0, 0, 1000, 800);
        foreach (var (lettering, core, neighbours, bounds, complete) in new (Drawing.Rectangle, Drawing.Rectangle, Drawing.Rectangle[], Drawing.Rectangle, bool)[] {
                     (new(95, 95, 50, 130), new(100, 100, 40, 120), Array.Empty<Drawing.Rectangle>(), new(95, 95, 50, 130), true),
                     (new(-5, 10, 40, 40), new(0, 15, 30, 30), Array.Empty<Drawing.Rectangle>(), new(0, 10, 35, 40), true),
                     (new(95, 95, 50, 130), new(100, 100, 40, 120), new Drawing.Rectangle[] { new(142, 90, 30, 40) }, new(95, 95, 47, 130), true),
                     (new(95, 95, 50, 130), new(100, 100, 40, 120), new Drawing.Rectangle[] { new(135, 90, 30, 40) }, new(95, 95, 40, 130), false) })
        {
            var fitted = CoverPolicy.Fallback(lettering, core, capture, neighbours);
            Require(fitted == (bounds, complete) && !neighbours.Any(fitted.Bounds.IntersectsWith),
                $"The fallback for {lettering} beside [{string.Join(",", neighbours)}] must be {bounds} complete={complete}, got {fitted}.");
        }
        Console.WriteLine("PASS: one cover decision per part; the fallback fits the lettering, the capture and its neighbours.");
    }

    // A region the worker said needs a patch: Fast mode (patch missing) hides it with exactly one white square over art,
    // keeps the eraser while the patch is pending or the ground is flat, and never reuses a cleared session's art.
    private static void CheckCoverDecisions()
    {
        const int width = 600, height = 300;
        var core = new Drawing.Rectangle(280, 90, 40, 120);
        var lettering = new Drawing.Rectangle(275, 85, 50, 130);
        byte[] Page(bool flat)
        {
            var pixels = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    // Art: a steep vertical gradient the eraser rebuilds but cannot call flat; or one flat grey panel.
                    bool art = x is >= 200 and < 400 && y is >= 40 and < 260;
                    // A drawn line through the box keeps the lettering from qualifying as print on its own ground.
                    bool ink = x is >= 288 and < 312 && y is >= 96 and < 200 && (y - 96) % 22 < 4 || art && x is >= 283 and < 285;
                    byte shade = ink ? (byte)0 : !art ? (byte)255 : flat ? (byte)60 : (byte)(40 + (y - 40) * 4 / 5);
                    int at = (y * width + x) * 4;
                    pixels[at] = pixels[at + 1] = pixels[at + 2] = shade;
                    pixels[at + 3] = 255;
                }
            return pixels;
        }
        BitmapSource Frame(byte[] pixels)
        {
            var frame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            frame.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
            frame.Freeze();
            return frame;
        }
        TextRegion Region(PatchState patch) => new("本文", core, TextCompleteness: SourceCompleteness.Complete,
            MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)
        {
            Cover = RegionCover.Single(new CoverPart(new(0, 0, 40, 120), new(-5, -5, 50, 130), patch))
        };
        var textured = Page(flat: false);
        Require(LetteringEraser.Erase(textured, width, height, core, System.Threading.CancellationToken.None) is { FlatBackground: false },
            "The fixture's art must be erasable but not flat ground.");
        var overlay = new SubtitleOverlay();
        try
        {
            void RenderComplete(BitmapSource frame, TextRegion[] regions, string[] translations, bool allowMissing = false)
            {
                new System.Windows.Interop.WindowInteropHelper(overlay).EnsureHandle();
                var profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto));
                var evidence = overlay.PrepareStyleEvidenceAsync(frame, regions, profile.AutoStyling, default).GetAwaiter().GetResult();
                var targets = SubtitleOverlay.CaptionTargets(regions, translations, null);
                var prepared = overlay.PrepareCaptionStylesAsync(frame, regions, targets, evidence, profile, default).GetAwaiter().GetResult();
                overlay.RenderPrepared(new Drawing.Rectangle(0, 0, width, height), regions, translations,
                    SubtitleStyle.Overwrite, evidence, 6, frame, japaneseToThai: true,
                    allowMissingTranslations: allowMissing, captionStyle: profile, preparedCaptions: prepared);
            }
            (CaptionOutcome Outcome, Border[] Fallbacks) Render(BitmapSource frame, PatchState patch)
            {
                RenderComplete(frame, new[] { Region(patch) }, new[] { "ข้อความ" });
                return (overlay.Outcomes.Single(), ((Canvas)overlay.Content).Children.OfType<Border>()
                    .Where(border => border.Uid == "cover-fallback").ToArray());
            }
            var frame = Frame(textured);
            var pendingCover = Render(frame, new PatchState.Pending());
            Require(pendingCover.Outcome is { CoverKind: "erased", CoverReason: "eraser" } && pendingCover.Fallbacks.Length == 0,
                $"A pending patch keeps the eraser's cover and no white square (got {pendingCover.Outcome}).");
            var missing = Render(frame, new PatchState.Missing(PatchFailure.Disabled));
            Require(missing.Outcome is { CoverKind: "fallback-square", CoverReason: "disabled", CoverComplete: true }
                && missing.Fallbacks.Length == 1 && ReferenceEquals(missing.Fallbacks[0].Background, Brushes.White)
                && missing.Fallbacks[0].Child is null,
                $"A missing patch over art, after a pending render of the same frame, is one white fallback square (got {missing.Outcome}, {missing.Fallbacks.Length}).");
            var desktop = Forms.SystemInformation.VirtualScreen;
            var device = PresentationSource.FromVisual(overlay)!.CompositionTarget!.TransformFromDevice;
            var square = missing.Fallbacks[0];
            var drawn = new Drawing.Rectangle((int)Math.Round(Canvas.GetLeft(square) / device.M11) + desktop.X,
                (int)Math.Round(Canvas.GetTop(square) / device.M22) + desktop.Y,
                (int)Math.Round(square.Width / device.M11), (int)Math.Round(square.Height / device.M22));
            Require(drawn == lettering, $"The fallback square covers the lettering outline and no more (got {drawn}).");
            void CheckFallbackCenter()
            {
                var borders = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
                var cover = borders.Single(border => border.Uid == "cover-fallback");
                var caption = borders.Single(border => Equals(border.Tag, 0) && border.Child is TextBlock);
                Require(Math.Abs(Canvas.GetLeft(caption) + caption.Width / 2 - Canvas.GetLeft(cover) - cover.Width / 2) <= device.M11
                    && Math.Abs(Canvas.GetTop(caption) + caption.Height / 2 - Canvas.GetTop(cover) - cover.Height / 2) <= device.M22,
                    $"A fallback cover and its transparent caption must share one centre: caption={Canvas.GetLeft(caption)},{Canvas.GetTop(caption)},{caption.Width},{caption.Height}; cover={Canvas.GetLeft(cover)},{Canvas.GetTop(cover)},{cover.Width},{cover.Height}.");
            }
            CheckFallbackCenter();
            RenderComplete(frame, new[] {
                    Region(new PatchState.Missing(PatchFailure.Disabled)) with {
                        Cover = RegionCover.Single(new CoverPart(new(0, 0, 40, 120), new(-5, -5, 80, 130),
                            new PatchState.Missing(PatchFailure.Disabled))) },
                    new TextRegion("pending", new Drawing.Rectangle(330, 90, 20, 120)) }, new[] { "ดี", "" },
                allowMissing: true);
            CheckFallbackCenter();

            RenderComplete(frame, new[] {
                    Region(new PatchState.Missing(PatchFailure.Disabled)) with {
                        Bounds = new Drawing.Rectangle(280, 90, 60, 120),
                        Cover = new RegionCover(new[] {
                            new CoverPart(new(0, 0, 40, 120), new(-5, -5, 50, 130), new PatchState.Missing(PatchFailure.Disabled)),
                            new CoverPart(new(40, 0, 20, 120), new(35, -5, 30, 130), new PatchState.Missing(PatchFailure.Disabled)) }) } },
                new[] { "ดี" });
            CheckFallbackCenter();

            var flat = Render(Frame(Page(flat: true)), new PatchState.Missing(PatchFailure.Disabled));
            Require(flat.Outcome.CoverKind == "erased" && flat.Fallbacks.Length == 0,
                $"Flat dark ground the eraser rebuilds is erased, not a fallback square (got {flat.Outcome}).");

            var partial = Page(flat: false);
            for (int y = 60; y < 240; y++) for (int x = 240; x < 300; x++)
            {
                int at = (y * width + x) * 4;
                byte shade = x is >= 288 and < 294 && y is >= 100 and < 200 && y % 24 < 12 ? (byte)0 : (byte)255;
                partial[at] = partial[at + 1] = partial[at + 2] = shade;
            }
            var partialPaper = Render(Frame(partial), new PatchState.Missing(PatchFailure.Disabled));
            Require(partialPaper.Outcome.CoverKind == "fallback-square" && partialPaper.Fallbacks.Length == 1,
                $"Paper behind only part of the source cannot suppress the missing-patch fallback (got {partialPaper.Outcome}).");

            using var page = new Drawing.Bitmap(width, height, Drawing.Imaging.PixelFormat.Format32bppArgb);
            var data = page.LockBits(new Drawing.Rectangle(0, 0, width, height), Drawing.Imaging.ImageLockMode.WriteOnly,
                Drawing.Imaging.PixelFormat.Format32bppArgb);
            for (int row = 0; row < height; row++) Marshal.Copy(textured, row * width * 4, IntPtr.Add(data.Scan0, row * data.Stride), width * 4);
            page.UnlockBits(data);
            using var art = new Drawing.Bitmap(lettering.Width, lettering.Height, Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var paint = Drawing.Graphics.FromImage(art)) paint.Clear(Drawing.Color.FromArgb(10, 200, 30));
            using var png = new MemoryStream();
            art.Save(png, Drawing.Imaging.ImageFormat.Png);
            using var payload = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
                new { x = lettering.X, y = lettering.Y, png = Convert.ToBase64String(png.ToArray()) }));
            InpaintedArt.Clear();
            var delivered = InpaintedArt.Accept(page, lettering, payload.RootElement);
            var best = Render(Frame(textured), delivered);
            Require(best.Outcome.CoverKind == "inpainted" && best.Fallbacks.Length == 0,
                $"Delivered art for these pixels is the cover (got {delivered}, {best.Outcome}).");
            RenderComplete(Frame(textured), new[] { Region(delivered),
                    new TextRegion("pending", new Drawing.Rectangle(323, 90, 20, 120)) }, new[] { "ดี", "" },
                allowMissing: true);
            Require(overlay.Outcomes[0] is { CoverKind: "inpainted", CoverComplete: true },
                $"A protected neighbour touching only the art patch margin must not discard the whole validated patch (got {overlay.Outcomes[0]}).");
            // A session ends with the overlay cleared; the next one starts with no inpainted art.
            overlay.Clear();
            InpaintedArt.Clear();
            var after = Render(Frame(textured), delivered);
            Require(after.Outcome is { CoverKind: "fallback-square", CoverReason: "art-unavailable" } && after.Fallbacks.Length == 1,
                $"A cleared session's art is never reused on the same pixels (got {after.Outcome}).");
        }
        finally { overlay.Close(); InpaintedArt.Clear(); }
        Console.WriteLine("PASS: missing patches fall back to one fitted white square; pending, flat ground and cleared art do not reuse or invent covers.");
    }

    private static void CheckThaiWrapping()
    {
        var compactFonts = SubtitleOverlay.CaptionFontSizes().ToArray();
        Require(compactFonts.Max() == 24 && compactFonts.Min() == 8,
            "Caption sizing must consider the full bounded range instead of using source glyph height as its ceiling.");
        Require(SubtitleOverlay.CaptionFontSizes().Max() == 24,
            "A large textbox may use a larger font, within the caption size limit.");
        var capture = new Drawing.Rectangle(0, 0, 1000, 700);
        var source = new Drawing.Rectangle(420, 260, 120, 60);
        var permitted = SubtitleOverlay.PermittedCaptionArea(source, capture);
        Require(capture.Contains(permitted) && permitted.Contains(source)
            && !permitted.Contains(new Drawing.Rectangle(40, 40, 200, 100)),
            "Overwrite captions need a bounded local area instead of permission to cross unrelated artwork.");
        var text = new TextBlock { FontFamily = new FontFamily("Leelawadee UI"), FontSize = 20,
            Language = System.Windows.Markup.XmlLanguage.GetLanguage("th-TH"), TextWrapping = TextWrapping.NoWrap };
        var segmenters = new[] { (Requested: "th", Value: new Windows.Data.Text.WordsSegmenter("th")),
            (Requested: "th-TH", Value: new Windows.Data.Text.WordsSegmenter("th-TH")) };
        Console.WriteLine($"Thai layout environment: OS={Environment.OSVersion.VersionString}; "
            + $"Leelawadee UI installed={Fonts.SystemFontFamilies.Any(font => font.Source.Equals("Leelawadee UI", StringComparison.OrdinalIgnoreCase))}; "
            + string.Join("; ", segmenters.Select(segmenter =>
                $"{segmenter.Requested}->{segmenter.Value.ResolvedLanguage}=[{string.Join(" | ", segmenter.Value.GetTokens("มหาวิทยาลัยแพทย์ของอาวเวอร์ซู").Select(token =>
                    $"{token.SourceTextSegment.StartPosition}:{token.SourceTextSegment.Length}:{token.Text}"))}]")));
        const string caption = "ดังนั้นซาตโต";
        Require(SubtitleOverlay.ThaiWords("เตรียมตัวดังนั้นเตรียมใจ").Any(word => word.Contains("ดังนั้น")),
            "Contextual ICU segmentation must keep the conjunction ดังนั้น on one line.");
        // ICU alone cuts these inside words (แล้วก|ลับ, วา|ดมัง|งะ); a line must never start mid-word.
        Require(SubtitleOverlay.ThaiWords("ตั้งแต่เลิกเป็นนักวาดมังงะแล้วกลับมาบ้าน").Any(word => word.Contains("แล้วกลับ"))
            && SubtitleOverlay.ThaiWords("ตั้งแต่เลิกเป็นนักวาดมังงะแล้วกลับมาบ้าน").All(word => !word.StartsWith("ลับ") && !word.StartsWith("ดมัง")),
            "Thai segmentation must not break inside แล้วกลับ or วาด.");
        Require(SubtitleOverlay.ThaiWords("ดีใจออกมาตรง ๆ หน่อยสิ").All(word => !word.StartsWith('ๆ')),
            "The repeat mark ๆ must never start a line.");
        Require(SubtitleOverlay.ThaiWords("แล้วต่อไปจะเกิดอะไรขึ้น").Any(word => word.Contains("ต่อไป")),
            "A line must not break inside ต่อไป.");
        // Windows' Thai dictionary may keep เหมือนว่า whole; either way the name stays its own word.
        var misreadName = SubtitleOverlay.ThaiWords("ดูเหมือนว่าเรนก็เปลี่ยนไป");
        Require(string.Join("|", misreadName).StartsWith("ดู|เหมือน", StringComparison.Ordinal) && misreadName.Contains("เรน"),
            "A name ICU misreads must not break the word before it (ดูเหมือ|นว่า).");
        if (segmenters[0].Value.ResolvedLanguage != "und")
            foreach (var (sentence, compound) in new[] { ("จะมีการเผยแพร่ฉบับนี้", "เผยแพร่"), ("เอาแต่รักตัวเองจนมองข้าม", "ตัวเอง"),
                ("หาคนที่เหมาะสมมาให้", "เหมาะสม"), ("ขึ้นครองราชย์แล้ว", "ครองราชย์") })
                Require(SubtitleOverlay.ThaiWords(sentence).Any(word => word.Contains(compound)),
                    $"A compound ICU and Uniscribe both split ({compound}) must not break across lines.");
        else Console.WriteLine("Windows Thai dictionary unavailable; compound gluing not checked.");
        Require(SubtitleLayout.BreakPenalty("อะไร", "นะ!?") >= 1 && SubtitleLayout.BreakPenalty("แบบนี้", "สินะ ") >= 1
            && SubtitleLayout.BreakPenalty("กัน", "เนี่ย?") >= 1 && SubtitleLayout.BreakPenalty("แล้ว", "เหรอ!?") >= 1,
            "A particle carrying punctuation or another particle (นะ!?, สินะ) must not open a line.");
        Require(SubtitleLayout.BreakPenalty("เช่น \"", "ชาติ") >= 1 && SubtitleLayout.BreakPenalty("( ", "จักรพรรดิ") >= 1
            && SubtitleLayout.BreakPenalty("เค็นโซ", ")") >= 1 && SubtitleLayout.BreakPenalty("\"ดี\" ", "แล้ว") < 1,
            "An opening quote or bracket must not end a line, nor a closing one start it.");
        Require(SubtitleLayout.BreakPenalty("พระ", "นาม") >= 1 && SubtitleLayout.BreakPenalty("นัก", "วาด") >= 1
            && SubtitleLayout.BreakPenalty("เป็น", "นักวาด") < 1,
            "A word-making prefix (พระ, นัก) must not close a line.");
        foreach (var (before, after) in new[] { ("เครื่อง", "หมาย"), ("ราย", "ละเอียด"), ("สุข", "ภาพ"), ("พูด", "คุย") })
            Require(SubtitleLayout.BreakPenalty(before, after) is > .05 and < 1,
                "General dictionary compounds need a soft preference over ordinary word boundaries.");
        Require(SubtitleLayout.BreakPenalty("บ้าน", "เกิดใหม่") == .05
            && SubtitleLayout.BreakPenalty("บ้าน ", "เกิด") == 0 && SubtitleLayout.BreakPenalty("บ้าน!", "เกิด") == 0
            && SubtitleLayout.BreakPenalty("แพ้", "ความ") < 1,
            "Compound lookup must match whole tokens, respect pauses, and keep ambiguous dictionary joins available.");
        Require(SubtitleLayout.BreakPenalty("เสร็จ", "แล้วนะครับ!") is > .05 and < 1
            && SubtitleLayout.BreakPenalty("ดี", "จังเลยนะคะ") is > .05 and < 1
            && SubtitleLayout.BreakPenalty("เป็นไง", "บ้าง?") is > .05 and < 1
            && SubtitleLayout.BreakPenalty("ดี", "นะครับผม") < 1
            && SubtitleLayout.BreakPenalty("ดี", "สิล่ะครับ!") >= 1
            && SubtitleLayout.BreakPenalty("เสร็จ ", "แล้ว") == 0
            && SubtitleLayout.BreakPenalty("เสร็จ", "แล้วเดิน") < 1,
            "Particle stacks lean on the preceding word without swallowing a following verb or explicit pause.");
        Require(SubtitleLayout.BreakPenalty("จริง ๆ ", "สินะ...") >= 1 && SubtitleLayout.BreakPenalty("จู่ ๆ ", "ก็") < 1
            && SubtitleLayout.BreakPenalty("ถูก", "สั่ง") >= 1 && SubtitleLayout.BreakPenalty("อีก", "ต่างหาก") >= 1
            && SubtitleLayout.BreakPenalty("นิด", "หน่อย") >= 1 && SubtitleLayout.BreakPenalty("ตอบ", "ผิด") >= 1
            && SubtitleLayout.BreakPenalty("ทอด", "ทิ้ง") >= 1,
            "A particle after a spaced repeat mark, a passive ถูก and a split collocation are bad line breaks.");
        Require(SubtitleLayout.BreakPenalty("นากาซึ", "มากิ") >= 1 && SubtitleLayout.BreakPenalty("ชิโระ", "ฮิโกะ") >= 1
            && SubtitleLayout.BreakPenalty("ภูเขา", "จิเซะ") < 1 && SubtitleLayout.BreakPenalty("อิวาโนะ", "ฮิเมะ") < 1,
            "A line must not split a transliterated name, yet may break beside one or after its possessive โนะ.");
        string[] nameWords = ["คิรา", "อุจิ", "คุง"];
        double NameWidth(string value)
        {
            text.Text = value;
            text.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            return text.DesiredSize.Width;
        }
        double nameWidth = Math.Max(NameWidth("คิราอุจิ"), NameWidth("อุจิคุง")) + 1;
        Require(NameWidth("คิราอุจิคุง") > nameWidth
            && SubtitleOverlay.WrapWords(text, nameWords, nameWidth)
            && text.Text.Replace("\r", "") == "คิราอุจิ\nคุง",
            "At equal adjusted line count, keep the name intact before its honorific.");
        string[] quoted = { "ชื่อ ", "\"โค", "จิกิ\" ", "ซึ่ง" }, bracketed = { "ธง ", "(ขบวน", "ศพ) ", "ไว้" };
        Require(SubtitleLayout.BreakPenalty(quoted, 1) >= 1 && SubtitleLayout.BreakPenalty(bracketed, 1) >= 1
            && SubtitleLayout.BreakPenalty(quoted, 0) < 1 && SubtitleLayout.BreakPenalty(quoted, 2) < 1
            && SubtitleLayout.BreakPenalty(new[] { "ให้", "ได้", "...!" }, 1) >= 1
            && SubtitleLayout.BreakPenalty(new[] { "แฮ่ก", "~~~..." }, 0) < 1,
            "A short quoted term reads as one word, and closing punctuation never takes a line of its own.");
        Require(SubtitleOverlay.ThaiWords("คำว่า “ยามาโตะ” นั้น").Any(word => word.StartsWith('“'))
            && SubtitleOverlay.ThaiWords("ซูซุมูชิ(จิ้งหรีด)").Any(word => word.StartsWith('('))
            && SubtitleOverlay.ThaiWords("วันที่ 11 กันยายน 2016").Any(word => word.Contains("11 กันยายน")),
            "An opening quote or bracket starts the term it opens, and a day stays with its month.");
        const string compoundCaption = "ฉันอยากพูดคุยกับเธอ";
        Require(SubtitleOverlay.WrapWords(text, SubtitleOverlay.ThaiWords(compoundCaption), 100)
            && text.Text.Replace("\r", "") == "ฉันอยาก\nพูดคุยกับเธอ",
            "A measured two-line fit should keep พูดคุย together instead of balancing at พูด|คุย.");
        Require(SubtitleOverlay.WrapWords(text, new[] { "บ้าน", "เกิด" }, 40)
            && text.Text.Replace("\r", "") == "บ้าน\nเกิด",
            "A compound wider than the available line must retain its dictionary-token emergency wrap.");
        Require(ThaiPassageDistribution.Propose(compoundCaption, 2, default, null, new[] { "a", "b" })
            .Any(spans => spans[0].Slice(compoundCaption).EndsWith("พูด", StringComparison.Ordinal)
                && spans[1].Slice(compoundCaption).StartsWith("คุย", StringComparison.Ordinal)),
            "A soft compound preference must not remove possible connected-passage distributions.");
        const string clauseCaption = "ฉันไปแล้วเธอล่ะ";
        Require(ThaiPassageDistribution.Propose(clauseCaption, 2, default, null, new[] { "a", "b" })
            .Any(spans => spans[0].Slice(clauseCaption) == "ฉันไป"),
            "แล้ว can introduce a new speaker's clause and must retain that passage boundary.");
        Require(SubtitleOverlay.ThaiWords("แฮ่ก~~~...").SequenceEqual(new[] { "แฮ่ก", "~~~..." }),
            "A drawn-out tail must be able to wrap onto its own line.");
        var words = SubtitleOverlay.ThaiWords(caption);
        Require(string.Concat(words) == caption, "Thai segmentation must preserve the original characters.");
        Require(SubtitleOverlay.WrapWords(text, words, 70), "A short Thai caption must fit on two lines.");
        Require(text.Text.Replace("\r", "") == "ดังนั้น\nซาตโต", "Balanced Thai wrapping must not strand half of a name.");
        text.FontSize = 14;
        const string university = "มหาวิทยาลัยแพทย์ของอาวเวอร์ซู";
        Require(SubtitleOverlay.WrapWords(text, SubtitleOverlay.ThaiWords(university), 70),
            "A long Thai caption must wrap without splitting dictionary words.");
        Console.WriteLine("Thai university wrap: " + string.Join(" | ", text.Text.Split('\n').Select(line =>
            $"{line.TrimEnd('\r')}={MeasureLineWidth(line.TrimEnd('\r')):0.###} DIP")));
        Require(text.Text.Contains("มหาวิทยาลัย"), "Thai university word must stay intact.");
        Require(text.Text.Replace("\r", "").Replace("\n", "") == university, "Wrapping must not lose text.");
        foreach (string line in text.Text.Split('\n'))
            Require(MeasureLineWidth(line.TrimEnd('\r')) <= 70, "Every Thai line must fit without clipping.");
        const string spacedCaption = "แพทย์ ของ";
        var spacedWords = SubtitleOverlay.ThaiWords(spacedCaption);
        double spacedWidth = spacedWords.Max(MeasureLineWidth);
        Require(spacedWidth < MeasureLineWidth(spacedCaption)
            && SubtitleOverlay.WrapWords(text, spacedWords, spacedWidth),
            "A spaced Thai caption must wrap at its existing space.");
        Require(text.Text.Replace("\r", "").Replace("\n", "") == spacedCaption,
            "Wrapping must preserve spaces as well as Thai graphemes.");
        Require(!SubtitleOverlay.WrapWords(text, new[] { "มหาวิทยาลัย" }, 10),
            "A word wider than the caption must request another width or font size, never split characters.");
        using (var cancelled = new System.Threading.CancellationTokenSource())
        {
            cancelled.Cancel();
            bool observed = false;
            try { SubtitleOverlay.WrapWords(text, words, 70, cancellationToken: cancelled.Token); }
            catch (OperationCanceledException) { observed = true; }
            Require(observed, "Thai wrapping must observe cancellation before quadratic measurement work.");
        }
        var budgetOverlay = new SubtitleOverlay();
        try
        {
            bool regionBudgetObserved = false, textBudgetObserved = false;
            var tooManyRegions = Enumerable.Range(0, 257)
                .Select(_ => new TextRegion("source", new Drawing.Rectangle(0, 0, 10, 10), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)).ToArray();
            try
            {
                budgetOverlay.Render(new Drawing.Rectangle(0, 0, 100, 100), tooManyRegions,
                    Enumerable.Repeat("caption", tooManyRegions.Length).ToArray(), SubtitleStyle.Overlay);
            }
            catch (SubtitleLayoutException failure) { regionBudgetObserved = failure.Limit == "caption-regions" && failure.RegionIndex is null; }
            try
            {
                budgetOverlay.Render(new Drawing.Rectangle(0, 0, 100, 100),
                    tooManyRegions.Take(2).ToArray(),
                    new[] { new string('x', 750), new string('x', 750) }, SubtitleStyle.Overlay);
            }
            catch (SubtitleLayoutException failure) { textBudgetObserved = failure.Limit == "text-layout-work" && failure.RegionIndex is null; }
            Require(regionBudgetObserved && textBudgetObserved,
                "Caption rendering must reject aggregate region and text work beyond its UI-thread budget.");
        }
        finally { budgetOverlay.Close(); }
        const string decomposed = "ทํางานอย่างจริงจัง";
        Require(string.Concat(SubtitleOverlay.ThaiWords(decomposed)) == decomposed,
            "Segmentation must preserve decomposed Thai marks instead of silently normalizing the caption.");
        var hyCaptions = new[] {
            "วันนี้ขอร้องให้คุณมาทำงานพาร์ทไทม์ในตอนค่ำที่โรงพยาบาลของเราด้วย.",
            "แล้วก็ ซาโต้คุง", "ไซโตะ เอ็นจิโร่ อายุ 25 ปี", "นั่นแหละคือ “เอลิเต้” คนนั้น...",
            "ยงไตจบการศึกษาเหรอ...", "นี่เป็นครั้งแรกที่ฉันมาประจำการในโรงพยาบาลนี้...",
            "จบการศึกษาจากคณะแพทยศาสตร์ มหาวิทยาลัยเอ็นโรกุ...", "โรงพยาบาลเชิงดุล"
        };
        foreach (string hyCaption in hyCaptions)
        {
            var thaiWords = SubtitleOverlay.ThaiWords(hyCaption);
            Require(string.Concat(thaiWords) == hyCaption, "HY caption segmentation must preserve every original character.");
            var elements = StringInfo.ParseCombiningCharacters(hyCaption).ToHashSet();
            int offset = 0;
            foreach (string word in thaiWords)
            {
                Require(elements.Contains(offset) && !IsMark(word), "Thai dictionary boundaries must not separate a tone mark from its base.");
                offset += word.Length;
            }
            foreach (double font in new[] { 12d, 14d, 18d, 20d })
                foreach (double width in new[] { 60d, 70d, 80d, 100d, 120d, 140d })
                {
                    text.FontSize = font;
                    if (!SubtitleOverlay.WrapWords(text, thaiWords, width)) continue;
                    Require(text.Text.Split('\n').All(line => !IsMark(line.TrimStart())),
                        "No narrow HY caption line may start with an unattached combining mark.");
                }
        }
        Console.WriteLine("All eight HY captions retain grapheme clusters at 12-20 DIP and six narrow caption widths.");

        static bool IsMark(string value) => value.Length > 0 && CharUnicodeInfo.GetUnicodeCategory(value, 0)
            is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
        double MeasureLineWidth(string value)
        {
            var measure = new TextBlock { Text = value, FontFamily = text.FontFamily,
                FontSize = text.FontSize, Language = text.Language, TextWrapping = TextWrapping.NoWrap };
            measure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return measure.DesiredSize.Width;
        }
        Console.WriteLine("Thai word boundaries, balanced lines, preserved text and no-clipping checks passed.");
    }

    private static void CheckVisibilityCommit()
    {
        var controls = new Window { Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        controls.Show();
        nint controlsHandle = new WindowInteropHelper(controls).Handle;
        SetWindowPos(controlsHandle, nint.Zero, 100, 80, 40, 30, 0x0010);
        var overlay = new SubtitleOverlay { Opacity = 0, ControlsHandle = controlsHandle };
        var capture = new Drawing.Rectangle(80, 60, 600, 300);
        var regions = new[] { new TextRegion("source", new Drawing.Rectangle(120, 100, 160, 60), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) };
        string expectedCaption = "First caption";
        bool prematureShow = false;
        int shows = 0;
        overlay.IsVisibleChanged += (_, _) =>
        {
            if (!overlay.IsVisible) return;
            shows++;
            var canvas = (Canvas)overlay.Content;
            var desktop = Forms.SystemInformation.VirtualScreen;
            var scale = HwndSource.FromHwnd(new WindowInteropHelper(overlay).Handle)!.CompositionTarget!.TransformFromDevice;
            prematureShow |= canvas.Clip is null
                || canvas.Clip.FillContains(new Point((110 - desktop.X) * scale.M11, (90 - desktop.Y) * scale.M22));
            prematureShow |= !((Canvas)overlay.Content).Children.OfType<Border>()
                .Any(border => border.Child is TextBlock text && text.Text == expectedCaption);
        };
        try
        {
            overlay.Render(capture, regions, new[] { expectedCaption }, SubtitleStyle.Overwrite);
            overlay.ConfirmRender();
            nint handle = new WindowInteropHelper(overlay).Handle;
            Require(GetWindowDisplayAffinity(handle, out uint affinity) && affinity == 0x11
                && (GetWindowLong(handle, -20) & 0x080000A0) == 0x080000A0,
                "Delayed publication must retain capture exclusion, click-through, and no-activation flags.");
            overlay.Suspend();
            expectedCaption = "Updated caption";
            overlay.Render(capture, regions, new[] { expectedCaption }, SubtitleStyle.Overwrite);
            overlay.ConfirmRender();
            Require(shows == 2 && !prematureShow && overlay.IsVisible,
                "Initial and resumed overlays need committed captions and the controls cutout before becoming visible.");
            var committed = ((Canvas)overlay.Content).Children.Cast<UIElement>().ToArray();
            overlay.Suspend();
            bool rejected = false;
            try
            {
                overlay.Render(new Drawing.Rectangle(0, 0, 5000, 1000),
                    new[] { new TextRegion("source", new Drawing.Rectangle(0, 0, 5000, 1000), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                    new[] { "Cannot fit" }, SubtitleStyle.Overwrite);
            }
            catch (SubtitleLayoutException) { rejected = true; }
            Require(rejected && !overlay.IsVisible && shows == 2
                && committed.SequenceEqual(((Canvas)overlay.Content).Children.Cast<UIElement>()),
                "A rejected render must retain suspended visuals without showing them.");
            overlay.Render(capture, regions, new[] { expectedCaption }, SubtitleStyle.Overwrite);
            Require(overlay.IsVisible && shows == 3 && !prematureShow,
                "A valid render must resume after a rejected hidden render.");
            overlay.Render(capture, regions, new[] { "" }, SubtitleStyle.Overwrite, allowMissingTranslations: true);
            Require(!overlay.IsVisible && ((Canvas)overlay.Content).Children.Count == 0,
                "A render with no ready captions must keep the empty overlay hidden.");
            Console.WriteLine("PASS: initial/resumed overlays publish committed captions; rejected and empty renders stay hidden.");
        }
        finally { overlay.Close(); controls.Close(); }
    }

    private static void CheckCaptionReveal()
    {
        const int width = 700, height = 400;
        var desktop = Forms.SystemInformation.VirtualScreen;
        var capture = new Drawing.Rectangle(desktop.X, desktop.Y, width, height);
        var regions = new[] { (60, 220), (60, 30), (500, 30), (280, 30), (500, 220) }
            .Select(position => new TextRegion("source", new Drawing.Rectangle(position.Item1, position.Item2, 130, 60),
                TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
                MembershipConfidence: PassageMembershipConfidence.Confirmed)).ToArray();
        var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        foreach (var region in regions)
            for (int y = region.Bounds.Y + 10; y < region.Bounds.Bottom - 10; y++)
                for (int x = region.Bounds.X + 55; x < region.Bounds.X + 60; x++)
                {
                    int at = (y * width + x) * 4;
                    pixels[at] = pixels[at + 1] = pixels[at + 2] = 0;
                }
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        source.Freeze();
        var overlay = new SubtitleOverlay { Opacity = 0 };
        var animationSetting = SubtitleOverlay.ClientAreaAnimation;
        var clock = SubtitleOverlay.RevealTickCount;
        long now = 1000;
        var translations = new[] { "", "", "First", "", "" };
        SubtitleOverlay.ClientAreaAnimation = () => true;
        SubtitleOverlay.RevealTickCount = () => now;
        Border[] Borders(int index) => ((Canvas)overlay.Content).Children.OfType<Border>()
            .Where(border => Equals(border.Tag, index)).ToArray();
        bool Animated(Border border) => border.HasAnimatedProperties;
        void Render(bool reveal = true, BitmapSource? frame = null) => overlay.Render(capture, regions, translations,
            SubtitleStyle.Overwrite, frame: frame, allowMissingTranslations: true, reveal: reveal);
        byte[] Layer(bool settled)
        {
            overlay.UpdateLayout();
            var scale = PresentationSource.FromVisual(overlay)!.CompositionTarget!.TransformFromDevice;
            var bitmap = new RenderTargetBitmap(width, height, 96 / scale.M11, 96 / scale.M22, PixelFormats.Pbgra32);
            if (settled) overlay.RenderSettledLayer(bitmap); else bitmap.Render((Canvas)overlay.Content);
            var result = new byte[width * height * 4];
            bitmap.CopyPixels(result, width * 4, 0);
            return result;
        }
        try
        {
            Render(frame: source);
            Require(overlay.NewCaptions.Select(caption => caption.Index).SequenceEqual(new[] { 2 })
                && overlay.LastRevealDurationMs == 200 && Borders(2).Length >= 2 && Borders(2).All(Animated),
                "A first caption reveals its text and source cover together.");
            overlay.ConfirmRender();
            now += 250;
            translations[3] = "Second";
            Render(frame: source);
            Require(overlay.NewCaptions.Select(caption => caption.Index).SequenceEqual(new[] { 3 })
                && Borders(2).All(border => !Animated(border)) && Borders(3).All(Animated),
                "Adding one caption must not replay the caption already shown on the same frame.");
            var cached = Borders(3).Single(border => border.Child is TextBlock);
            now += 100;
            Render(frame: source);
            Require(overlay.NewCaptions.Count == 0 && Borders(3).All(Animated)
                && ReferenceEquals(cached, Borders(3).Single(border => border.Child is TextBlock)),
                "A cached caption keeps its reveal in progress without becoming new again.");
            now += 25;
            Render();
            Require(overlay.NewCaptions.Count == 0 && Borders(3).All(Animated)
                && !ReferenceEquals(cached, Borders(3).Single(border => border.Child is TextBlock)),
                "Rebuilt Borders continue the same caption reveal.");
            now += 75;
            Render();
            Require(Borders(3).All(border => !Animated(border)),
                "A continued reveal ends 200 ms after its original start, not after the last render.");

            overlay.Clear();
            now = 2000;
            translations = new[] { "Lower left", "Upper left", "Upper right", "Upper middle", "Lower right" };
            Render();
            Require(overlay.NewCaptions.Select(caption => caption.Index).SequenceEqual(new[] { 2, 3, 1, 4, 0 }),
                "A batch reveals in capture-height bands, then right-to-left within each band.");
            foreach (var caption in overlay.NewCaptions)
            {
                var expected = regions[caption.Index].Bounds;
                expected.Offset(capture.Location);
                Require(caption.Bounds == expected, "Reveal evidence must identify source bounds in desktop pixels.");
            }
            var children = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
            Require(children.Where(border => border.Child is null).All(border => Animated(border) && border.RenderTransform.Value.IsIdentity)
                && children.Where(border => border.Child is TextBlock).All(border => Animated(border)
                    && border.RenderTransform is ScaleTransform { HasAnimatedProperties: true }
                    && border.RenderTransformOrigin == new Point(.5, .5)),
                "Only text scales around its centre; the source cover fades at its full bounds.");
            now += 100;
            Render();
            var settled = Layer(settled: true);
            Require(children.Length > 0 && ((Canvas)overlay.Content).Children.OfType<Border>().All(Animated),
                "A settled evidence export must resume the captions' running reveals.");
            Render(reveal: false);
            Require(settled.SequenceEqual(Layer(settled: false)),
                "Settled evidence pixels must equal a render with no reveal, including staggered and resumed captions.");
            Require(((Canvas)overlay.Content).Children.OfType<Border>().All(border => !Animated(border)),
                "A non-reveal render settles animations that were already running.");

            overlay.Clear();
            now = 3000;
            Render();
            foreach (var (elapsed, active) in new[] { (200, new[] { 0, 1, 3, 4 }), (250, new[] { 0, 1, 4 }),
                         (300, new[] { 0, 4 }), (350, Array.Empty<int>()) })
            {
                now = 3000 + elapsed;
                Render();
                Require(Enumerable.Range(0, regions.Length).All(index => Borders(index).All(border => Animated(border) == active.Contains(index))),
                    $"Cover and text must share the 50 ms stagger, capped at 150 ms ({elapsed} ms).");
            }
            translations[2] = "Changed";
            Render();
            Require(overlay.NewCaptions.Select(caption => caption.Index).SequenceEqual(new[] { 2 })
                && Borders(2).Where(border => border.Child is null).All(border => !Animated(border))
                && Borders(2).Where(border => border.Child is TextBlock).All(Animated),
                "A changed caption is new text, but its existing source cover must not fade again.");

            regions = regions.Select(region => region with { Bounds = new Drawing.Rectangle(region.Bounds.X,
                region.Bounds.Y + 20, region.Bounds.Width, region.Bounds.Height) }).ToArray();
            Render(reveal: false);
            Require(overlay.LastRevealDurationMs == 0 && ((Canvas)overlay.Content).Children.OfType<Border>().All(border => !Animated(border)),
                "Shifted restored or provisional captions appear settled.");
            Render();
            Require(overlay.NewCaptions.Count == 0 && ((Canvas)overlay.Content).Children.OfType<Border>().All(border => !Animated(border)),
                "A restored render seeds the shown captions for subsequent progressive renders.");

            overlay.Clear();
            SubtitleOverlay.ClientAreaAnimation = () => false;
            Render();
            Require(overlay.LastRevealDurationMs == 0
                && ((Canvas)overlay.Content).Children.OfType<Border>().All(border => !Animated(border)),
                "Windows reduced motion disables caption reveals.");
            SubtitleOverlay.ClientAreaAnimation = () => true;
            Render();
            Require(overlay.NewCaptions.Count == 0 && ((Canvas)overlay.Content).Children.OfType<Border>().All(border => !Animated(border)),
                "Enabling animation does not replay captions already shown with reduced motion.");

            overlay.Clear();
            translations = new[] { "", "", "First", "", "" };
            Render(reveal: false);
            overlay.ConfirmRender();
            translations = new[] { "", "", "", "Second", "" };
            Render();
            overlay.RestorePrevious();
            Require(Borders(2).Length >= 2 && Borders(3).Length == 0,
                "Rollback restores the previously accepted caption visuals.");
            now += 400;
            translations[2] = "First";
            Render();
            Require(overlay.NewCaptions.Select(caption => caption.Index).SequenceEqual(new[] { 3 })
                && Borders(2).All(border => !Animated(border)) && Borders(3).All(Animated),
                "Rollback must also restore shown-caption identity, so rejected captions remain new.");
            overlay.Clear();
            Render();
            Require(overlay.NewCaptions.Count == 2 && Borders(2).All(Animated) && Borders(3).All(Animated),
                "After a real clear, the same captions emerge again.");
            // Lift: the sheet leaves the page and comes back whole; reduced motion makes it immediate.
            var sheet = (Canvas)overlay.Content;
            var resting = sheet.Clip;
            SubtitleOverlay.ClientAreaAnimation = () => false;
            overlay.Lift(true);
            Require(overlay.Lifted && sheet.Clip is not null && sheet.Clip.IsEmpty() && !overlay.HasAnimatedProperties, "A lifted sheet shows none of its captions, at once under reduced motion.");
            overlay.Lift(false);
            Require(!overlay.Lifted && ReferenceEquals(sheet.Clip, resting), "A released sheet lies back exactly as it was.");
            // The peel starts at the bottom-right corner and sweeps toward the top-left; what is uncovered is never covered again.
            overlay.Lift(true);
            var area = overlay.Sheet;
            var toDip = PresentationSource.FromVisual(overlay)!.CompositionTarget!.TransformFromDevice;
            Require(area.Contains(new Rect((capture.X - desktop.X) * toDip.M11, (capture.Y - desktop.Y) * toDip.M22, capture.Width * toDip.M11, capture.Height * toDip.M22)),
                "The sheet covers the whole watched area, so it lifts from the corner of the page.");
            Point corner = new(area.Right - 4, area.Bottom - 4), origin = new(area.Left + 4, area.Top + 4);
            bool Lies(Point point) => sheet.Clip!.FillContains(point);
            overlay.SetValue(SubtitleOverlay.LiftProgressProperty, 0.5);
            Require(!area.IsEmpty && !Lies(corner) && Lies(origin), "A half-peeled sheet has left its bottom-right corner and still lies at its top-left.");
            var grid = new List<Point>();
            for (double x = area.Left; x <= area.Right; x += 9) for (double y = area.Top; y <= area.Bottom; y += 9) grid.Add(new Point(x, y));
            var uncovered = new bool[grid.Count];
            bool covered = false;
            for (int step = 1; step <= 100; step++)
            {
                overlay.SetValue(SubtitleOverlay.LiftProgressProperty, step / 100.0);
                for (int index = 0; index < grid.Count; index++)
                {
                    bool lying = Lies(grid[index]);
                    covered |= uncovered[index] && lying;
                    uncovered[index] |= !lying;
                }
            }
            Require(!covered && uncovered.All(done => done) && sheet.Clip!.IsEmpty(), "The peel only ever uncovers: no point is covered again, and nothing lies at the end.");
            overlay.Lift(false);
            Require(ReferenceEquals(sheet.Clip, resting), "A fully peeled sheet still lies back exactly as it was.");
            SubtitleOverlay.ClientAreaAnimation = () => true;
            overlay.Lift(true);
            Require(overlay.HasAnimatedProperties, "With motion allowed the sheet peels up over time.");
            overlay.Lift(false);
            SubtitleOverlay.ClientAreaAnimation = () => false;
            overlay.Backlight(true);
            Require(overlay.Backlit && sheet.Opacity == SubtitleOverlay.BacklightOpacity && sheet.Children.Count > 0, "A backlit sheet goes faint and keeps its captions.");
            // The page's own lettering stays readable under the frost. 46 is the mean level of 22 px lettering on white as a 150%
            // display shows it; seen through a faded cover and the default frost it must keep the 4.5:1 that WCAG asks of body text.
            var shot = new RenderTargetBitmap(width, height, 96 / toDip.M11, 96 / toDip.M22, PixelFormats.Pbgra32);
            overlay.Opacity = 1; overlay.UpdateLayout(); shot.Render(overlay); overlay.Opacity = 0;
            var frosted = new byte[width * height * 4];
            shot.CopyPixels(frosted, width * 4, 0);
            var captions = Layer(settled: false);
            // The open sheet only: no caption, and clear of the sheet's own edge lines.
            double veil = 0, glow = 0; int bare = 0;
            for (int y = 8; y < height - 8; y++)
                for (int at = (y * width + 8) * 4; at < ((y + 1) * width - 8) * 4; at += 4)
                    if (captions[at + 3] == 0) { veil += frosted[at + 3] / 255.0; glow += frosted[at + 1] / 255.0; bare++; }
            veil /= bare; glow /= bare;
            double Seen(double level) => Math.Pow((glow + (1 - veil) * level / 255 + 0.055) / 1.055, 2.4) + 0.05;
            double readable = Seen(255) / Seen(46 + (255 - 46) * SubtitleOverlay.BacklightOpacity);
            Require(veil > 0.05 && readable >= 4.5, $"Under the default frost the page's lettering keeps 4.5:1 (it has {readable:0.00}:1 under a veil of {veil:0.000}).");
            overlay.SetValue(SubtitleOverlay.BacklightProgressProperty, 0.5);
            Require(sheet.Opacity > SubtitleOverlay.BacklightOpacity && sheet.Opacity < 1, "The sheet fades in step with the frost.");
            overlay.SetValue(SubtitleOverlay.BacklightProgressProperty, 1.0);
            overlay.Backlight(false);
            Require(!overlay.Backlit && sheet.Opacity == 1, "Releasing the backlight restores the sheet.");
            SubtitleOverlay.ClientAreaAnimation = () => true;

            int replayed = 0;
            bool? asked = null, lit = null;
            bool shift = false;
            var pump = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            using (var gesture = new LiftGesture(0, 0, 0, pump, up => asked = up, on => lit = on) { Replay = () => replayed++, Shift = () => shift })
            {
                Require(!gesture.Handle(true, false) && !gesture.Handle(false, false), "A right-click away from the page is left alone.");
                Require(gesture.Handle(true, true) && gesture.Handle(false, false) && replayed == 1, "A short right-click is passed on once.");
                pump.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Require(asked is null, "A short right-click never lifts the sheet.");
                Require(gesture.Handle(true, true), "A press over the page is held back until it is known to be a tap or a hold.");
                System.Threading.Thread.Sleep(LiftGesture.HoldMilliseconds + 150);
                pump.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Require(asked == true, "Holding the right button lifts the sheet.");
                Require(gesture.Handle(false, false) && replayed == 1, "Releasing a hold is not passed on as a click.");
                pump.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Require(asked == false && lit is null, "Releasing lays the sheet back.");
                shift = true; asked = null;
                Require(gesture.Handle(true, true), "A Shift press over the page is held back too.");
                System.Threading.Thread.Sleep(LiftGesture.HoldMilliseconds + 150);
                pump.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Require(lit == true && asked is null, "Holding with Shift backlights the sheet instead of lifting it.");
                Require(gesture.Handle(false, false) && replayed == 1, "Releasing a backlight hold is not passed on as a click.");
                pump.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Require(lit == false && asked is null, "Releasing ends the backlight.");
            }
            Console.WriteLine($"PASS: new captions emerge once, continue across renders, respect reduced motion and rollback, and export settled pixels; the sheet lifts and lies back; page lettering under the default frost keeps {readable:0.00}:1 (veil {veil:0.000}).");
        }
        finally
        {
            overlay.Close();
            SubtitleOverlay.ClientAreaAnimation = animationSetting;
            SubtitleOverlay.RevealTickCount = clock;
        }
    }

    [STAThread]
    private static void Main(string[] args)
    {
        try { Run(args); }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    }

    private static void Run(string[] args)
    {
        SetProcessDpiAwarenessContext(new nint(-4));
        ThaiFontChecks.Run();
        CheckReconstructionAndBadges();
        if (args.Contains("--grey-rule-evidence")) { CheckGreyRuleEvidence(args[Array.IndexOf(args, "--grey-rule-evidence") + 1]); return; }
        if (args.Contains("--check-grey-rules")) { CheckGreyRules(); return; }
        if (args.Contains("--check-delivered-background")) { CheckDeliveredBackground(); return; }
        if (args.Contains("--check-paint-ownership")) { CheckPaintedTextOwnership(); return; }
        if (args.Contains("--check-source-bridged-rules")) { CheckSourceBridgedRules(); CheckHeadingPanel(); return; }
        if (args.Contains("--check-budget-recovery"))
        {
            try { CheckBudgetRecovery(); CheckBackgroundBudget(); CheckUnsafeMarginFallback(); }
            catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            return;
        }
        if (args.Contains("--check-style-geometry"))
        {
            try { CheckStyleGeometry(); }
            catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            return;
        }
        if (args.Contains("--check-margin-emphasis"))
        {
            var marginApp = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            try { CheckDenseMarginFallback(emphasisOnly: true); }
            catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            finally { marginApp.Shutdown(); }
            return;
        }
        if (args.Contains("--check-vertical-index"))
        {
            try { CheckVerticalIndex(); }
            catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            return;
        }
        if (args.Contains("--check-u67-paint")) { CheckLayeredReadability(); CheckPreparedRoleCues(bandOnly: true); return; }
        if (args.Contains("--check-fonts")) return;
        if (args.Contains("--check-index-protection")) { CheckIndexProtection(); return; }
        CheckLatin();
        if (args.Contains("--check-latin")) return;
        CheckBandGeometry();
        if (args.Contains("--check-band-geometry")) return;
        CheckDisplayRender();
        if (args.Contains("--check-display-render")) return;
        CheckSourceContextHeadings();
        CheckSparseRoleReference();
        CheckPreparedBodyReference();
        if (args.Contains("--check-source-headings")) return;
        CheckCleaningBridge();
        if (args.Contains("--check-cleaning-bridge")) return;
        CheckGeometryRoleIsolation();
        CheckStyleGeometry();
        if (args.Contains("--check-geometry-roles")) return;
        CheckIndexProtection();
        CheckLayers();
        if (args.Contains("--check-layers")) return;
        CheckOwnership();
        if (args.Contains("--check-ownership")) return;
        CheckPreparedRoleCues();
        if (args.Contains("--check-role-cues")) return;
        CheckDensePage();
        CheckLayeredReadability();
        CheckVisibilityCommit();
        CheckCaptionReveal();
        CheckLargeMaskGradient();
        CheckThaiWrapping();
        CheckLatte();
        CheckErasedHalo();
        CheckCoverPolicy();
        CheckProtectedPatchClipping();
        CheckDeliveredBackground();
        CheckPaperColumnOverlay();
        CheckRowEndOverDarkArt();
        CheckSourceBridgedRules();
        CheckGreyRules();
        CheckRound2();
        SubtitleLayout.SelfCheck();
        ReadablePlacement.SelfCheck();
        InpaintedArt.SelfCheck();
        CheckCometMarginIfAvailable();
        Console.WriteLine("Subtitle geometry checks passed.");
        if (args.Contains("--vertical"))
        {
            var verticalApp = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            try { CheckReadableVerticalCaption(); CheckVerticalIndex(); CheckForcedLabels(); CheckCoverDecisions(); }
            finally { verticalApp.Shutdown(); }
            return;
        }
        CheckBackgroundBudget();
        CheckBudgetRecovery();
        CheckUnsafeMarginFallback();
        if (!args.Contains("--visual")) return;
        if (args.Contains("--margin-preview"))
        {
            var previewApp = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            try { CheckDenseMarginFallback(); }
            finally { previewApp.Shutdown(); }
            return;
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        CheckColoredOverwrite();
        CheckGradientOverwrite();
        CheckTexturedOverwrite();
        CheckDenseMarginFallback();
        CheckReadableVerticalCaption();
        CheckVerticalIndex();
        CheckForcedLabels();
        var screen = Forms.Screen.PrimaryScreen!.Bounds;
        var capture = new Drawing.Rectangle(screen.Left + 80, screen.Top + 60, 720, Math.Min(800, screen.Height - 100));
        var regions = new[] {
            new TextRegion("ここはどこ？", new Drawing.Rectangle(80, 80, 180, 55), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed),
            new TextRegion("一緒に行こう！", new Drawing.Rectangle(360, 260, 220, 55), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed),
            new TextRegion("君を待っていた。", new Drawing.Rectangle(100, 480, 240, 60), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)
        };
        var translations = new[] { "Where am I?", "Let's go together!", "I have been waiting for you." };
        var sourceVisual = new DrawingVisual();
        using (var drawing = sourceVisual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.LightSteelBlue, null, new Rect(0, 0, capture.Width, capture.Height));
            foreach (var region in regions)
            {
                var bounds = region.Bounds;
                drawing.DrawRoundedRectangle(Brushes.White, new Pen(Brushes.Black, 2),
                    new Rect(bounds.X - 25, bounds.Y - 25, bounds.Width + 50, bounds.Height + 50), 35, 35);
                drawing.DrawText(new FormattedText(region.Text, CultureInfo.GetCultureInfo("ja-JP"),
                    FlowDirection.LeftToRight, new Typeface("Yu Gothic"), 24, Brushes.DarkGreen, 1),
                    new Point(bounds.X, bounds.Y + 10));
            }
        }
        var source = new RenderTargetBitmap(capture.Width, capture.Height, 96, 96, PixelFormats.Pbgra32);
        source.Render(sourceVisual);
        var page = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, Topmost = true, Content = new Image { Source = source, Stretch = Stretch.Fill } };
        page.Show();
        SetWindowPos(new WindowInteropHelper(page).Handle, new nint(-1), capture.X, capture.Y,
            capture.Width, capture.Height, 0x0010);
        Pump(app);
        using var baseline = Screenshot(capture);
        var overlay = new SubtitleOverlay();
        try
        {
            foreach (var style in new[] { SubtitleStyle.Overwrite, SubtitleStyle.Overlay })
            {
                overlay.Render(capture, regions, translations, style);
                Pump(app);
                overlay.UpdateLayout();
                var hwnd = new WindowInteropHelper(overlay).Handle;
                Require(GetWindowDisplayAffinity(hwnd, out uint affinity) && affinity == 0x11,
                    "Subtitle window must be excluded from capture.");
                Require((GetWindowLong(hwnd, -20) & 0x080000A0) == 0x080000A0,
                    "Subtitle window must be click-through, no-activate, and absent from the taskbar.");
                var canvas = (Canvas)overlay.Content;
                foreach (var border in canvas.Children.OfType<Border>().Where(b => b.Child is TextBlock))
                {
                    var text = (TextBlock)border.Child;
                    text.Measure(new Size(text.ActualWidth, double.PositiveInfinity));
                    Require(text.DesiredSize.Height <= text.ActualHeight + 0.1,
                        "Translation text must fit its allocated caption height.");
                    Require(border.Background == Brushes.White, "Overwrite captions must remain opaque.");
                }
                using var captured = Screenshot(capture);
                Require(Identical(baseline, captured), "Screen capture must contain the original page without subtitle feedback.");
                Require(SetWindowDisplayAffinity(hwnd, 0), "Cannot enable the native visual check.");
                try
                {
                    DwmFlush();
                    using var actual = Screenshot(capture);
                    int visibleSourcePixels = CountGreen(actual);
                    Require(CountGreen(baseline) > 100, "The fixture must have visible original-language pixels.");
                    Require(style == SubtitleStyle.Overwrite ? visibleSourcePixels == 0 : visibleSourcePixels == CountGreen(baseline),
                        "Native subtitle pixels must hide all originals in overwrite and retain all originals beside.");
                }
                finally { Require(SetWindowDisplayAffinity(hwnd, 0x11), "Cannot restore capture exclusion."); }

                var desktop = Forms.SystemInformation.VirtualScreen;
                var device = PresentationSource.FromVisual(overlay)!.CompositionTarget!.TransformFromDevice;
                var overlayBitmap = new RenderTargetBitmap(desktop.Width, desktop.Height,
                    96 / device.M11, 96 / device.M22, PixelFormats.Pbgra32);
                overlayBitmap.Render(overlay);
                var combined = new DrawingVisual();
                using (var drawing = combined.RenderOpen())
                {
                    drawing.DrawImage(source, new Rect(0, 0, capture.Width, capture.Height));
                    drawing.DrawImage(overlayBitmap,
                        new Rect(desktop.X - capture.X, desktop.Y - capture.Y, desktop.Width, desktop.Height));
                }
                var result = new RenderTargetBitmap(capture.Width, capture.Height, 96, 96, PixelFormats.Pbgra32);
                result.Render(combined);
                Directory.CreateDirectory(".cache/verification");
                var output = Path.GetFullPath($".cache/verification/subtitle-{style.ToString().ToLowerInvariant()}.png");
                using var stream = File.Create(output);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(result));
                encoder.Save(stream);
                Console.WriteLine($"{style}: text fits; native behavior and actual capture exclusion passed. {output}");
                overlay.Clear();
                Pump(app);
            }
            overlay.Render(capture, regions, translations, SubtitleStyle.Overwrite, frame: source);
            Pump(app);
            page.Content = new Border { Background = Brushes.LightPink };
            Pump(app);
            using (var held = VisibleScreenshot(overlay, capture))
            {
                Require(held.GetPixel(10, 10).ToArgb() == Drawing.Color.LightPink.ToArgb(),
                    "The caption layer must leave changed source artwork live instead of freezing the captured page.");
                Require(CountGreen(held) == 0, "The visible caption layer must not expose original lettering.");
            }
            page.Topmost = false;
            var controls = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false, Background = Brushes.LimeGreen };
            try
            {
                controls.Show();
                var controlsHandle = new WindowInteropHelper(controls).Handle;
                overlay.ControlsHandle = controlsHandle;
                SetWindowPos(controlsHandle, nint.Zero, capture.X + 20, capture.Y + 20, 120, 90, 0x0010 | 0x0004);
                overlay.RefreshControlExclusion(); Pump(app);
                using (var hole = VisibleScreenshot(overlay, capture))
                    Require(hole.GetPixel(40, 40).ToArgb() == Drawing.Color.LimeGreen.ToArgb(),
                        "Live controls must remain visible through the held page.");
                SetWindowPos(controlsHandle, nint.Zero, capture.X + 150, capture.Y + 30, 120, 90, 0x0010 | 0x0004);
                overlay.RefreshControlExclusion(); Pump(app);
                using (var moved = VisibleScreenshot(overlay, capture))
                {
                    Require(moved.GetPixel(170, 50).ToArgb() == Drawing.Color.LimeGreen.ToArgb(), "Control cutout must follow movement.");
                    Require(moved.GetPixel(40, 40).ToArgb() == Drawing.Color.LightPink.ToArgb(), "Old control location must show the live source again.");
                }
                controls.WindowState = WindowState.Minimized;
                overlay.RefreshControlExclusion(); Pump(app);
                using (var minimized = VisibleScreenshot(overlay, capture))
                    Require(minimized.GetPixel(170, 50).ToArgb() == Drawing.Color.LightPink.ToArgb(), "Minimized controls must leave the live source visible.");
            }
            finally { controls.Close(); }
            Console.WriteLine("Live source artwork, hidden originals, and moving/minimized control cutouts passed.");
        }
        finally { overlay.Close(); page.Close(); app.Shutdown(); }
    }

    private static void CheckColoredOverwrite()
    {
        const int width = 600, height = 300;
        var pixels = new byte[width * height * 4];
        for (int offset = 0; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = 81;
            pixels[offset + 1] = 32;
            pixels[offset + 2] = 176;
            pixels[offset + 3] = 255;
        }
        for (int x = 287; x <= 311; x += 12)
            for (int y = 98; y < 202; y++)
            for (int stroke = 0; stroke < 3; stroke++)
            {
                int offset = (y * width + x + stroke) * 4;
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = 245;
            }
        var frame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        frame.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
        frame.Freeze();
        var overlay = new SubtitleOverlay();
        try
        {
            overlay.Render(new Drawing.Rectangle(0, 0, width, height),
                new[] { new TextRegion("縦書き", new Drawing.Rectangle(280, 90, 40, 120), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                new[] { "นี่คือคำแปล" }, SubtitleStyle.Overwrite, 6, frame);
            overlay.UpdateLayout();
            var children = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
            Require(children.Any(b => b.Child is TextBlock),
                "Overwrite must render a caption over a colored manga page.");
            var captionBorder = children.Single(b => b.Child is TextBlock);
            var caption = (TextBlock)captionBorder.Child;
            Require(caption.Foreground is SolidColorBrush { Color: var color } && color == Colors.White
                && caption.Effect is DropShadowEffect { ShadowDepth: 0, Color: var outline } && outline == Colors.Black,
                "Default dialogue must use white ink with a dark outline on a dark qualified fill.");
            Require(ReferenceEquals(captionBorder.Background, Brushes.Transparent),
                "A qualified color caption must not repaint the full rectangular source mask.");
            var cover = children.Single(b => b.Child is null && b.Tag is int);
            double scale = PresentationSource.FromVisual(overlay)!.CompositionTarget!.TransformFromDevice.M11;
            Require(cover.Width < 52 * scale && cover.Height < 132 * scale,
                "A qualified color cover must replace only the inferred lettering footprint.");

            var emphasis = CaptionStyles.Resolve(new CaptionStyleOptions(CaptionRole.Emphasis),
                new[] { "Leelawadee UI" });
            overlay.Render(new Drawing.Rectangle(0, 0, width, height),
                new[] { new TextRegion("縦書き", new Drawing.Rectangle(280, 90, 40, 120), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                new[] { "นี่คือคำแปล" }, SubtitleStyle.Overwrite, 6, frame, captionStyle: emphasis);
            overlay.UpdateLayout();
            caption = (TextBlock)((Canvas)overlay.Content).Children.OfType<Border>()
                .Single(b => b.Child is TextBlock).Child;
            Require(caption.FontWeight == FontWeights.Bold
                && caption.Foreground is SolidColorBrush { Color: var emphasisColor } && emphasisColor == Colors.White
                && caption.Effect is DropShadowEffect { ShadowDepth: 1 },
                "The live renderer must apply the emphasis preset and invalidate its caption cache.");

            var custom = emphasis with { Foreground = Colors.Coral, Effect = CaptionEffect.None };
            overlay.Render(new Drawing.Rectangle(0, 0, width, height),
                new[] { new TextRegion("source", new Drawing.Rectangle(280, 90, 40, 120), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                new[] { "Custom caption" }, SubtitleStyle.Overwrite, 6, frame, captionStyle: custom);
            caption = (TextBlock)((Canvas)overlay.Content).Children.OfType<Border>()
                .Single(border => border.Child is TextBlock).Child;
            Require(caption.Foreground is SolidColorBrush { Color: var customColor } && customColor == Colors.Coral
                && caption.FontWeight == FontWeights.Bold && caption.Effect is null,
                "Dark-fill contrast must retain explicit nonblack color, weight, and effect choices.");
            var plainStyle = emphasis with { Role = CaptionRole.Dialogue, Choices = new CaptionStyleOptions(), Weight = FontWeights.Normal,
                Foreground = Colors.White, Effect = CaptionEffect.Outline, EffectColor = Colors.Black, SourceForegroundQualified = true };
            var richStyle = plainStyle with { Gradient = (Colors.Yellow, Colors.Red), EffectRatio = .12 };
            TextBlock RenderStyled(CaptionStyleProfile styled)
            {
                overlay.Render(new Drawing.Rectangle(0, 0, width, height),
                    new[] { new TextRegion("縦書き", new Drawing.Rectangle(280, 90, 40, 120), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                    new[] { "ที่นี่คือคำแปล" }, SubtitleStyle.Overwrite, 6, frame, captionStyle: styled);
                overlay.UpdateLayout();
                return (TextBlock)((Canvas)overlay.Content).Children.OfType<Border>().Single(border => border.Child is TextBlock).Child;
            }
            var plainCaption = RenderStyled(plainStyle);
            var richCaption = RenderStyled(richStyle);
            Require(plainCaption.Padding == new Thickness(0) && plainCaption.Foreground is SolidColorBrush,
                "A caption without measured effects keeps its established bounds and solid fill.");
            Require(richCaption.Foreground is LinearGradientBrush { GradientStops.Count: 2 }
                && richCaption.Effect is DropShadowEffect { BlurRadius: > 2 } glow
                && richCaption.Padding.Left >= Math.Ceiling(glow.BlurRadius)
                && richCaption.DesiredSize.Height >= plainCaption.DesiredSize.Height + 2 * Math.Ceiling(glow.BlurRadius) - 0.5,
                "A qualified gradient and measured halo paint a gradient fill and reserve the whole glow in the fitted block.");
            var lockedRich = RenderStyled(richStyle with { Choices = new CaptionStyleOptions(CaptionRole.Dialogue, null, null, "#FF0066CC", CaptionEffect.None),
                Effect = CaptionEffect.None, Foreground = Color.FromRgb(0, 102, 204) });
            Require(lockedRich.Foreground is SolidColorBrush && lockedRich.Effect is null && lockedRich.Padding == new Thickness(0),
                "Explicit foreground and no-effect choices remove the gradient, glow and its padding.");

            using var cancelled = new System.Threading.CancellationTokenSource();
            cancelled.Cancel();
            bool cancellationObserved = false;
            try
            {
                overlay.Render(new Drawing.Rectangle(0, 0, width, height),
                    new[] { new TextRegion("縦書き", new Drawing.Rectangle(280, 90, 40, 120), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                    new[] { "นี่คือคำแปล" }, SubtitleStyle.Overwrite, 6, frame,
                    cancellationToken: cancelled.Token);
            }
            catch (OperationCanceledException) { cancellationObserved = true; }
            Require(cancellationObserved,
                "The live renderer must pass cancellation through bounded source-cover work.");

            var artworkPixels = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int offset = (y * width + x) * 4;
                    artworkPixels[offset] = 170;
                    artworkPixels[offset + 1] = 178;
                    artworkPixels[offset + 2] = 224;
                    artworkPixels[offset + 3] = 255;
                }
            var sourceMask = new Drawing.Rectangle(274, 84, 52, 132);
            for (int y = sourceMask.Top; y < sourceMask.Bottom; y++)
                for (int x = sourceMask.Left; x < sourceMask.Right; x++)
                {
                    int offset = (y * width + x) * 4;
                    artworkPixels[offset] = 81; artworkPixels[offset + 1] = 32;
                    artworkPixels[offset + 2] = 176; artworkPixels[offset + 3] = 255;
                }
            for (int x = 287; x <= 311; x += 12)
                for (int y = 98; y < 202; y++)
                    for (int stroke = 0; stroke < 3; stroke++)
                    {
                        int offset = (y * width + x + stroke) * 4;
                        artworkPixels[offset] = artworkPixels[offset + 1] = artworkPixels[offset + 2] = 245;
                    }
            var artworkFrame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            artworkFrame.WritePixels(new Int32Rect(0, 0, width, height), artworkPixels, width * 4, 0);
            artworkFrame.Freeze();
            var connectorPixels = (byte[])pixels.Clone();
            for (int x = 1; x < width; x += 2)
                for (int y = 0; y < height; y++)
                    if (!sourceMask.Contains(x, y))
                    {
                        int offset = (y * width + x) * 4;
                        connectorPixels[offset] = connectorPixels[offset + 1] = connectorPixels[offset + 2] = 0;
                    }
            var connectorFrame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            connectorFrame.WritePixels(new Int32Rect(0, 0, width, height), connectorPixels, width * 4, 0);
            connectorFrame.Freeze();
            var protectedOverlay = new SubtitleOverlay();
            try
            {
                Require(Rejects(artworkFrame),
                    "A qualified color cover must not authorize caption text over uniform surrounding artwork.");
                Require(Rejects(connectorFrame),
                    "A qualified color cover must not authorize caption text across one-pixel panel or chart lines.");

                bool Rejects(BitmapSource candidateFrame)
                {
                    protectedOverlay.Render(new Drawing.Rectangle(0, 0, width, height),
                            new[] { new TextRegion("縦書き", new Drawing.Rectangle(280, 90, 40, 120), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                            new[] { "นี่คือคำแปลยาวที่ต้องวางนอกกรอบข้อความเดิมบนหน้าการ์ตูน" },
                            SubtitleStyle.Overwrite, 6, candidateFrame, japaneseToThai: true);
                    return protectedOverlay.Outcomes.Single().Placement == "layout-failed"
                        && ((Canvas)protectedOverlay.Content).Children.Count == 0;
                }
            }
            finally { protectedOverlay.Close(); }

            var paddedPixels = new byte[width * height * 4];
            for (int offset = 0; offset < paddedPixels.Length; offset += 4)
            {
                paddedPixels[offset] = 81; paddedPixels[offset + 1] = 32;
                paddedPixels[offset + 2] = 176; paddedPixels[offset + 3] = 255;
            }
            for (int x = 250; x <= 340; x += 30)
                for (int y = 124; y < 147; y++)
                    for (int stroke = 0; stroke < 3; stroke++)
                    {
                        int offset = (y * width + x + stroke) * 4;
                        paddedPixels[offset] = paddedPixels[offset + 1] = paddedPixels[offset + 2] = 245;
                    }
            for (int x = 214; x < 386; x++)
                foreach (int y in new[] { 115, 154 })
                {
                    int offset = (y * width + x) * 4;
                    paddedPixels[offset] = paddedPixels[offset + 1] = paddedPixels[offset + 2] = 0;
                }
            var paddedArtworkFrame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            paddedArtworkFrame.WritePixels(new Int32Rect(0, 0, width, height), paddedPixels, width * 4, 0);
            paddedArtworkFrame.Freeze();
            var paddedOverlay = new SubtitleOverlay();
            try
            {
                paddedOverlay.Render(new Drawing.Rectangle(0, 0, width, height),
                        new[] { new TextRegion("横書き", new Drawing.Rectangle(220, 120, 160, 30), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                        new[] { "นี่คือคำแปลยาวสำหรับกรอบข้อความแนวนอนบนหน้าการ์ตูน" },
                        SubtitleStyle.Overwrite, 6, paddedArtworkFrame, japaneseToThai: true);
                Require(paddedOverlay.Outcomes.Single().Placement == "layout-failed" && ((Canvas)paddedOverlay.Content).Children.Count == 0,
                    "Cover padding must not authorize captions across one-pixel artwork outside the source footprint.");
            }
            finally { paddedOverlay.Close(); }
        }
        finally { overlay.Close(); }
        Console.WriteLine("Colored manga overwrite rendering passed.");
    }

    private static void CheckLayeredReadability()
    {
        const int width = 600, height = 300;
        var overlay = new SubtitleOverlay();
        try
        {
            foreach (var (ground, role, initial, expected) in new[] {
                (Colors.Black, CaptionRole.Dialogue, Colors.Black, Colors.White),
                (Colors.White, CaptionRole.Emphasis, Colors.White, Colors.Black) })
            {
                var pixels = new byte[width * height * 4];
                for (int at = 0; at < pixels.Length; at += 4)
                { pixels[at] = ground.B; pixels[at + 1] = ground.G; pixels[at + 2] = ground.R; pixels[at + 3] = 255; }
                var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
                frame.Freeze();
                var regions = new[] { new TextRegion("見出し", new Drawing.Rectangle(250, 110, 100, 60),
                    TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
                    MembershipConfidence: PassageMembershipConfidence.Confirmed) };
                var targets = new[] { "คำแปล" };
                var evidence = new SourceStyleEvidence?[] { new(Role: LetteringRole.Title) };
                var selected = CaptionStyles.Resolve(new CaptionStyleOptions(role), new[] { "Leelawadee UI" })
                    with { AutoStyling = true, Foreground = initial };
                var resolved = CaptionStyles.FromSource(selected, evidence[0]);
                var prepared = new PreparedCaptionStyles(evidence, new[] { resolved }, new[] { "body" },
                    new[] { CaptionHierarchy.Body }, targets);
                overlay.RenderPrepared(new Drawing.Rectangle(0, 0, width, height), regions, targets,
                    SubtitleStyle.Overwrite, evidence, 6, frame, japaneseToThai: true,
                    captionStyle: selected, preparedCaptions: prepared);
                overlay.UpdateLayout();
                var caption = ((Canvas)overlay.Content).Children.OfType<Border>()
                    .Where(border => border.Child is OutlinedTextBlock).Select(border => (OutlinedTextBlock)border.Child).Single();
                var layers = Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(caption))
                    .Select(index => VisualTreeHelper.GetChild(caption, index)).OfType<ContainerVisual>().Single();
                var fills = Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(layers))
                    .Select(index => VisualTreeHelper.GetChild(layers, index)).OfType<DrawingVisual>()
                    .SelectMany(visual => visual.Drawing.Children.OfType<GeometryDrawing>())
                    .Select(drawing => drawing.Brush).OfType<SolidColorBrush>();
                Require(caption.Foreground is SolidColorBrush actual && actual.Color == expected
                    && caption.Paint is { Start: var painted } && painted == expected
                    && fills.Any(fill => fill.Color == expected),
                    $"Layered {role} on {ground} must paint literal {expected}: foreground={caption.Foreground}, paint={caption.Paint?.Start}, drawn={string.Join(',', fills.Select(fill => fill.Color))}.");
            }
        }
        finally { overlay.Close(); }
    }

    private static void CheckLargeMaskGradient()
    {
        const int width = 280, height = 360;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 4;
                byte shade = (byte)(80 + y / 2);
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = shade;
                pixels[offset + 3] = 255;
            }
        var mask = new Drawing.Rectangle(40, 60, 200, 200);
        var brush = SubtitleOverlay.MaskBrush(mask, new Drawing.Rectangle(0, 0, width, height), pixels);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
            drawing.DrawRectangle(brush, null, new Rect(0, 0, mask.Width, mask.Height));
        var rendered = new RenderTargetBitmap(mask.Width, mask.Height, 96, 96, PixelFormats.Pbgra32);
        rendered.Render(visual);
        var actual = new byte[mask.Width * mask.Height * 4];
        rendered.CopyPixels(actual, mask.Width * 4, 0);
        foreach (int y in new[] { 40, 100, 160 })
        {
            int shade = actual[(y * mask.Width + mask.Width / 2) * 4];
            int expected = 80 + (mask.Top + y) / 2;
            Require(Math.Abs(shade - expected) <= 12,
                $"A large source mask must follow the page gradient, not repeat an adjacent strip (y={y}: {shade} vs {expected}).");
        }
        Array.Fill(pixels, (byte)40);
        for (int offset = 3; offset < pixels.Length; offset += 4) pixels[offset] = 255;
        Require(SubtitleOverlay.ForegroundBrush(SubtitleOverlay.MaskBrush(mask,
            new Drawing.Rectangle(0, 0, width, height), pixels)) == Brushes.White,
            "Dark reconstructed page backgrounds need white translation text.");

        Array.Fill(pixels, (byte)255);
        for (int offset = 3; offset < pixels.Length; offset += 4) pixels[offset] = 255;
        for (int y = 96; y < 120; y++)
            for (int x = mask.Left - 14; x < mask.Left - 2; x++)
            {
                int offset = (y * width + x) * 4;
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = 0;
            }
        brush = SubtitleOverlay.MaskBrush(mask, new Drawing.Rectangle(0, 0, width, height), pixels);
        visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
            drawing.DrawRectangle(brush, null, new Rect(0, 0, mask.Width, mask.Height));
        rendered = new RenderTargetBitmap(mask.Width, mask.Height, 96, 96, PixelFormats.Pbgra32);
        rendered.Render(visual);
        rendered.CopyPixels(actual, mask.Width * 4, 0);
        Require(actual[((108 - mask.Top) * mask.Width + 1) * 4] >= 240,
            "A single dark edge outlier must not smear across an otherwise white speech bubble.");
        using (var cancelled = new System.Threading.CancellationTokenSource())
        {
            cancelled.Cancel();
            bool observed = false;
            try { SubtitleOverlay.MaskBrush(mask, new Drawing.Rectangle(0, 0, width, height), pixels, cancelled.Token); }
            catch (OperationCanceledException) { observed = true; }
            Require(observed, "Legacy monochrome cover construction must observe cancellation.");
        }
        const int oversizedWidth = 1001, oversizedHeight = 1000;
        bool budgetObserved = false;
        try
        {
            SubtitleOverlay.MaskBrush(new Drawing.Rectangle(0, 0, oversizedWidth, oversizedHeight),
                new Drawing.Rectangle(0, 0, oversizedWidth, oversizedHeight),
                new byte[oversizedWidth * oversizedHeight * 4]);
        }
        catch (SubtitleLayoutException) { budgetObserved = true; }
        Require(budgetObserved, "Legacy monochrome covers must share the bounded source-cover pixel budget.");
        Console.WriteLine("Large mask background tracks the page gradient.");
    }

    private static void CheckGradientOverwrite()
    {
        const int width = 600, height = 300;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 4;
                pixels[offset] = (byte)(80 + y * 20 / (height - 1));
                pixels[offset + 1] = (byte)(40 + y * 30 / (height - 1));
                pixels[offset + 2] = (byte)(160 + y * 40 / (height - 1));
                pixels[offset + 3] = 255;
            }
        for (int x = 287; x <= 311; x += 12)
            for (int y = 98; y < 202; y++)
                for (int stroke = 0; stroke < 3; stroke++)
                {
                    int offset = (y * width + x + stroke) * 4;
                    pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = 245;
                }
        var frame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        frame.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
        frame.Freeze();
        var overlay = new SubtitleOverlay();
        try
        {
            overlay.Render(new Drawing.Rectangle(0, 0, width, height),
                new[] { new TextRegion("縦書き", new Drawing.Rectangle(280, 90, 40, 120), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                new[] { "นี่คือคำแปล" }, SubtitleStyle.Overwrite, 6, frame);
            var children = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
            Require(ReferenceEquals(children.Single(child => child.Child is TextBlock).Background, Brushes.Transparent)
                && children.Single(child => child.Child is null).Width < 52,
                "A qualified smooth gradient must use the footprint-only live cover and transparent caption.");
        }
        finally { overlay.Close(); }
        Console.WriteLine("Gradient manga overwrite rendering passed.");
    }

    private static void CheckTexturedOverwrite()
    {
        const int width = 600, height = 300;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 4;
                bool stripe = x % 12 < 6;
                pixels[offset] = stripe ? (byte)81 : (byte)0;
                pixels[offset + 1] = stripe ? (byte)32 : (byte)0;
                pixels[offset + 2] = stripe ? (byte)176 : (byte)0;
                pixels[offset + 3] = 255;
            }
        var frame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        frame.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
        frame.Freeze();
        var overlay = new SubtitleOverlay();
        try
        {
                overlay.Render(new Drawing.Rectangle(0, 0, width, height),
                    new[] {
                        new TextRegion("縦書き", new Drawing.Rectangle(280, 90, 40, 120), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed),
                        new TextRegion("本文", new Drawing.Rectangle(340, 90, 40, 120), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)
                    },
                    new[] { "นี่คือคำแปล", "ข้อความ" }, SubtitleStyle.Overwrite, 6, frame);
            Require(overlay.Outcomes.Count == 2 && overlay.Outcomes.All(outcome => outcome.Placement == "layout-failed")
                && ((Canvas)overlay.Content).Children.Count == 0,
                "Detailed artwork without a qualified readable container must remain visible.");
        }
        finally { overlay.Close(); }
        Console.WriteLine("Textured manga readable-failure fallback passed.");
    }

    private static void CheckUnsafeMarginFallback()
    {
        const int width = 600, height = 500;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 4;
                byte value = x < 200 || x >= 400 ? (byte)112 : (byte)((x + y) % 2 == 0 ? 170 : 230);
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = value;
                pixels[offset + 3] = 255;
            }
        for (int x = 0; x < width; x++)
        {
            int offset = (201 * width + x) * 4;
            pixels[offset] = 20; pixels[offset + 1] = 30; pixels[offset + 2] = 180;
        }
        var frame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        frame.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
        frame.Freeze();
        var overlay = new SubtitleOverlay();
        try
        {
            overlay.Render(new Drawing.Rectangle(0, 0, width, height),
                    new[] { new TextRegion("本文", new Drawing.Rectangle(290, 60, 20, 20), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                    new[] { string.Join(" ", Enumerable.Repeat("สวัสดี", 40)) },
                    SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            Require(overlay.Outcomes.Single().Placement == "layout-failed" && ((Canvas)overlay.Content).Children.Count == 0,
                "A thin connector missed by the coarse margin scan must keep the margin source visible.");
        }
        finally { overlay.Close(); }
        Console.WriteLine("Unsafe margin connector fallback passed.");
    }

    private static void CheckDenseMarginFallback(bool emphasisOnly = false)
    {
        const int width = 1000, height = 700;
        var pixels = new byte[width * height * 4];
        var regions = new System.Collections.Generic.List<TextRegion>();
        var translations = new System.Collections.Generic.List<string>();
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 4;
                byte value = x < 280 || x >= 720 ? (byte)112 : (byte)(175 + (x + y) % 55);
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = value;
                pixels[offset + 3] = 255;
            }
        for (int row = 0; row < 8; row++)
            for (int column = 0; column < 3; column++)
            {
                int x = 310 + column * 130, y = 42 + row * 80;
                regions.Add(new TextRegion("original", new Drawing.Rectangle(x, y, 50, 50), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed));
                int index = row * 3 + column;
                int repeats = index switch { 5 => 24, 8 => 23, 12 => 22, 16 or 20 => 15, _ => 2 };
                translations.Add(index == 0
                    ? "\u65e5\u672c\u8a9e \u0e2a\u0e27\u0e31\u0e2a\u0e14\u0e35"
                    : string.Join(" ", Enumerable.Repeat("\u0e2a\u0e27\u0e31\u0e2a\u0e14\u0e35", repeats)));
                for (int py = y - 10; py < y + 60; py++)
                    for (int px = x - 20; px < x + 70; px++)
                    {
                        int offset = (py * width + px) * 4;
                        pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = 255;
                    }
                for (int py = y + 17; py < y + 33; py++)
                    for (int px = x + 10; px < x + 40; px++)
                    {
                        int offset = (py * width + px) * 4;
                        pixels[offset] = 0; pixels[offset + 1] = 100; pixels[offset + 2] = 0;
                    }
            }
        var frame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        frame.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
        frame.Freeze();
        var screen = Forms.Screen.PrimaryScreen!.Bounds;
        var capture = new Drawing.Rectangle(screen.Left + 40, screen.Top + 40, width, height);
        var fixture = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, Topmost = true, Content = new Image { Source = frame, Stretch = Stretch.Fill } };
        var overlay = new SubtitleOverlay();
        try
        {
            fixture.Show();
            var handle = new WindowInteropHelper(fixture).Handle;
            SetWindowPos(handle, nint.Zero, capture.X, capture.Y, width, height, 0x0010);
            Pump(Application.Current);
            overlay.Render(capture, regions, new string[regions.Count], SubtitleStyle.Overwrite, 6, frame,
                japaneseToThai: true, allowMissingTranslations: true);
            Require(((Canvas)overlay.Content).Children.Count == 0,
                "Untranslated manga text must remain visible over the live page.");
            overlay.Render(capture, regions, translations, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            Pump(Application.Current);
            if (emphasisOnly)
            {
                var localVisuals = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
                var initialOverflowTags = localVisuals.Where(border => border.Uid == "association-badge").Select(border => (int)border.Tag).ToHashSet();
                int localIndex = (int)localVisuals.First(border => border.Child is TextBlock && !initialOverflowTags.Contains((int)border.Tag)
                    && (int)border.Tag != 0).Tag;
                var profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions());
                var evidence = new SourceStyleEvidence?[regions.Count];
                var mapped = new System.Collections.Generic.IReadOnlyList<EmphasisSpan>?[regions.Count];
                const string word = "\u0e2a\u0e27\u0e31\u0e2a\u0e14\u0e35";
                mapped[localIndex] = new[] { new EmphasisSpan("original", word, 0, Colors.DeepPink) };
                var prepared = new PreparedCaptionStyles(evidence, Enumerable.Repeat(profile, regions.Count).ToArray(),
                    Enumerable.Repeat("body", regions.Count).ToArray(), Enumerable.Repeat(CaptionHierarchy.Body, regions.Count).ToArray(),
                    translations.ToArray()) { Emphasis = mapped };
                overlay.RenderPrepared(capture, regions, translations, SubtitleStyle.Overwrite, evidence, 6, frame,
                    japaneseToThai: true, captionStyle: profile, preparedCaptions: prepared, schedulePreparation: false);
                var mixed = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
                Require(mixed.Any(border => border.Uid == "association-badge"),
                    "The accent regression must exercise the successful margin fallback path.");
                var localText = (TextBlock)mixed.Single(border => Equals(border.Tag, localIndex) && border.Child is TextBlock).Child;
                Require(localText.TextEffects?.Any(effect => effect.Foreground is SolidColorBrush brush && brush.Color == Colors.DeepPink) == true,
                    "A mapped local accent must survive when another caption uses a margin.");
                // The live styled-margin failure recorded the right coordinates while arranging every border at (0,0).
                var painted = profile with { Paint = new CaptionPaint(Colors.Black, null, null, 0, null, null, null, null, null) };
                prepared = prepared with { Profiles = Enumerable.Repeat(painted, regions.Count).ToArray(),
                    LayoutProfiles = Enumerable.Repeat(profile, regions.Count).ToArray() };
                overlay.RenderPrepared(capture, regions, translations, SubtitleStyle.Overwrite, evidence, 6, frame,
                    japaneseToThai: true, captionStyle: profile, preparedCaptions: prepared, schedulePreparation: false);
                overlay.ValidateCaptionBounds();
                Console.WriteLine("PASS mixed local and margin mapped accent.");
                return;
            }
            var marginsField = typeof(SubtitleOverlay).GetField("plainMargins",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var cachedMargins = (Drawing.Rectangle[]?)marginsField.GetValue(overlay);
            var cachedCaptionVisuals = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Where(border => border.Child is TextBlock).ToDictionary(
                    border => ((int)border.Tag, border.Uid), border => border);
            overlay.Render(capture, regions, translations, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            Require(cachedMargins is not null && ReferenceEquals(cachedMargins, marginsField.GetValue(overlay)),
                "An unchanged frozen manga frame must reuse its plain-margin scan.");
            Require(((Canvas)overlay.Content).Children.OfType<Border>()
                .Where(border => border.Child is TextBlock).All(border =>
                    ReferenceEquals(cachedCaptionVisuals[((int)border.Tag, border.Uid)], border)),
                "An unchanged dense page must reuse local captions, margin captions, and their badges.");

            overlay.Render(capture, regions, translations, SubtitleStyle.Overwrite, 7, frame, japaneseToThai: true);
            var paddedMargins = (Drawing.Rectangle[]?)marginsField.GetValue(overlay);
            Require(paddedMargins is not null && !ReferenceEquals(cachedMargins, paddedMargins),
                "Changed cover padding must revalidate available margin space.");

            overlay.Render(capture, regions, translations, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var regionBaseline = (Drawing.Rectangle[]?)marginsField.GetValue(overlay);
            var originalRegion = regions[5];
            regions[5] = originalRegion with { Bounds = new Drawing.Rectangle(
                originalRegion.Bounds.X + 1, originalRegion.Bounds.Y, originalRegion.Bounds.Width, originalRegion.Bounds.Height) };
            overlay.Render(capture, regions, translations, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var movedMargins = (Drawing.Rectangle[]?)marginsField.GetValue(overlay);
            Require(regionBaseline is not null && movedMargins is not null
                && !ReferenceEquals(regionBaseline, movedMargins),
                "Changed region geometry must invalidate the plain-margin scan.");
            regions[5] = originalRegion;

            overlay.Render(capture, regions, translations, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var captureBaseline = (Drawing.Rectangle[]?)marginsField.GetValue(overlay);
            var shiftedCapture = new Drawing.Rectangle(capture.X + 1, capture.Y, capture.Width, capture.Height);
            overlay.Render(shiftedCapture, regions, translations, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var shiftedMargins = (Drawing.Rectangle[]?)marginsField.GetValue(overlay);
            Require(captureBaseline is not null && shiftedMargins is not null
                && !ReferenceEquals(captureBaseline, shiftedMargins),
                "Changed capture bounds must invalidate the plain-margin scan.");

            overlay.Render(capture, regions, translations, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var frameBaseline = (Drawing.Rectangle[]?)marginsField.GetValue(overlay);
            var otherFrame = (BitmapSource)frame.Clone();
            otherFrame.Freeze();
            overlay.Render(capture, regions, translations, SubtitleStyle.Overwrite, 6, otherFrame, japaneseToThai: true);
            Require(frameBaseline is not null && ReferenceEquals(frameBaseline, marginsField.GetValue(overlay)),
                "A separately captured but pixel-identical frozen frame must reuse the plain-margin scan.");
            var changedFrame = (WriteableBitmap)frame.Clone();
            changedFrame.WritePixels(new Int32Rect(0, 0, 1, 1), new byte[] { 113, 113, 113, 255 }, 4, 0);
            changedFrame.Freeze();
            overlay.Render(capture, regions, translations, SubtitleStyle.Overwrite, 6, changedFrame, japaneseToThai: true);
            var changedFrameMargins = (Drawing.Rectangle[]?)marginsField.GetValue(overlay);
            Require(changedFrameMargins is not null && !ReferenceEquals(frameBaseline, changedFrameMargins),
                "A pixel-changed frozen frame must invalidate the plain-margin scan.");

            overlay.Render(capture, regions, translations, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var mutableFrame = (BitmapSource)frame.Clone();
            overlay.Render(capture, regions, translations, SubtitleStyle.Overwrite, 6, mutableFrame, japaneseToThai: true);
            Require(marginsField.GetValue(overlay) is null,
                "A mutable frame must not retain a plain-margin scan.");
            overlay.Render(capture, regions, translations, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            Pump(Application.Current);
            Console.WriteLine("Frozen Thai margin scans reuse only exact frame geometry.");
            var allBorders = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
            var captions = allBorders.Where(border => border.Tag is int && border.Uid != "association-badge"
                && border.Child is TextBlock).ToArray();
            Require(captions.Length == translations.Count, "Dense fallback must preserve every Thai translation.");
            double deviceScale = PresentationSource.FromVisual(overlay)!.CompositionTarget!.TransformFromDevice.M11;
            var desktopBounds = Forms.SystemInformation.VirtualScreen;
            Drawing.Rectangle VisualBounds(Border border) => new(
                (int)Math.Round(Canvas.GetLeft(border) / deviceScale + desktopBounds.Left),
                (int)Math.Round(Canvas.GetTop(border) / deviceScale + desktopBounds.Top),
                (int)Math.Round(border.Width / deviceScale), (int)Math.Round(border.Height / deviceScale));
            Require(allBorders.All(border => capture.Contains(VisualBounds(border))),
                "Dense source covers, captions, and association badges must stay inside the capture target.");
            Require(captions.Select((caption, index) => (caption, index)).All(item =>
                captions.Skip(item.index + 1).All(other => !VisualBounds(item.caption).IntersectsWith(VisualBounds(other)))),
                "Dense local and margin captions must not collide.");
            var badges = allBorders.Where(border => border.Uid == "association-badge").ToArray();
            var overflowTags = badges.Select(badge => (int)badge.Tag).ToHashSet();
            var overflowCaptions = captions.Where(border => overflowTags.Contains((int)border.Tag)).ToArray();
            var marginXs = overflowCaptions.Select(border => Math.Round(Canvas.GetLeft(border), 1)).Distinct().ToArray();
            var localMarginXs = marginXs.Select(x => x / deviceScale + Forms.SystemInformation.VirtualScreen.Left - capture.Left).ToArray();
            var inPage = captions.Single(border => (int)border.Tag == 0);
            double inPageX = Canvas.GetLeft(inPage) / deviceScale + Forms.SystemInformation.VirtualScreen.Left - capture.Left;
            Require(inPageX >= 280 && inPageX < 720 && badges.Length > 0 && badges.Length < translations.Count
                && overflowCaptions.All(border => {
                    double x = Canvas.GetLeft(border) / deviceScale + Forms.SystemInformation.VirtualScreen.Left - capture.Left;
                    return x < 280 || x >= 720;
                }), "Short Thai translations must stay on the page while only overflow uses plain margins.");
            if (marginXs.Length == 2)
                Require(localMarginXs[0] >= 720 && localMarginXs[1] < 280,
                    "Reading order must continue from the right margin into the left margin.");
            Require(captions.All(border => ((TextBlock)border.Child).FontSize >= 16)
                && overflowCaptions.All(border => border.Background is SolidColorBrush { Color: var fill }
                    && fill == Colors.White && ((TextBlock)border.Child).Foreground is SolidColorBrush { Color: var ink }
                    && ink == Colors.Black),
                "This dense fixture must retain 16-DIP captions and opaque black-on-white margin cards.");
            Require(captions.Select(border => (TextBlock)border.Child).All(text => text.Text.All(character =>
                character is not (>= '\u3040' and <= '\u30ff') and not (>= '\u3400' and <= '\u9fff'))),
                "Mixed model output must not expose Japanese in the fallback margin.");
            Require(badges.Length == overflowCaptions.Length && badges.All(badge => overflowCaptions.Any(caption =>
                Equals(caption.Tag, badge.Tag) && ((TextBlock)caption.Child).Text.StartsWith(
                    ((TextBlock)badge.Child).Text + ". ", StringComparison.Ordinal))),
                "Each overflow source mask must have a number matching its margin caption.");
            var desktop = Forms.SystemInformation.VirtualScreen;
            var transform = PresentationSource.FromVisual(overlay)!.CompositionTarget!.TransformFromDevice;
            var overlayBitmap = new RenderTargetBitmap(desktop.Width, desktop.Height,
                96 / transform.M11, 96 / transform.M22, PixelFormats.Pbgra32);
            overlayBitmap.Render(overlay);
            var compositeVisual = new DrawingVisual();
            using (var drawing = compositeVisual.RenderOpen())
            {
                drawing.DrawImage(frame, new Rect(0, 0, width, height));
                drawing.DrawImage(overlayBitmap,
                    new Rect(desktop.X - capture.X, desktop.Y - capture.Y, desktop.Width, desktop.Height));
            }
            var preview = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            preview.Render(compositeVisual);
            var compositePixels = new byte[width * height * 4];
            preview.CopyPixels(compositePixels, width * 4, 0);
            Require(CountGreen(compositePixels) == 0, "Dense fallback must cover all original Japanese source pixels.");
            int artOffset = (380 * width + 400) * 4;
            Require(compositePixels[artOffset] == pixels[artOffset]
                && compositePixels[artOffset + 1] == pixels[artOffset + 1]
                && compositePixels[artOffset + 2] == pixels[artOffset + 2],
                "Dense fallback must leave manga artwork outside source masks unchanged.");
            Directory.CreateDirectory(".cache/diagnostics");
            using var stream = File.Create(".cache/diagnostics/dense-margin-fallback.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(preview));
            encoder.Save(stream);
            overlay.ShiftVertical(24, Enumerable.Range(1, regions.Count - 1).ToArray());
            var scrolledBorders = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
            Require(scrolledBorders.Count(border => border.Uid == "association-badge") == badges.Length
                && scrolledBorders.Where(border => border.Uid == "association-badge").All(badge => scrolledBorders.Any(caption =>
                    Equals(caption.Tag, badge.Tag) && caption.Uid != "association-badge"
                    && caption.Child is TextBlock text && text.Text.StartsWith(
                        ((TextBlock)badge.Child).Text + ". ", StringComparison.Ordinal))),
                "Source numbers must remain paired with margin captions while the page scrolls.");
            var narrowRegions = regions.Select(region => region with {
                Bounds = new Drawing.Rectangle(region.Bounds.X, region.Bounds.Y, region.Bounds.Width, 10)
            }).ToArray();
            overlay.Render(capture, narrowRegions, translations, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var allMargin = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
            var allMarginCaptions = allMargin.Where(border => border.Tag is int && border.Uid != "association-badge"
                && border.Child is TextBlock).ToArray();
            Require(allMarginCaptions.Length == translations.Count && allMarginCaptions.All(border => {
                    double x = Canvas.GetLeft(border) / deviceScale + Forms.SystemInformation.VirtualScreen.Left - capture.Left;
                    return x < 280 || x >= 720;
                }) && allMargin.Count(border => border.Uid == "association-badge") == translations.Count,
                "A dense page with no in-place fits must keep every translation in the margins.");
            Console.WriteLine("Dense Thai side-margin fallback passed: .cache/diagnostics/dense-margin-fallback.png");
        }
        finally { overlay.Close(); fixture.Close(); }
    }

    // Forced label shapes on a family tree: a name that fits in up to three lines stays horizontal; one that breaks into
    // four or more stacks one syllable per line; a name
    // whose stack would outgrow its short frame turns 90°; a short line in a small balloon ("くそ") stays horizontal.
    private static void CheckForcedLabels()
    {
        foreach (var (name, expected) in new[] {
                     ("นากาดาโนอิราสุเมะ", "นา|กา|ดา|โน|อิ|รา|สุ|เมะ"), ("ดานิชิ", "ดา|นิ|ชิ"), ("อาริคโบเค", "อา|ริค|โบ|เค"),
                     ("กูยุค", "กู|ยุค"), ("มองเค", "มอง|เค"), ("กษัตริย์แห่งดานิชิ", "กษัต|ริย์|แห่ง|ดา|นิ|ชิ"),
                     ("ราชแห่งวันลีขาว", "ราช|แห่ง|วัน|ลี|ขาว"), ("คนดี", "คน|ดี"), ("ท่านโอโฮ", "ท่าน|โอ|โฮ"),
                     ("ใจชอบ", "ใจ|ชอบ"), ("ไม่มี", "ไม่|มี"), ("ทำตาม", "ทำ|ตาม") })
            Require(string.Join("|", SubtitleOverlay.ThaiSyllables(name)) == expected,
                $"{name} must split into spoken syllables {expected}, got {string.Join("|", SubtitleOverlay.ThaiSyllables(name))}.");
        const int width = 900, height = 600;
        var pixels = new byte[width * height * 4];
        var frames = new[] { (Left: 400, Width: 64, Bottom: 420), (Left: 470, Width: 64, Bottom: 420), (Left: 540, Width: 50, Bottom: 340), (Left: 596, Width: 64, Bottom: 420) };
        bool Ink(int x, int y)
        {
            foreach (var (left, frameWidth, bottom) in frames)
            {
                bool inFrame = x >= left && x < left + frameWidth && y >= 180 && y < bottom;
                if (inFrame && (x < left + 3 || x >= left + frameWidth - 3 || y < 183 || y >= bottom - 3)) return true;
                if (inFrame && x >= left + 8 && x < left + frameWidth - 8 && y >= 196 && y < bottom - 16 && (y - 196) % 22 < 4) return true;
            }
            if (x is >= 690 and < 710 && y is >= 275 and < 325 && (y - 275) % 22 < 4) return true;
            return false;
        }
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 4;
                double dx = (x - 700) / 32.0, dy = (y - 300) / 48.0;
                byte shade = Ink(x, y) ? (byte)0 : x >= 600 && dx * dx + dy * dy > 1 ? (byte)150 : (byte)240;
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = shade;
                pixels[offset + 3] = 255;
            }
        var frame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        frame.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
        frame.Freeze();
        TextRegion Region(string text, Drawing.Rectangle bounds) => new(text, bounds, TextCompleteness: SourceCompleteness.Complete,
            MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed);
        var overlay = new SubtitleOverlay();
        try
        {
            overlay.Render(new Drawing.Rectangle(0, 0, width, height),
                new[] { Region("アリクボケ", new(408, 194, 48, 210)), Region("ラジャ", new(478, 194, 48, 210)),
                    Region("シキミヒルスクニシユ", new(552, 194, 26, 130)), Region("くそ", new(686, 272, 28, 56)), Region("グユク", new(604, 194, 48, 210)) },
                new[] { "อาริคโบเค", "ราชแห่งวันลีขาว", "ชิกิมิฮิรุสุคุนิชิยุ", "บ้าเอ๊ย", "กูยุค" }, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true,
                captionStyle: CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto)));
            var captions = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Where(border => border.Child is TextBlock && border.Uid != "association-badge").ToDictionary(border => (int)border.Tag);
            string Shape(int index) => $"{captions[index].Uid}, {((TextBlock)captions[index].Child).FontSize}, "
                + ((TextBlock)captions[index].Child).Text.Replace('\n', '/');
            var stacked = (TextBlock)captions[1].Child;
            Require(captions[1].Uid == "caption-stack" && stacked.Text.Replace("\r", "") == "ราช\nแห่ง\nวัน\nลี\nขาว" && stacked.FontSize >= 12,
                $"A name that only fits as four or more broken lines must stack one syllable per line (got {Shape(1)}).");
            Require(captions[0].Uid is not ("caption-rotated" or "caption-stack"),
                $"A name that fits in up to three horizontal lines must stay horizontal (got {Shape(0)}).");
            Require(captions[2].Uid == "caption-rotated" && ((TextBlock)captions[2].Child).LayoutTransform is RotateTransform { Angle: 90 },
                $"A name whose stack outgrows its short frame must turn 90° (got {Shape(2)}; neighbour {Shape(1)} at {Canvas.GetLeft(captions[1])},{captions[1].Width}).");
            Require(captions[3].Uid is not ("caption-rotated" or "caption-stack") && ((TextBlock)captions[3].Child).LayoutTransform is not RotateTransform,
                $"A short line in a small balloon must stay horizontal (got {Shape(3)}).");
        }
        finally { overlay.Close(); }
    }

    private static void CheckReadableVerticalCaption()
    {
        const int width = 1000, height = 700;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 4;
                byte shade = x < 280 || x >= 720 ? (byte)112
                    : (x is >= 464 and <= 467 or >= 530 and <= 533) && y is >= 200 and <= 390
                        || (y is >= 200 and <= 203 or >= 387 and <= 390) && x is >= 464 and <= 533
                        ? (byte)0 : (byte)238;
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = shade;
                pixels[offset + 3] = 255;
            }
        var frame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        frame.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
        frame.Freeze();
        var overlay = new SubtitleOverlay();
        try
        {
            overlay.Render(new Drawing.Rectangle(0, 0, width, height),
                new[] { new TextRegion("vertical", new Drawing.Rectangle(480, 250, 38, 108), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                new[] { "\u0e17\u0e23\u0e07\u0e1c\u0e21\u0e22\u0e32\u0e27\u0e02\u0e2d\u0e07\u0e1e\u0e23\u0e30\u0e19\u0e32\u0e07\u0e1a\u0e34\u0e2a\u0e40\u0e1a\u0e30" },
                SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var caption = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Single(border => border.Child is TextBlock && border.Uid != "association-badge");
            Require(((TextBlock)caption.Child).FontSize >= 12,
                "A short Thai caption from a narrow vertical textbox must remain readable.");

            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    if (x < 280 || x >= 720)
                    {
                        int offset = (y * width + x) * 4;
                        pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = 255;
                    }
            var noMarginFrame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            noMarginFrame.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
            noMarginFrame.Freeze();
            overlay.Clear();
            bool noMarginFailed = false;
            try
            {
                overlay.Render(new Drawing.Rectangle(0, 0, width, height),
                    new[] { new TextRegion("vertical", new Drawing.Rectangle(480, 250, 38, 108), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                    new[] { "\u0e17\u0e23\u0e07\u0e1c\u0e21\u0e22\u0e32\u0e27\u0e02\u0e2d\u0e07\u0e1e\u0e23\u0e30\u0e19\u0e32\u0e07\u0e1a\u0e34\u0e2a\u0e40\u0e1a\u0e30" },
                    SubtitleStyle.Overwrite, 6, noMarginFrame, japaneseToThai: true);
            }
            catch (SubtitleLayoutException) { noMarginFailed = true; }
            var onPage = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
            Require(!noMarginFailed && !onPage.Any(border => border.Uid == "association-badge")
                && onPage.Count(border => border.Child is TextBlock { FontSize: >= 12 }) == 1,
                "Readable text without a margin must be typeset on the page over its source, never as side text.");

            var roomyRegions = new[] { new TextRegion("short", new Drawing.Rectangle(350, 450, 160, 50), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) };
            var roomyTranslations = new[] { "\u0e2a\u0e27\u0e31\u0e2a\u0e14\u0e35" };
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), roomyRegions,
                roomyTranslations, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var firstCaption = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Single(border => border.Child is TextBlock);
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), roomyRegions,
                roomyTranslations, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var repeatedCaption = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Single(border => border.Child is TextBlock);
            Require(ReferenceEquals(firstCaption, repeatedCaption),
                "A partial update must reuse unchanged caption layout on the same page.");

            double firstLeft = Canvas.GetLeft(firstCaption), firstTop = Canvas.GetTop(firstCaption);
            var firstText = (TextBlock)firstCaption.Child;
            var firstCover = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Single(border => border.Child is null);
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), roomyRegions,
                roomyTranslations, SubtitleStyle.Overwrite, 20, frame, japaneseToThai: true);
            var paddedCaption = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Single(border => border.Child is TextBlock);
            var paddedCover = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Single(border => border.Child is null);
            Require(!ReferenceEquals(firstCaption, paddedCaption)
                && Canvas.GetLeft(paddedCaption) == firstLeft && Canvas.GetTop(paddedCaption) == firstTop
                && paddedCaption.Width == firstCaption.Width && paddedCaption.Height == firstCaption.Height
                && ((TextBlock)paddedCaption.Child).FontSize == firstText.FontSize
                && ((TextBlock)paddedCaption.Child).Text == firstText.Text
                && (paddedCover.Width != firstCover.Width || paddedCover.Height != firstCover.Height),
                "Cover padding must revalidate paint while preserving caption anchor, size, font, and wrapping.");

            var equivalentRegions = roomyRegions.Select(region => region with { }).ToArray();
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), equivalentRegions,
                roomyTranslations, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var equivalentCaption = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Single(border => border.Child is TextBlock);
            Require(Canvas.GetLeft(equivalentCaption) == firstLeft && Canvas.GetTop(equivalentCaption) == firstTop
                && equivalentCaption.Width == firstCaption.Width && equivalentCaption.Height == firstCaption.Height
                && ((TextBlock)equivalentCaption.Child).FontSize == firstText.FontSize
                && ((TextBlock)equivalentCaption.Child).Text == firstText.Text,
                "Equivalent source geometry must reuse the measured caption layout values.");

            var wrappedField = typeof(SubtitleOverlay).GetField("wrappedCache",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            int wrappedCount = ((System.Collections.IDictionary)wrappedField.GetValue(overlay)!).Count;
            var equivalentFrame = (BitmapSource)frame.Clone();
            equivalentFrame.Freeze();
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), equivalentRegions,
                roomyTranslations, SubtitleStyle.Overwrite, 6, equivalentFrame, japaneseToThai: true);
            var equivalentFrameCaption = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Single(border => border.Child is TextBlock);
            Require(Canvas.GetLeft(equivalentFrameCaption) == firstLeft
                && Canvas.GetTop(equivalentFrameCaption) == firstTop
                && equivalentFrameCaption.Width == firstCaption.Width
                && equivalentFrameCaption.Height == firstCaption.Height
                && ((System.Collections.IDictionary)wrappedField.GetValue(overlay)!).Count == wrappedCount,
                "Equivalent captured-view pixels must reuse value-based layout without rewrapping text.");

            var englishTranslations = new[] { "A translated English caption that wraps cleanly" };
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), roomyRegions,
                englishTranslations, SubtitleStyle.Overwrite, 6, frame);
            var englishFirst = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Single(border => border.Child is TextBlock);
            var englishFrame = (BitmapSource)frame.Clone();
            englishFrame.Freeze();
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), roomyRegions,
                englishTranslations, SubtitleStyle.Overwrite, 6, englishFrame);
            var englishSecond = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Single(border => border.Child is TextBlock);
            Require(((TextBlock)englishFirst.Child).TextWrapping == TextWrapping.Wrap
                && ((TextBlock)englishSecond.Child).TextWrapping == TextWrapping.Wrap
                && englishSecond.Width == englishFirst.Width && englishSecond.Height == englishFirst.Height,
                "Equivalent frames must preserve non-Thai wrapping and caption geometry.");

            var changedBounds = new Drawing.Rectangle(0, 0, width - 1, height);
            var changedFrame = new CroppedBitmap(frame, new Int32Rect(0, 0, width - 1, height));
            changedFrame.Freeze();
            overlay.Render(changedBounds, equivalentRegions, roomyTranslations,
                SubtitleStyle.Overwrite, 6, changedFrame, japaneseToThai: true);
            var resizedCaption = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Single(border => border.Child is TextBlock);
            Require(!ReferenceEquals(firstCaption, resizedCaption),
                "Changed available reading space must invalidate cached caption layout.");

            var edgeRegion = new[] { new TextRegion("edge", new Drawing.Rectangle(width - 8, 200, 8, 40), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) };
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), edgeRegion,
                new[] { "\u0e02\u0e2d\u0e1a\u0e04\u0e38\u0e13" }, SubtitleStyle.Overwrite, 20, frame, japaneseToThai: true);
            Require(((Canvas)overlay.Content).Children.OfType<Border>().All(border => {
                int left = (int)Math.Round(Canvas.GetLeft(border));
                int top = (int)Math.Round(Canvas.GetTop(border));
                return left >= 0 && top >= 0 && left + border.Width <= width && top + border.Height <= height;
            }), "Source covers, captions, and badges must remain inside the capture target.");

            var impossibleOverlay = new SubtitleOverlay();
            try
            {
                var tinyFrame = new WriteableBitmap(100, 60, 96, 96, PixelFormats.Bgra32, null);
                var tinyPixels = Enumerable.Repeat((byte)255, 100 * 60 * 4).ToArray();
                tinyFrame.WritePixels(new Int32Rect(0, 0, 100, 60), tinyPixels, 100 * 4, 0);
                tinyFrame.Freeze();
                impossibleOverlay.Render(new Drawing.Rectangle(0, 0, 100, 60),
                        new[] { new TextRegion("tiny", new Drawing.Rectangle(45, 25, 10, 10), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                        new[] { string.Concat(Enumerable.Repeat("\u0e21\u0e2b\u0e32\u0e27\u0e34\u0e17\u0e22\u0e32\u0e25\u0e31\u0e22", 20)) },
                        SubtitleStyle.Overwrite, 6, tinyFrame, japaneseToThai: true);
                Require(impossibleOverlay.Outcomes.Single().Placement == "layout-failed" && ((Canvas)impossibleOverlay.Content).Children.Count == 0,
                    "An impossible Thai caption must leave source visible instead of bypassing the 12-DIP floor.");
            }
            finally { impossibleOverlay.Close(); }

            var universalFloorOverlay = new SubtitleOverlay();
            try
            {
                var lowFrame = new WriteableBitmap(100, 28, 96, 96, PixelFormats.Bgra32, null);
                var lowPixels = Enumerable.Repeat((byte)255, 100 * 28 * 4).ToArray();
                lowFrame.WritePixels(new Int32Rect(0, 0, 100, 28), lowPixels, 100 * 4, 0);
                lowFrame.Freeze();
                universalFloorOverlay.Render(new Drawing.Rectangle(0, 0, 100, 28),
                        new[] { new TextRegion("thai", new Drawing.Rectangle(30, 9, 40, 10), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                        new[] { "\u0e02\u0e2d\u0e1a\u0e04\u0e38\u0e13" }, SubtitleStyle.Overwrite, 0, lowFrame);
                Require(universalFloorOverlay.Outcomes.Single().Placement == "layout-failed" && ((Canvas)universalFloorOverlay.Content).Children.Count == 0,
                    "Every Thai caption must use the 12-DIP floor even outside Japanese-to-Thai mode.");
            }
            finally { universalFloorOverlay.Close(); }

            roomyTranslations[0] = "\u0e02\u0e2d\u0e1a\u0e04\u0e38\u0e13";
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), roomyRegions,
                roomyTranslations, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var updatedCaption = ((Canvas)overlay.Content).Children.OfType<Border>()
                .Single(border => border.Child is TextBlock);
            Require(!ReferenceEquals(firstCaption, updatedCaption)
                && ((TextBlock)updatedCaption.Child).Text == roomyTranslations[0],
                "A changed translation must invalidate its cached caption.");

            overlay.Render(new Drawing.Rectangle(0, 0, width, height), roomyRegions,
                new[] { "..." }, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            Require(((Canvas)overlay.Content).Children.OfType<Border>()
                .Any(border => border.Tag is 0 && border.Child is TextBlock text && text.Text == "..."),
                "A punctuation-only translation must remain intact inside its source bubble.");

            overlay.Render(new Drawing.Rectangle(0, 0, width, height),
                new[] { new TextRegion("...", new Drawing.Rectangle(480, 250, 3, 3), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) },
                new[] { "..." }, SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var punctuationBorders = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
            var punctuationCaption = punctuationBorders.Single(border => border.Tag is 0
                && border.Uid != "association-badge" && border.Child is TextBlock);
            string punctuationText = ((TextBlock)punctuationCaption.Child).Text;
            bool numbered = punctuationText == "1. ...";
            Require((punctuationText == "..." || numbered)
                && ((TextBlock)punctuationCaption.Child).FontSize >= 12
                && punctuationBorders.Any(border => border.Tag is 0 && border.Uid == "association-badge") == numbered,
                "A punctuation-only translation must remain complete at the readable floor with a paired badge when margined.");
        }
        finally { overlay.Close(); }
    }

    private static void CheckVerticalIndex()
    {
        const int width = 960, height = 700;
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)255);
        var frame = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        frame.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
        frame.Freeze();
        var regions = new[] { new TextRegion("目次", new Drawing.Rectangle(840, 80, 24, 80), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed) }
            .Concat(Enumerable.Range(0, 8).Select(i => new TextRegion("その肆三輪山の大物主神",
                new Drawing.Rectangle(800 - i * 28, 140, 24, 420), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed)))
            .Concat(Enumerable.Range(0, 10).Select(i => new TextRegion("歴代天皇系図",
                new Drawing.Rectangle(420 - i * 28, 140, 24, 420), TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed))).ToArray();
        var translations = regions.Select((_, i) => i == 0 ? "สารบัญ" : "เรื่องราวของภูเขาและทะเล").ToArray();
        translations[4] = "その添()";
        var overlay = new SubtitleOverlay();
        try
        {
            overlay.Render(new Drawing.Rectangle(0, 0, width, height), regions, translations,
                SubtitleStyle.Overwrite, 6, frame, japaneseToThai: true);
            var children = ((Canvas)overlay.Content).Children.OfType<Border>().ToArray();
            Require(children.Count(border => border.Uid == "index-panel") == 1
                && children.Count(border => border.Child is TextBlock) == regions.Length
                && children.Count(border => border.Child is null) == regions.Length
                && children.Where(border => border.Child is TextBlock)
                    .All(border => ((TextBlock)border.Child).FontSize >= 12)
                && children.Any(border => border.Tag is 4 && border.Child is TextBlock text
                    && text.Text.Contains("แปลไม่สำเร็จ")),
                "A dense vertical contents page must keep every heading covered and readable in two page columns.");
            // Optional style measurements cannot invent the geometry of a blank source image.
            var sourceRegions = (TextRegion[])regions.Clone();
            sourceRegions[0] = sourceRegions[0] with { Bounds = new Drawing.Rectangle(840, 80, 48, 100) };
            for (int index = 0; index < sourceRegions.Length; index++)
            {
                var bounds = sourceRegions[index].Bounds;
                int glyphHeight = index == 0 ? 40 : 20;
                for (int glyph = 0; glyph < (index == 0 ? 2 : 6); glyph++)
                    for (int y = bounds.Top + 4 + glyph * (glyphHeight + 6);
                        y < bounds.Top + 4 + glyph * (glyphHeight + 6) + glyphHeight; y++)
                        for (int x = bounds.Left + 4; x < bounds.Left + 16; x++)
                        {
                            int at = (y * width + x) * 4;
                            pixels[at] = pixels[at + 1] = pixels[at + 2] = 0;
                        }
            }
            var sourceFrame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            sourceFrame.Freeze();
            var measured = sourceRegions.Select((region, index) =>
                SourceStyleCache.MeasureRegionGeometry(pixels, width, height, region.Bounds, region.Bounds).Evidence
                    with { Weight = index == 0 ? .2 : .1 }).ToArray();
            Require(measured[0].LetterHeight == 40 && measured.Skip(1).All(value => value.LetterHeight == 20),
                "The vertical-index source raster itself supplies a 40px title and eighteen 20px body columns.");
            var page = SourceStyleCache.ForPage(measured, sourceRegions, new bool[regions.Length], new bool[regions.Length], height);
            Require(page[0] is { Role: LetteringRole.Title, RoleCue: "double-body-scale", Weight: 2, WeightIsRelative: true }
                && page.Skip(1).All(value => value is { Role: LetteringRole.Body, RoleCue: "body-scale", Weight: 1, WeightIsRelative: true }),
                "Actual 40/20px source geometry qualifies Title/body roles and normalizes optional .2/.1 weights to 2/1.");
            var prepared = sourceRegions.Select((_, index) => (SourceStyleEvidence?)new SourceStyleEvidence(
                LetterHeight: index == 0 ? 10 : 80, Weight: index == 0 ? .2 : .1, GlyphOwnership: true)).ToArray();
            string Geometry() => string.Join("|", ((Canvas)overlay.Content).Children.OfType<Border>()
                .Select(border => $"{border.Tag}:{border.Uid}:{Canvas.GetLeft(border)},{Canvas.GetTop(border)},{border.Width},{border.Height}:" +
                    (border.Child is TextBlock text ? $"{text.FontSize}:{text.Text}:{text.TextWrapping}:{text.RenderTransform.Value}" : "cover")));
            var profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions()) with { AutoStyling = false };
            var plain = overlay.PrepareCaptionStylesAsync(sourceFrame, sourceRegions, translations, prepared, profile,
                default).GetAwaiter().GetResult();
            overlay.RenderPrepared(new Drawing.Rectangle(0, 0, width, height), sourceRegions, translations,
                SubtitleStyle.Overwrite, prepared, 6, sourceFrame, japaneseToThai: true, captionStyle: profile,
                preparedCaptions: plain, schedulePreparation: false);
            string plainGeometry = Geometry();
            profile = profile with { AutoStyling = true };
            var preparedCaptions = overlay.PrepareCaptionStylesAsync(sourceFrame, sourceRegions, translations, prepared, profile,
                default).GetAwaiter().GetResult();
            overlay.RenderPrepared(new Drawing.Rectangle(0, 0, width, height), sourceRegions, translations,
                SubtitleStyle.Overwrite, prepared, 6, sourceFrame, japaneseToThai: true, captionStyle: profile,
                preparedCaptions: preparedCaptions, schedulePreparation: false);
            Require(overlay.Outcomes.All(outcome => outcome.Cover == "specialized-index" && outcome.MaskKind == "glyph")
                && overlay.Outcomes[0].MeasuredStyle is { LetterHeight: 40, Role: LetteringRole.Title,
                    RoleCue: "double-body-scale", Weight: .2, WeightIsRelative: false }
                && preparedCaptions.Hierarchies.Skip(1).All(value => value == CaptionHierarchy.Body)
                && overlay.Outcomes.Skip(1).All(outcome => outcome.MeasuredStyle is
                    { LetterHeight: null, Role: null, Weight: .1, WeightIsRelative: false })
                && Geometry() == plainGeometry,
                "The specialized index publishes the real source Title, retains body placement without fabricated body measurements, and keeps style-on/off geometry identical despite adversarial optional heights.");
            preparedCaptions = preparedCaptions with { Profiles = preparedCaptions.Profiles.Select(value => value with {
                Paint = new CaptionPaint(Colors.Black, null, null, 0, null, null, null, null, null) }).ToArray() };
            overlay.RenderPrepared(new Drawing.Rectangle(0, 0, width, height), sourceRegions, translations,
                SubtitleStyle.Overwrite, prepared, 6, sourceFrame, japaneseToThai: true, captionStyle: profile,
                preparedCaptions: preparedCaptions, schedulePreparation: false);
            overlay.ValidateCaptionBounds();
        }
        finally { overlay.Close(); }
        Console.WriteLine("Dense vertical index layout passed.");
    }

    private static void CheckCometMarginIfAvailable()
    {
        string path = Path.GetFullPath(".cache/diagnostics/comet-page-clean.jpg");
        if (!File.Exists(path)) return;
        var image = new BitmapImage();
        image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.UriSource = new Uri(path); image.EndInit(); image.Freeze();
        var bgra = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyPixels(pixels, bgra.PixelWidth * 4, 0);
        var capture = new Drawing.Rectangle(0, 0, bgra.PixelWidth, bgra.PixelHeight);
        var margin = SubtitleLayout.FindPlainMargin(capture,
            new[] { new Drawing.Rectangle(20, 90, 100, 24) }, pixels);
        if (margin is null || margin.Value.Top < 114 || margin.Value.Height < 400)
            throw new InvalidOperationException("The real Comet page must use a clean side gutter below detected browser-toolbar text.");
        var safeMargin = margin.Value;
        Console.WriteLine($"Comet side margin: {safeMargin.Width}x{safeMargin.Height} at {safeMargin.Left},{safeMargin.Top}.");
    }

    private static void Pump(Application app)
    {
        app.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        // Allow WPF's render thread to submit the new visual frame before native pixel assertions.
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(60) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start(); Dispatcher.PushFrame(frame);
    }
    private static Drawing.Bitmap Screenshot(Drawing.Rectangle bounds)
    {
        var bitmap = new Drawing.Bitmap(bounds.Width, bounds.Height);
        using var graphics = Drawing.Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(bounds.Location, Drawing.Point.Empty, bounds.Size);
        return bitmap;
    }
    private static bool Identical(Drawing.Bitmap left, Drawing.Bitmap right)
    {
        // Sample every caption and margin; this also detects capture APIs that return black exclusion holes.
        for (int y = 2; y < left.Height; y += 4)
            for (int x = 2; x < left.Width; x += 4)
                if (left.GetPixel(x, y) != right.GetPixel(x, y)) return false;
        return true;
    }
    private static Drawing.Bitmap VisibleScreenshot(SubtitleOverlay overlay, Drawing.Rectangle bounds)
    {
        var hwnd = new WindowInteropHelper(overlay).Handle;
        Require(SetWindowDisplayAffinity(hwnd, 0), "Cannot enable diagnostic capture.");
        try { DwmFlush(); return Screenshot(bounds); }
        finally { Require(SetWindowDisplayAffinity(hwnd, 0x11), "Cannot restore capture exclusion."); }
    }
    private static int CountGreen(Drawing.Bitmap image)
    {
        int count = 0;
        for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                var pixel = image.GetPixel(x, y);
                if (pixel.G > pixel.R + 15 && pixel.G > pixel.B + 15) count++;
            }
        return count;
    }

    private static int CountGreen(byte[] pixels)
    {
        int count = 0;
        for (int offset = 0; offset < pixels.Length; offset += 4)
            if (pixels[offset + 1] > 80 && pixels[offset + 1] > pixels[offset + 2] * 1.4
                && pixels[offset + 1] > pixels[offset] * 1.4) count++;
        return count;
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint hwnd, out uint affinity);
}
