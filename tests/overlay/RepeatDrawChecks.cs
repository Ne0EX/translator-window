using System;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    // What a page looks like does not depend on how many draws it took or on which translation came first.
    private static void CheckRepeatedDraws()
    {
        // Free lettering on black, of a shape whose caption is planned without being measured: the ground test must still see it.
        var night = new byte[400 * 400 * 4];
        for (int at = 3; at < night.Length; at += 4) night[at] = 255;
        string[] thought = { "ฉันว่ามันไม่ใช่แบบนั้นนะ" };
        var alone = new[] { DrawnRegion("ことばです", new(180, 100, 45, 142), new PatchState.NotNeeded()) };
        Draw(night, 400, 400, alone, CaptionRole.Auto, thought, thought, (overlay, draw) =>
        {
            var text = ((Canvas)overlay.Content).Children.OfType<Border>().Select(border => border.Child).OfType<OutlinedTextBlock>().Single();
            Require(text.Foreground is SolidColorBrush { Color: var color } && color == Colors.White, $"Letters on black are white in draw {draw}: {text.Foreground}");
        });

        // A title and a short line in one framed plate: the line borrows the title's plate also when it was translated first.
        var plate = new byte[480 * 720 * 4]; Array.Fill(plate, (byte)255);
        Fill(plate, 480, 20, 20, 440, 680, Color.FromRgb(220, 84, 72)); Fill(plate, 480, 34, 34, 412, 652, Color.FromRgb(230, 135, 127));
        for (int y = 80; y < 560; y += 40) for (int x = 60; x < 400; x += 60) Fill(plate, 480, x, y, 40, 10, Colors.White);
        for (int x = 50; x < 420; x += 30) Fill(plate, 480, x, x % 60 == 50 ? 625 : 650, 20, 6, Colors.Black);
        var pair = new[] { DrawnRegion("ことばです", new(40, 40, 400, 560), new PatchState.Pending()), DrawnRegion("まってください", new(38, 600, 404, 82), new PatchState.Pending()) };
        string whole = "", lineFirst = "";
        Draw(plate, 480, 720, pair, CaptionRole.Dialogue, new[] { "คำพูด", "คำพูดสั้น ๆ" }, null, (overlay, _) => whole = Covers(overlay));
        Draw(plate, 480, 720, pair, CaptionRole.Dialogue, new[] { "", "คำพูดสั้น ๆ" }, new[] { "คำพูด", "คำพูดสั้น ๆ" }, (overlay, _) => lineFirst = Covers(overlay));
        Require(whole.Split('|').Length == 2 && whole == lineFirst, $"Both lines are covered in either order: {whole} against {lineFirst}");
        // A title that keeps its original never lends, so the line's cover is kept, and the cleaner is not asked for the line again.
        var alongKept = new[] { pair[0] with { TitleUnreadable = true }, pair[1] };
        Draw(plate, 480, 720, alongKept, CaptionRole.Dialogue, new[] { "", "คำพูดสั้น ๆ" }, null, (overlay, _) =>
        {
            var kept = (System.Collections.IDictionary)typeof(SubtitleOverlay).GetField("sourceCoverCache",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(overlay)!;
            Require(kept.Count == 1, "The cover of a line below a kept title is made once: " + kept.Count);
        });
        Console.WriteLine("PASS repeated draws: letters on black are white from the first draw; a line translated before its title still borrows the title's plate, and one below a kept title keeps its cover.");

        static string Covers(SubtitleOverlay overlay) => string.Join("|", ((Canvas)overlay.Content).Children.OfType<Border>().Where(border => border.Child is null)
            .Select(border => FormattableString.Invariant($"{border.Tag} {Canvas.GetLeft(border)} {Canvas.GetTop(border)} {border.Width} {border.Height}")));
        static TextRegion DrawnRegion(string text, Drawing.Rectangle box, PatchState patch)
        {
            var area = new Drawing.Rectangle(0, 0, box.Width, box.Height);
            return new(text, box, TextCompleteness: SourceCompleteness.Complete, MembershipEvidence: PassageMembershipEvidence.IndependentDetection,
                MembershipConfidence: PassageMembershipConfidence.Confirmed) { Cover = RegionCover.Single(new CoverPart(area, area, patch)) };
        }
        static void Fill(byte[] pixels, int width, int left, int top, int w, int h, Color color)
        {
            for (int y = top; y < top + h; y++) for (int x = left; x < left + w; x++)
            { int at = (y * width + x) * 4; pixels[at] = color.B; pixels[at + 1] = color.G; pixels[at + 2] = color.R; pixels[at + 3] = 255; }
        }
        static void Draw(byte[] pixels, int width, int height, TextRegion[] regions, CaptionRole role, string[] first, string[]? second, Action<SubtitleOverlay, int> look)
        {
            var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4); frame.Freeze();
            var profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions(role)) with { AutoStyling = true };
            var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
            try
            {
                int draw = 0;
                foreach (var values in new[] { first, second }.OfType<string[]>())
                {
                    var evidence = overlay.PrepareStyleEvidenceAsync(frame, regions, true, default).GetAwaiter().GetResult();
                    var prepared = overlay.PrepareCaptionStylesAsync(frame, regions, values, evidence, profile, default).GetAwaiter().GetResult();
                    overlay.RenderPrepared(new Drawing.Rectangle(0, 0, width, height), regions, values, SubtitleStyle.Overwrite, evidence, 6, frame,
                        japaneseToThai: true, allowMissingTranslations: true, captionStyle: profile, preparedCaptions: prepared, schedulePreparation: false);
                    overlay.ConfirmRender();
                    look(overlay, ++draw);
                }
            }
            finally { overlay.Close(); }
        }
    }
}
