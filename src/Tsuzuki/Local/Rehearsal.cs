using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Tsuzuki.Local;

/// <summary>Two passes over a made-up page, on a window nobody sees. What the app and both workers do slowly the first time is then
/// done before the reader's first page.</summary>
internal static class Rehearsal
{
    /// <summary>No page of a session has it, so whoever measures pages can leave this pass out.</summary>
    internal const int Generation = -1;

    /// <summary>Ends with the pass, or soon after a cancel. A failure is on record and goes no further: a session meets its cause by itself.</summary>
    internal static Task RunAsync(SpatialOcr ocr, LocalTranslator translator, string source, string target, bool overwrite,
        CaptionStyleOptions caption, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.CompletedTask;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // A dispatcher of its own: the first layouts take more than a second, and the settings window must go on answering.
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.UnhandledException += (_, args) => { EventLog.WriteFault("item", args.Exception); args.Handled = true; };
            dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    // The second time costs half as much and takes another second off the reader's first caption.
                    for (int pass = 0; pass < 2 && !token.IsCancellationRequested; pass++)
                        await PassAsync(ocr, translator, source, target, overwrite, caption, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception error) { EventLog.WriteFault("item", error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
            ended.SetResult();
        }) { IsBackground = true, Name = "Rehearsal" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ended.Task;
    }

    private static async Task PassAsync(SpatialOcr ocr, LocalTranslator translator, string source, string target, bool overwrite,
        CaptionStyleOptions caption, CancellationToken token)
    {
        using var picture = Picture();
        var overlay = new SubtitleOverlay { Opacity = 0 };
        try
        {
            new WindowInteropHelper(overlay).EnsureHandle();
            var bounds = new Rectangle(Point.Empty, picture.Size);
            var style = overwrite ? SubtitleStyle.Overwrite : SubtitleStyle.Overlay;
            var profile = CaptionStyles.ResolveInstalled(caption) with { AutoStyling = ocr.Reading.AutoStyling };
            var page = new PagePass.Page(picture, bounds, Generation, source, target, HideOriginals: overwrite, overwrite, Provisional: true,
                translator.StartAsync(token), CaptureMs: 0, LiveTranslationSession.Fingerprint(picture), Stopwatch.GetTimestamp(), new ScrollAlignment.ChromeEvidence());
            var trace = new PassTrace(Generation, (_, _) => { });
            using var view = new OverlayPageView(overlay, _ => { }, () => Generation, page, style, 6, profile, trace);
            if (await new PagePass(ocr, translator, view, page, trace).RunAsync(token) is { } read)
                await view.PresentAsync(read, publish: false, token);   // the first draw with rebuilt art and coloured words
        }
        finally { overlay.Close(); }
    }

    /// <summary>A title over grey art, a balloon for each of the translator's slots, and a line in Latin letters, which is what the
    /// recognisers of Windows are asked about. All of its words are made up.</summary>
    private static Bitmap Picture()
    {
        var picture = new Bitmap(1600, 1200);
        using var canvas = Graphics.FromImage(picture);
        using var art = new HatchBrush(HatchStyle.Percent40, Color.Gray, Color.Gainsboro);
        using var line = new Pen(Color.Black, 4);
        using var rim = new Pen(Color.White, 16) { LineJoin = LineJoin.Round };
        using var family = new FontFamily("Yu Gothic");
        canvas.SmoothingMode = SmoothingMode.AntiAlias;
        canvas.Clear(Color.White);
        canvas.FillRectangle(art, 40, 40, 1520, 1120);
        void Write(string text, int size, int x, int y, bool down, Brush ink)
        {
            using var letters = new GraphicsPath();
            for (int n = 0; n < text.Length; n++)
                letters.AddString(text[n].ToString(), family, (int)FontStyle.Bold, size,
                    down ? new Point(x, y + n * size) : new Point(x + n * size, y), StringFormat.GenericTypographic);
            if (!down) canvas.DrawPath(rim, letters);
            canvas.FillPath(ink, letters);
        }
        Write("朝の散歩", 150, 480, 120, down: false, Brushes.Firebrick);
        Write("GOOD MORNING", 56, 460, 1080, down: false, Brushes.Black);
        string[][] balloons = { new[] { "川の方まで", "歩きたいな" }, new[] { "それなら橋で", "会いましょう" }, new[] { "お弁当を", "持って行くよ" }, new[] { "今日は空が", "とても青いね" } };
        for (int n = 0; n < balloons.Length; n++)
        {
            var balloon = new Rectangle(100 + n * 360, 480, 300, 560);
            canvas.FillEllipse(Brushes.White, balloon);
            canvas.DrawEllipse(line, balloon);
            for (int column = 0; column < 2; column++)
                Write(balloons[n][column], 44, balloon.X + 160 - column * 62, balloon.Y + 140, down: true, Brushes.Black);
        }
        return picture;
    }
}
