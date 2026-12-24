using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Tsuzuki.Local;
using Colors = System.Windows.Media.Colors;
using PageFrame = Tsuzuki.Local.LiveTranslationSession.TranslatedFrame;

/// <summary>The caption window as one pass sees it: the app's own OverlayPageView on a transparent overlay, and the start of a pass
/// by the session. The pass itself is checked in tests/pipeline, against a scripted window.</summary>
internal static class PageViewChecks
{
    // Small enough for the display of a build server.
    private static readonly Rectangle Area = new(0, 0, 1000, 700);

    internal static async Task Run()
    {
        await Turned();
        await Draws();
        await Failures();
        await Rescan();
        await SecondReading();
        await Session();
        await Unproved();
    }

    /// <summary>An overlay, the view of one page on it, and what the view told its caller, in order.</summary>
    private sealed class Stand : IDisposable
    {
        internal readonly SubtitleOverlay Overlay = new() { Opacity = 0, ShowActivated = false };
        internal readonly List<(string What, PageFrame? Page)> Told = new();
        internal readonly OverlayPageView View;
        internal int Generation = 1;
        internal bool Moved;

        internal Stand(SubtitleStyle style = SubtitleStyle.Overwrite)
        {
            bool overwrite = style == SubtitleStyle.Overwrite;
            // The view never looks at the bitmap.
            var page = new PagePass.Page(null!, Area, Generation, "ja-comic", "th", overwrite, overwrite, Provisional: true, Task.CompletedTask, 0,
                Array.Empty<byte>(), 0, new ScrollAlignment.ChromeEvidence());
            View = new(Overlay, _ => Told.Add(("status", null)), () => Generation, page, style, 6,
                CaptionStyles.ResolveInstalled(new CaptionStyleOptions(CaptionRole.Auto)) with { AutoStyling = true },
                new PassTrace(Generation, (stage, _) => Told.Add((stage, null)))) {
                Published = shot => Told.Add(("published", shot)), Holds = _ => !Moved,
                Accepted = shot => Told.Add(("accepted", shot)), Drawn = _ => Told.Add(("drawn", null)) };
        }

        internal UIElement[] Layer => ((Canvas)Overlay.Content).Children.Cast<UIElement>().ToArray();
        internal TextBlock[] Captions => Layer.OfType<Border>().Where(border => border.Child is TextBlock).OrderBy(border => (int)border.Tag)
            .Select(border => (TextBlock)border.Child).ToArray();
        internal string[] Since(int told) => Told.Skip(told).Select(item => item.What).ToArray();

        /// <summary>A page state as the pass makes it: measured and prepared through the view, one passage per region.</summary>
        internal async Task<PageFrame> Shot((BitmapSource Frame, TextRegion[] Regions) picture, params string[] thai)
        {
            var (frame, regions) = picture;
            var evidence = await View.EvidenceAsync(frame, regions, default);
            var passages = CanonicalPassages.Bind(regions).Select(passage => new CanonicalPassageResult(
                new CanonicalTranslation(passage.Source, "ja-comic", "th", "c", "p", "g", "stop", thai[passage.RegionIndices[0]]),
                passage.RegionIndices, passage.SourceOrders, passage.AssociationId)).ToArray();
            return new(1, Area, regions, thai, 0, 0, 0, frame, 0, Array.Empty<LiveTranslationSession.RegionFingerprint>(), Array.Empty<OcrRegionProof>(),
                Array.Empty<byte>(), 0, passages, evidence, await View.PrepareAsync(frame, regions, thai, evidence, default));
        }

        public void Dispose() { View.Dispose(); Overlay.Close(); }
    }

    // White boxes on grey, each with three strokes of its own height.
    private static (BitmapSource Frame, TextRegion[] Regions) Picture(params int[] strokes)
    {
        using var bitmap = new Bitmap(Area.Width, Area.Height);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.FromArgb(140, 120, 100));
        var regions = strokes.Select((height, n) => {
            var bounds = new Rectangle(70 + n * 160, 240, 80, 120);
            graphics.FillRectangle(Brushes.White, Rectangle.Inflate(bounds, 35, 60));
            for (int stroke = 0; stroke < 3; stroke++) graphics.FillRectangle(Brushes.Black, bounds.X + 8 + stroke * 19, bounds.Y + 30, 8, height);
            return new TextRegion("文字" + n, bounds, TextCompleteness: SourceCompleteness.Complete,
                MembershipEvidence: PassageMembershipEvidence.SourceAnnotation, MembershipConfidence: PassageMembershipConfidence.Confirmed);
        }).ToArray();
        return (LiveTranslationSession.Snapshot(bitmap), regions);
    }

    /// <summary>Q8: what still waits in the dispatcher queue when the page turns does nothing. The same call on the page in view does.</summary>
    private static async Task Turned()
    {
        using var stand = new Stand(SubtitleStyle.Overlay);
        var view = stand.View;
        var shot = await stand.Shot(Picture(19, 21), "หนึ่ง", "สอง");
        foreach (var (name, call) in new (string, Func<Task>)[] {
            ("status line", () => { view.Status("still at work"); return Task.CompletedTask; }), ("page state", () => view.PublishAsync(shot, default)),
            ("draw", () => view.PresentAsync(shot, publish: true, default)), ("clearing", () => view.ClearAsync("clear-ocr-no-readable-text", default)),
            ("draw of pending marks", () => view.PresentPendingAsync(shot, default)) })
            foreach (bool turned in new[] { true, false })
            {
                var layer = stand.Layer;
                int told = stand.Told.Count;
                // This is the UI thread: the call can only queue its item, and the page turns before that item runs.
                var work = call();
                if (turned) stand.Generation++;
                await work;
                await stand.Overlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                stand.Generation = 1;
                bool nothing = stand.Told.Count == told && stand.Layer.SequenceEqual(layer);
                Require(nothing == turned, turned ? $"Q8: the {name} of a page that is gone went through: {string.Join(", ", stand.Since(told))}."
                    : $"The {name} of the page in view was lost.");
            }
        Require(stand.Told.Any(item => item is ("accepted", null)), "A cleared page still counts as shown.");
        Console.WriteLine("PASS page view: what waits in the queue when the page turns draws, publishes, accepts, writes and clears nothing.");
    }

    /// <summary>When a draw happens, what it looks like, and what the caller learns of it.</summary>
    private static async Task Draws()
    {
        using var stand = new Stand();
        var view = stand.View;
        var animation = SubtitleOverlay.ClientAreaAnimation;
        SubtitleOverlay.ClientAreaAnimation = () => true;
        try
        {
            var shot = await stand.Shot(Picture(19, 21, 25), "หนึ่ง", "สอง", "คำ漢ที่สาม");
            stand.Moved = true;
            Require(!await view.PresentAsync(shot, publish: true, default) && stand.Since(0).SequenceEqual(new[] { "published" }),
                "Pixels that moved must keep a page state off the screen, not from the session.");
            await view.PresentPendingAsync(shot, default);
            Require(stand.Told.Count == 1 && stand.Layer.Length == 0, "Pending marks were drawn over pixels that moved.");
            stand.Moved = false;

            var elsewhere = shot with { CaptionStyles = shot.CaptionStyles! with { AbstainedDisplayFits = new DisplayFit?[] {
                new("", 40, 1, 0, 0, "", new Rect(), new Rect(), 36, 78, 48, 0, 0, 0, 0, 24, true) { PixelsPerDip = 99 } } } };
            Require(view.Fits(shot.CaptionStyles) && !view.Fits(elsewhere.CaptionStyles) && !await view.PresentAsync(elsewhere, publish: true, default)
                && stand.Told.Count == 1, "Captions prepared for another display scale were taken.");

            Require(await view.PresentAsync(shot, publish: true, default) && ReferenceEquals(stand.Told[1].Page, shot)
                && new[] { "published", "accepted", "drawn" }.All(what => stand.Since(1).Contains(what)),
                "The caller was not told of a draw: " + string.Join(", ", stand.Since(1)));
            var drawing = stand.Since(1).Where(what => what != "published").ToArray();
            Require(stand.Captions.Length == 3 && !stand.Captions[2].Text.Contains('漢') && stand.Captions[2].Text.Contains("สาม"),
                "A stray source character was drawn: " + string.Join(" | ", stand.Captions.Select(caption => caption.Text)));
            Require(stand.Overlay.LastRevealDurationMs == SubtitleOverlay.RevealDurationMs, "New captions must appear one after the other.");
            int told = stand.Told.Count;
            Require(await view.PresentAsync(shot, publish: false, default) && stand.Told.Count == told, "S6: a page state that is on screen was drawn again.");
            stand.Overlay.Clear();
            var unused = await view.UnusedCleaningAsync(shot, draw: true, default);
            Require(stand.Since(told).SequenceEqual(drawing), "The last draw was left out after something else had been on screen: "
                + string.Join(", ", stand.Since(told)));
            Require(unused.Count > 0 && unused.SetEquals(stand.Overlay.UnusedInpainting(shot.Frame!, shot.Regions, shot.CaptionStyles, default)),
                "Q7: the regions that need no cleaning are not those of the last draw.");
        }
        finally { SubtitleOverlay.ClientAreaAnimation = animation; }
        Console.WriteLine("PASS page view: a draw waits for its pixels and its display, reveals its captions, and tells the session.");
    }

    /// <summary>A caption without a place does not count as shown, and a page that cannot be laid out leaves the captions from before.</summary>
    private static async Task Failures()
    {
        using var stand = new Stand(SubtitleStyle.Overlay);
        var view = stand.View;
        var picture = Picture(19, 21);
        await view.PresentAsync(await stand.Shot(picture, "หนึ่ง", new string('W', 1100)), publish: true, default);
        PageFrame published = stand.Told.Single(item => item.What == "published").Page!, accepted = stand.Told.Single(item => item.What == "accepted").Page!;
        Require(published.CanonicalPassages!.Count == 2 && accepted.CanonicalPassages!.SelectMany(passage => passage.RegionIndices).SequenceEqual(new[] { 0 })
            && accepted.Translations.SequenceEqual(new[] { "หนึ่ง", "" }), "A caption that found no place counts as shown.");

        var good = await stand.Shot(picture, "หนึ่ง", "สอง");
        await view.PresentAsync(good, publish: true, default);
        var layer = stand.Layer;
        await view.PresentPendingAsync(await stand.Shot(picture, "…", "…"), default);
        Require(layer.Length > 0 && !stand.Layer.SequenceEqual(layer), "The pending marks did not replace the captions, so nothing is checked here.");
        int told = stand.Told.Count;
        // Each caption is short enough alone; both together are more than one layout may work on.
        await view.PresentAsync(await stand.Shot(picture, new string('W', 1000), new string('W', 1000)), publish: true, default);
        Require(stand.Layer.SequenceEqual(layer) && !stand.Since(told).Any(what => what is "accepted" or "drawn"),
            "A layout that failed did not leave the captions from before.");
        Console.WriteLine("PASS page view: a caption without a place is not accepted, and a failed layout is rolled back.");
    }

    /// <summary>What was proved on the page before stays on a rescan: the style of a region that stands, and the size of its caption.</summary>
    private static async Task Rescan()
    {
        // The other samples on the page change the size of an ordinary caption, so only a kept size stays.
        var (before, after) = (Picture(19, 21, 25, 27, 28, 29), Picture(19, 21, 20, 26));
        async Task<(double[] Before, double[] After, PreparedCaptionStyles Styles)> Sizes(bool turned)
        {
            using var stand = new Stand();
            string[] Thai(TextRegion[] regions) => regions.Select(_ => "ข้อความ").ToArray();
            var shown = await stand.Shot(before, Thai(before.Regions));
            await stand.View.PresentAsync(shown, publish: true, default);
            double[] first = stand.Captions.Select(caption => caption.FontSize).ToArray();
            var stands = after.Regions[..2];
            var sizes = stand.View.KeepCalibrationAsync(before.Frame, after.Frame, stands, default);
            if (turned) stand.Generation++;
            await sizes;
            stand.Generation = 1;
            var styles = shown.CaptionStyles! with { Profiles = shown.CaptionStyles!.Profiles.Select(profile => profile with { Foreground = Colors.Purple }).ToArray() };
            styles = await stand.View.PrepareAsync(after.Frame, after.Regions, Thai(after.Regions),
                await stand.View.EvidenceAsync(after.Frame, after.Regions, default), default, stands, styles);
            await stand.View.PresentAsync(await stand.Shot(after, Thai(after.Regions)), publish: true, default);
            return (first, stand.Captions.Select(caption => caption.FontSize).ToArray(), styles);
        }
        var (kept, lost) = (await Sizes(turned: false), await Sizes(turned: true));
        Require(kept.After.Take(2).SequenceEqual(kept.Before.Take(2)) && !lost.After.Take(2).SequenceEqual(lost.Before.Take(2)),
            $"A rescan changed the size of captions that stand: {string.Join(", ", kept.Before)} -> {string.Join(", ", kept.After)}; "
            + $"or a page that is gone kept them: {string.Join(", ", lost.After)}.");
        Require(kept.Styles.Profiles.Select(profile => profile.Foreground == Colors.Purple).SequenceEqual(new[] { true, true, false, false }),
            "A rescan measured styles again that were proved before.");
        Console.WriteLine("PASS page view: a rescan keeps the proved styles and the caption sizes of what stands.");
    }

    /// <summary>Lettering that was read again is measured, however much of the page has been measured before.</summary>
    private static async Task SecondReading()
    {
        using var stand = new Stand();
        var (frame, regions) = Picture(19);
        // No region goes without because of those before it: copies of a wide region, one pixel apart, are over a million pixels.
        var crowd = Enumerable.Range(0, 17).Select(n => regions[0] with { Bounds = new Rectangle(40, 180 + n, 190, 190) }).Append(regions[0]).ToArray();
        Require((await stand.View.EvidenceAsync(frame, crowd, default))[^1]?.LetterHeight is not null, "The last region of a crowded page was not measured.");
        var again = await stand.View.EvidenceAsync(frame, regions, default, recovered: true);
        Require(again[0]?.LetterHeight is not null, "Lettering that was read again was not measured.");
        Console.WriteLine("PASS page view: the last region of a crowded page is measured, and so is lettering that was read again.");
    }

    /// <summary>The pass sees the session's own version, also when nobody cancels it.</summary>
    private static async Task Session()
    {
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        var told = new List<string>();
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var bitmap = new Bitmap(600, 300);
        using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.White);
        var session = new LiveTranslationSession(new LocalTranslator(), overlay, told.Add);
        UIElement[] Layer() => ((Canvas)overlay.Content).Children.Cast<UIElement>().ToArray();
        var layer = Array.Empty<UIElement>();
        int before = 0, deliveries = 0;
        ScreenCapture.Marker = 19;
        try
        {
            // Only the first caption comes before the turn. Several requests are on their way at once, and each delivers what it named.
            var turned = new Lazy<Task>(async () => {
                await shown.Task.WaitAsync(stop.Token);
                await overlay.Dispatcher.InvokeAsync(() => {
                    typeof(LiveTranslationSession).GetField("_version", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, 1);
                    (before, layer) = (told.Count, Layer());
                }, DispatcherPriority.ApplicationIdle);
            });
            LocalTranslator.DeliverPassage = async (passage, progress) => {
                if (Interlocked.Increment(ref deliveries) > 1) await turned.Value;
                await progress(passage);
            };
            var result = await session.RunPassAsync(new(bitmap, new Rectangle(0, 0, 600, 300), 0, "ja-comic", "th", HideOriginals: true, Overwrite: true, Provisional: true,
                    Task.CompletedTask, 0, new byte[32], 0, new ScrollAlignment.ChromeEvidence()), SubtitleStyle.Overwrite, 6,
                CaptionStyles.ResolveInstalled(new CaptionStyleOptions()), (_, _) => { }, _ => told.Add("published"), _ => true,
                _ => { told.Add("accepted"); shown.TrySetResult(); }, stop.Token);
            await overlay.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Require(deliveries >= 2 && layer.Length > 0, "The page did not turn between two captions, so nothing is checked here.");
            Require(result is null && told.Count == before && Layer().SequenceEqual(layer),
                "Q8: a pass went on after the session's version had risen: " + string.Join(", ", told.Skip(before)));
        }
        finally { LocalTranslator.DeliverPassage = null; ScreenCapture.Marker = 1; overlay.Close(); }
        Console.WriteLine("PASS page view: a pass that the session started stops when the session's version rises.");
    }

    /// <summary>A reading whose pixels the reader cannot vouch for is read again on the next look.</summary>
    private static async Task Unproved()
    {
        var overlay = new SubtitleOverlay { Opacity = 0, ShowActivated = false };
        using var bitmap = new Bitmap(600, 300);
        using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.White);
        var session = new LiveTranslationSession(new LocalTranslator(), overlay, _ => { });
        Task<PageFrame?> Look(PageFrame? shown) => session.RunPassAsync(new(bitmap, new Rectangle(0, 0, 600, 300), 0, "ja", "th", HideOriginals: true, Overwrite: true,
                Provisional: true, Task.CompletedTask, 0, new byte[32], 0, new ScrollAlignment.ChromeEvidence(), Shown: shown), SubtitleStyle.Overwrite, 6,
            CaptionStyles.ResolveInstalled(new CaptionStyleOptions()), (_, _) => { }, _ => { }, _ => true, null, default);
        ScreenCapture.Marker = 19;
        try
        {
            foreach (bool proved in new[] { true, false })
            {
                SpatialOcr.InputProof = proved;
                await Look(await Look(null));
                Require(SpatialOcr.KnownRequests[^1].Length == (proved ? 3 : 0),
                    proved ? "A proved reading was read again." : "A reading without proof of its pixels was taken as known.");
            }
        }
        finally { SpatialOcr.InputProof = true; ScreenCapture.Marker = 1; overlay.Close(); }
        Console.WriteLine("PASS page view: only a reading with proof of its pixels is known to the next look.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
