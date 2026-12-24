using System;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tsuzuki.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    // Pages with far more to sample and to flood than one allowance for the whole page would hold.
    private static void CheckDensePage()
    {
        static (BitmapSource Frame, TextRegion[] Regions, byte[] Letters) Page(int columns, int rows, int cellWidth, int cellHeight, bool balloons, Func<int, int> letters)
        {
            int width = columns * cellWidth, height = rows * cellHeight;
            var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
            void Ink(int left, int top, int inkWidth, int inkHeight)
            {
                for (int y = top; y < top + inkHeight; y++) for (int x = left; x < left + inkWidth; x++)
                { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
            }
            var regions = Enumerable.Range(0, columns * rows).Select(i => {
                var box = new Rectangle(i % columns * cellWidth + (cellWidth - 120) / 2, i / columns * cellHeight + (cellHeight - 150) / 2, 120, 150);
                var balloon = Rectangle.Inflate(box, 20, 20);
                if (balloons)
                {
                    Ink(balloon.Left, balloon.Top, balloon.Width, 2); Ink(balloon.Left, balloon.Bottom - 2, balloon.Width, 2);
                    Ink(balloon.Left, balloon.Top, 2, balloon.Height); Ink(balloon.Right - 2, balloon.Top, 2, balloon.Height);
                }
                int tall = letters(i), arm = tall / 2, stroke = tall / 8;
                for (int glyph = 0; glyph < 9; glyph++)
                {
                    int left = box.Left + 14 + glyph % 3 * 36, top = box.Top + 8 + glyph / 3 * 48;
                    Ink(left + (arm - stroke) / 2, top, stroke, tall); Ink(left, top + (tall - stroke) / 2, arm, stroke);
                }
                return new TextRegion("ことばです", box, TextCompleteness: SourceCompleteness.Complete,
                    MembershipEvidence: PassageMembershipEvidence.IndependentDetection, MembershipConfidence: PassageMembershipConfidence.Confirmed)
                    { Cover = RegionCover.Single(new CoverPart(new(0, 0, 120, 150), new(0, 0, 120, 150), new PatchState.Pending())) };
            }).ToArray();
            var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4); frame.Freeze();
            var first = regions[0].Bounds;
            return (frame, regions, Enumerable.Range(0, first.Width * first.Height).Select(at =>
                (byte)(pixels[((first.Y + at / first.Width) * width + first.X + at % first.Width) * 4] == 0 ? 1 : 0)).ToArray());
        }

        var (frame, regions, letters) = Page(8, 7, 220, 250, balloons: true, _ => 24);
        var all = Enumerable.Range(0, regions.Length).ToArray();
        CaptionStyleProfile Profile(CaptionRole role) => CaptionStyles.Resolve(new CaptionStyleOptions(role), new[] { "Leelawadee UI" }) with { AutoStyling = true };

        // What is known of the page after these draws, each with the captions it had by then.
        (SourceStyleEvidence?[] Evidence, string Known) Drawn(CaptionRole role, bool takenBack, params int[][] draws)
        {
            var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
            var page = regions.Select(region => region with { Ownership = new OwnershipMask(region.Bounds, letters) }).ToArray();
            try
            {
                PreparedCaptionStyles prepared = null!;
                foreach (var ready in draws)
                {
                    var targets = all.Select(i => ready.Contains(i) ? "คำพูด" : "").ToArray();
                    var evidence = overlay.PrepareStyleEvidenceAsync(frame, page, true, default).GetAwaiter().GetResult();
                    prepared = overlay.PrepareCaptionStylesAsync(frame, page, targets, evidence, Profile(role), default).GetAwaiter().GetResult();
                    overlay.RenderPrepared(new Rectangle(0, 0, frame.PixelWidth, frame.PixelHeight), page, targets, SubtitleStyle.Overwrite, evidence, 6, frame,
                        japaneseToThai: true, allowMissingTranslations: true, captionStyle: Profile(role), preparedCaptions: prepared, schedulePreparation: false);
                    if (!takenBack) overlay.ConfirmRender();
                }
                var covers = ((Canvas)overlay.Content).Children.OfType<Border>().Where(border => border.Child is null).OrderBy(border => (int)border.Tag)
                    .Select(border => $"{border.Tag}:{Canvas.GetLeft(border)},{Canvas.GetTop(border)},{border.Width},{border.Height}").ToArray();
                if (takenBack) overlay.RestorePrevious();
                // Lettering of an unknown role always keeps its patch; as body it needs none once its balloon is found.
                var body = prepared with { Evidence = prepared.Evidence.Select(value => value! with { Role = LetteringRole.Body }).ToArray() };
                var unused = overlay.UnusedInpainting(frame, page, body, default).Order().ToArray();
                Require(unused.SequenceEqual(all),
                    $"Every closed white balloon of a dense page needs no cleaning ({role}, {draws.Length} draws, taken back: {takenBack}); got {unused.Length} of {all.Length}.");
                return (prepared.Evidence, JsonSerializer.Serialize(new { prepared.Evidence, prepared.Hierarchies, covers, unused }));
            }
            finally { overlay.Close(); }
        }

        foreach (var role in new[] { CaptionRole.Auto, CaptionRole.Dialogue })
        {
            var (evidence, once) = Drawn(role, false, all);
            var kinds = evidence.Select(value => JsonSerializer.Serialize(value)).Distinct().ToArray();
            Require(evidence[0] is { GlyphOwnership: true, Weight: .125, Foreground: not null } && kinds.Length == 1,
                $"Equal lettering gives equal evidence however much is measured before it; got {string.Join(" and ", kinds)}.");
            Require(Drawn(role, false, all, all, all).Known == once, $"Drawing a dense page three times leaves what one draw does ({role}).");
            Require(Drawn(role, false, all[24..], all[8..], all).Known == once, $"A dense page that fills in from its end leaves what one draw does ({role}).");
            Require(Drawn(role, true, all).Known == once, $"A draw that is taken back keeps what it learned of the page ({role}).");
        }

        var measuring = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        try
        {
            PreparedCaptionStyles Prepared((BitmapSource Frame, TextRegion[] Regions, byte[]) page)
            {
                var evidence = measuring.PrepareStyleEvidenceAsync(page.Frame, page.Regions, true, default).GetAwaiter().GetResult();
                return measuring.PrepareCaptionStylesAsync(page.Frame, page.Regions, page.Regions.Select(_ => "คำพูด").ToArray(), evidence, Profile(CaptionRole.Auto), default).GetAwaiter().GetResult();
            }
            // One title over fifty-five lines on open paper, the last seventeen of them smaller, and listed from the bottom up.
            var lines = Page(1, 56, 700, 160, balloons: false, i => i == 0 ? 44 : i > 38 ? 24 : 28); Array.Reverse(lines.Regions);
            var open = Prepared(lines);
            var fit = open.Profiles[^1].DisplayFit ?? open.AbstainedDisplayFits?[^1];
            Require(open.Evidence[^1] is { Role: LetteringRole.Title, RoleCue: "top-third-no-balloons" } && fit?.BodySize == 28,
                $"Every line is looked at for its height, for a balloon and for the size of the body; got {open.Evidence[^1]?.Role} by {open.Evidence[^1]?.RoleCue}, body {fit?.BodySize}.");

            bool[] Measured(int count, int boxHeight) => Prepared((frame, Enumerable.Repeat(regions[0] with { Bounds = regions[0].Bounds with { Height = boxHeight } }, count).ToArray(), letters))
                .Evidence.Select(value => value?.Foreground is not null).ToArray();
            Require(Measured(256, 100).All(known => known) && !Measured(257, 100).Any(known => known) && !Measured(223, 150).Any(known => known),
                "A list that no draw accepts, too long or too large, is not measured at all; any other is measured whole.");
        }
        finally { measuring.Close(); }
        Console.WriteLine("PASS: a dense page is measured whole, and what is known of it does not depend on its draws.");
    }
}
