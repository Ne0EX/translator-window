using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Translumo.Local;

/// <summary>One UI Automation element reduced to what reading scope needs; checks build these as recorded trees.</summary>
internal sealed record ScopeNode(string ControlType, Rectangle Bounds, bool Offscreen, IReadOnlyList<ScopeNode> Children)
{
    public ScopeNode(string controlType, Rectangle bounds, params ScopeNode[] children) : this(controlType, bounds, false, children) { }
}

/// <summary>Where the source content of a capture is, in desktop pixels; null keeps the whole capture.</summary>
internal interface IReadingScopeProvider
{
    Task<Rectangle[]?> ScopeAsync(Rectangle captureBounds, CancellationToken token);
}

internal static class ReadingScope
{
    // A large image is page evidence; a separate graphics group can establish a mixed canvas reader.
    internal const double PageShare = 0.4;
    internal const int MinImageSide = 200;

    /// <summary>The active document's images as a region mask, the document itself when images are missing or
    /// ambiguous, or null (whole capture) when no visible document is known.</summary>
    internal static Rectangle[]? Resolve(ScopeNode? root, bool complete, Rectangle frame)
    {
        if (root is null) return null;
        var documents = new List<ScopeNode>();
        void Outermost(ScopeNode node)
        {
            if (node.ControlType == "Document") { documents.Add(node); return; }
            foreach (var child in node.Children) Outermost(child);
        }
        Outermost(root);
        // Minimized or cloaked browsers report documents tens of thousands of pixels away while not "offscreen".
        var visible = documents.Where(node => !node.Offscreen && Area(node.Bounds) > 0
                && Area(Rectangle.Intersect(node.Bounds, frame)) * 2 >= Area(node.Bounds)).ToArray();
        long widest = visible.Select(node => Area(Rectangle.Intersect(node.Bounds, frame))).DefaultIfEmpty().Max();
        // Chromium also lists empty documents about as large as the live page (a pixel apart): the one holding content wins.
        var document = visible.Where(node => Area(Rectangle.Intersect(node.Bounds, frame)) * 10 >= widest * 9)
            .MaxBy(node => Descendants(node).Count());
        if (document is null) return null;
        var view = Rectangle.Intersect(document.Bounds, frame);
        // A truncated read may have missed the story's images; the document alone still removes browser chrome.
        if (!complete) return new[] { view };
        var content = Descendants(document).ToArray();
        var images = content.Where(node => node.ControlType == "Image" && !node.Offscreen
                && Math.Min(node.Bounds.Width, node.Bounds.Height) >= MinImageSide && node.Bounds.IntersectsWith(view))
            .ToArray();
        // Without a page-sized image (canvas readers, only ads) the story may be elsewhere in the document.
        bool page = images.Any(node => node.Bounds.Height >= document.Bounds.Height * PageShare
            || node.Bounds.Width >= document.Bounds.Width * PageShare);
        var mask = images.Select(node => Rectangle.Intersect(node.Bounds, view)).Distinct().ToArray();
        long largestImage = mask.Select(Area).DefaultIfEmpty().Max();
        bool canvas = content.Any(node => node.ControlType is "Canvas" or "Custom" or "Group" && !node.Offscreen
            && Math.Min(node.Bounds.Width, node.Bounds.Height) >= MinImageSide
            && !Descendants(node).Any(images.Contains)
            && Area(Rectangle.Intersect(node.Bounds, view)) >= largestImage / 2
            && UnionArea(mask.Select(image => Rectangle.Intersect(image, node.Bounds)).Where(area => !area.IsEmpty).ToArray())
                * 2 < Area(Rectangle.Intersect(node.Bounds, view)));
        return page && !canvas ? mask : new[] { view };
    }

    /// <summary>Drops capture-local regions outside the desktop scope; a passage stays whole if any part is inside.</summary>
    internal static IReadOnlyList<TextRegion> Keep(IReadOnlyList<TextRegion> regions, Rectangle[]? scope, Rectangle capture)
    {
        if (scope is null) return regions;
        var local = scope.Select(area => area with { X = area.X - capture.X, Y = area.Y - capture.Y }).ToArray();
        // A third suffices: lettering on a page edge or across the gutter of a spread must survive.
        bool Inside(Rectangle bounds) => local.Any(area => Area(Rectangle.Intersect(area, bounds)) * 3 >= Area(bounds));
        var passages = regions.Where(region => region.PassageId is not null && Inside(region.Bounds))
            .Select(region => region.PassageId).ToHashSet(StringComparer.Ordinal);
        var kept = regions.Where(region => region.PassageId is null ? Inside(region.Bounds) : passages.Contains(region.PassageId))
            .ToArray();
        return kept.Length == regions.Count ? regions : kept;
    }

    private static IEnumerable<ScopeNode> Descendants(ScopeNode node)
        => node.Children.SelectMany(child => Descendants(child).Prepend(child));

    private static long UnionArea(Rectangle[] rectangles)
    {
        var edges = rectangles.SelectMany(rectangle => new[] { rectangle.Left, rectangle.Right }).Distinct().Order().ToArray();
        long area = 0;
        for (int index = 1; index < edges.Length; index++)
        {
            int bottom = int.MinValue;
            foreach (var rectangle in rectangles.Where(rectangle => rectangle.Left < edges[index]
                         && rectangle.Right > edges[index - 1]).OrderBy(rectangle => rectangle.Top))
            {
                area += (long)(edges[index] - edges[index - 1]) * Math.Max(0, rectangle.Bottom - Math.Max(bottom, rectangle.Top));
                bottom = Math.Max(bottom, rectangle.Bottom);
            }
        }
        return area;
    }

    private static long Area(Rectangle bounds) => bounds.Width <= 0 || bounds.Height <= 0 ? 0 : (long)bounds.Width * bounds.Height;
}

/// <summary>Reads one window's documents and images through UI Automation, one bounded read at a time.</summary>
internal sealed class UiaReadingScope : IReadingScopeProvider
{
    internal const int MaxNodes = 4000;
    internal static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(400);
    private readonly nint _window;
    private readonly Func<nint, (ScopeNode? Root, bool Complete)> _read;
    private readonly object _gate = new();
    private Task<(ScopeNode? Root, bool Complete)>? _reading;

    internal UiaReadingScope(nint window, Func<nint, (ScopeNode? Root, bool Complete)>? read = null)
        => (_window, _read) = (window, read ?? Read);

    public async Task<Rectangle[]?> ScopeAsync(Rectangle captureBounds, CancellationToken token)
    {
        Task<(ScopeNode? Root, bool Complete)> reading;
        lock (_gate)
        {
            // A cross-process call cannot be aborted; while one overruns, frames keep the whole capture instead of queuing more.
            if (_reading is { IsCompleted: false }) return null;
            reading = _reading = Task.Factory.StartNew(() => _read(_window), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        _ = reading.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        try
        {
            var (root, complete) = await reading.WaitAsync(Budget, token);
            return ReadingScope.Resolve(root, complete, captureBounds);
        }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            return null; // Slow or failed accessibility never hides text: keep the whole capture.
        }
    }

    private static (ScopeNode? Root, bool Complete) Read(nint window)
    {
        var request = new CacheRequest { TreeScope = TreeScope.Subtree, AutomationElementMode = AutomationElementMode.None,
            TreeFilter = new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Image),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Custom)) };
        request.Add(AutomationElement.ControlTypeProperty);
        request.Add(AutomationElement.BoundingRectangleProperty);
        request.Add(AutomationElement.IsOffscreenProperty);
        // One cross-process request fetches the whole filtered subtree; a per-node walk costs ~1.5 ms a node.
        var root = AutomationElement.FromHandle(window).GetUpdatedCache(request);
        int nodes = 0;
        ScopeNode Convert(AutomationElement element)
        {
            nodes++;
            var rect = element.Cached.BoundingRectangle;
            var bounds = rect.IsEmpty ? Rectangle.Empty : Rectangle.FromLTRB((int)Math.Floor(rect.Left), (int)Math.Floor(rect.Top),
                (int)Math.Ceiling(rect.Right), (int)Math.Ceiling(rect.Bottom));
            var children = new List<ScopeNode>();
            foreach (AutomationElement child in element.CachedChildren)
            {
                if (nodes >= MaxNodes) break;
                children.Add(Convert(child));
            }
            return new(element.Cached.ControlType.ProgrammaticName.Replace("ControlType.", ""), bounds, element.Cached.IsOffscreen, children);
        }
        var tree = Convert(root);
        return (tree, nodes < MaxNodes);
    }
}
