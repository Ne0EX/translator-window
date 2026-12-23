using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using PageFrame = Tsuzuki.Local.LiveTranslationSession.TranslatedFrame;

namespace Tsuzuki.Local;

/// <summary>The caption window as one pass sees it. The app and the replay harness use this same class; only the callbacks
/// differ, and they all run on the UI thread.</summary>
internal sealed class OverlayPageView(SubtitleOverlay overlay, Action<string> status, Func<int> generation, PagePass.Page page,
    SubtitleStyle style, int padding, CaptionStyleProfile profile, PassTrace trace) : IPageView, IDisposable
{
    private readonly UiProbe ui = new(overlay.Dispatcher);
    // The page state of this pass's last draw, and which draw that was.
    private (PageFrame Page, long Render)? drawn;
    private readonly bool japaneseToThai = page.Source.Split('-', 2)[0] == "ja" && page.Target == "th";

    /// <summary>Takes a page state that is ready to be held, drawn or not.</summary>
    internal Action<PageFrame>? Published { get; init; }
    /// <summary>Whether this frame is the one the captions belong to now.</summary>
    internal Func<BitmapSource?, bool>? Holds { get; init; }
    /// <summary>Takes the page state now drawn, without the captions that found no place; null when the page was cleared.</summary>
    internal Action<PageFrame?>? Accepted { get; init; }
    /// <summary>Called after a draw, in the same item, by a build that saves what the reader sees.</summary>
    internal Action<CancellationToken>? Drawn { get; init; }

    public int Generation => generation();
    public object UiTime() => ui.Totals();
    public void Dispose() => ui.Dispose();

    private bool Current(CancellationToken token) => generation() == page.Generation && !token.IsCancellationRequested;
    private Task<T> OnUi<T>(Func<T> work) => overlay.Dispatcher.InvokeAsync(() => ui.Block(work)).Task;

    public void Status(string text) => overlay.Dispatcher.BeginInvoke(() => { if (generation() == page.Generation) status(text); });

    public Task<SourceStyleEvidence?[]> EvidenceAsync(BitmapSource frame, IReadOnlyList<TextRegion> regions, CancellationToken token, bool recovered = false)
        => recovered ? overlay.PrepareRecoveredStyleEvidenceAsync(frame, regions, token)
            : overlay.PrepareStyleEvidenceAsync(frame, regions, profile.AutoStyling, token);

    public Task<PreparedCaptionStyles> PrepareAsync(BitmapSource frame, IReadOnlyList<TextRegion> regions, IReadOnlyList<string> targets,
        IReadOnlyList<SourceStyleEvidence?> evidence, CancellationToken token, IReadOnlyList<TextRegion>? retainedRegions = null,
        PreparedCaptionStyles? retained = null)
        => overlay.PrepareCaptionStylesAsync(frame, regions, targets, evidence, profile, token, retainedRegions, retained);

    public bool Fits(PreparedCaptionStyles? prepared) => overlay.DisplayFitsCurrent(prepared);

    public Task KeepCalibrationAsync(BitmapSource previous, BitmapSource frame, IReadOnlyList<TextRegion> regions, CancellationToken token)
        => OnUi(() => {
            if (Current(token)) overlay.RetainSizeCalibration(previous, frame, regions, regions);
            return true;
        });

    public Task PublishAsync(PageFrame shot, CancellationToken token) => OnUi(() => {
        if (Current(token)) Published?.Invoke(shot);
        return true;
    });

    public Task<bool> PresentAsync(PageFrame shot, bool publish, CancellationToken token) => OnUi(() => Present(shot, publish, token));

    private bool Present(PageFrame shot, bool publish, CancellationToken token)
    {
        if (!Current(token) || !overlay.DisplayFitsCurrent(shot.CaptionStyles)) return false;
        if (publish) Published?.Invoke(shot);
        if (Holds?.Invoke(shot.Frame) == false) return false;
        if (drawn is { } last && last.Render == overlay.RenderGeneration && Same(last.Page, shot)) return true;
        try
        {
            long started = Stopwatch.GetTimestamp();
            overlay.RenderPrepared(page.Bounds, shot.Regions, shot.Translations, style, shot.PreparedStyles, padding, shot.Frame, japaneseToThai,
                allowMissingTranslations: true, captionStyle: profile, cancellationToken: token, canonicalPassages: shot.CanonicalPassages,
                reveal: true, preparedCaptions: shot.CaptionStyles);
            overlay.ConfirmRender();
            drawn = (shot, overlay.RenderGeneration);
            double milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            trace.Stage("render", new { milliseconds, ready = shot.CanonicalPassages!.SelectMany(passage => passage.RegionIndices).Distinct().Count(),
                regions = shot.Regions.Count }, milliseconds);
            Accepted?.Invoke(LiveTranslationSession.RetainPlacedCaptions(shot, overlay.Outcomes));
            trace.Shown("render-progressive", new { newCaptions = Reveals(overlay) });
            Drawn?.Invoke(token);
        }
        catch (SubtitleLayoutException error)
        {
            overlay.RestorePrevious();
            trace.Shown("rollback-progressive-layout-failed", new { limit = error.Limit });
        }
        return true;
    }

    // One state gives every shot of it the same lists, so nothing has to be compared inside them.
    internal static bool Same(PageFrame first, PageFrame second) => ReferenceEquals(first.Regions, second.Regions) && ReferenceEquals(first.Frame, second.Frame)
        && ReferenceEquals(first.Translations, second.Translations) && ReferenceEquals(first.CanonicalPassages, second.CanonicalPassages)
        && ReferenceEquals(first.CaptionStyles, second.CaptionStyles);

    public Task PresentPendingAsync(PageFrame shot, CancellationToken token) => OnUi(() =>
    {
        if (!Current(token) || Holds?.Invoke(shot.Frame) == false || !overlay.DisplayFitsCurrent(shot.CaptionStyles)) return false;
        try
        {
            bool overwrite = style == SubtitleStyle.Overwrite;
            overlay.RenderPrepared(page.Bounds, shot.Regions, shot.Regions.Select(_ => overwrite ? "" : "\u2026").ToArray(), style, shot.PreparedStyles,
                padding, shot.Frame, allowMissingTranslations: overwrite, captionStyle: profile, cancellationToken: token, preparedCaptions: shot.CaptionStyles);
            trace.Shown("render-provisional", null);
        }
        // Continue translating; the final caption may fit differently.
        catch (SubtitleLayoutException error) { trace.Stage("provisional-layout-failed", new { limit = error.Limit }); }
        return true;
    });

    public Task<IReadOnlySet<int>> UnusedCleaningAsync(PageFrame shot, bool draw, CancellationToken token) => OnUi(() =>
    {
        if (draw) Present(shot, publish: false, token);
        return overlay.UnusedInpainting(shot.Frame!, shot.Regions, shot.CaptionStyles, token);
    });

    public Task ClearAsync(string reason, CancellationToken token) => OnUi(() =>
    {
        if (!Current(token)) return false;
        overlay.Clear();
        Accepted?.Invoke(null);
        trace.Shown(reason, null);
        return true;
    });

    internal static object[] Reveals(SubtitleOverlay overlay) => overlay.NewCaptions.Select(caption => (object)new {
        index = caption.Index,
        bounds = new[] { caption.Bounds.X, caption.Bounds.Y, caption.Bounds.Width, caption.Bounds.Height },
        center = new[] { caption.Bounds.X + caption.Bounds.Width / 2.0, caption.Bounds.Y + caption.Bounds.Height / 2.0 }
    }).ToArray();
}
