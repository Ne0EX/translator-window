using System;
using System.Diagnostics;
using System.Threading;
using Translumo.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static void CheckSourceContextHeadings()
    {
        const int width = 800, height = 600;
        byte[] Canvas(byte red = 255, byte green = 255, byte blue = 255)
        {
            var pixels = new byte[width * height * 4];
            for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
            {
                bool panel = x >= 80 && x < 720 && y >= 60 && y < 560;
                int at = (y * width + x) * 4;
                pixels[at] = panel ? blue : (byte)80; pixels[at + 1] = panel ? green : (byte)80;
                pixels[at + 2] = panel ? red : (byte)80; pixels[at + 3] = 255;
            }
            return pixels;
        }
        var contents = new[] { new TextRegion("??", new Rectangle(610, 110, 30, 90)),
            new TextRegion("?????", new Rectangle(400, 180, 30, 240)) };
        var measured = new SourceStyleEvidence(LetterHeight: 30);
        var white = Canvas();
        var index = SourceStyleCache.MeasureHeadingContext(white, width, height, contents, 0, measured, 20);
        Require(index.Heading && index.SampledPixels is > 100 and <= 16_384,
            "The literal 30px ?? on a framed index panel is a heading above 20px body.");
        CheckUncertainHeadingFallback();
        var series = new[] { new TextRegion("???????", new Rectangle(610, 110, 30, 210)), contents[1] };
        var color = SourceStyleCache.MeasureHeadingContext(Canvas(176, 32, 81), width, height, series, 0, measured, 20);
        Require(color.Heading, "The literal 30px isolated series line on a colored cover has the same source-context cue.");
        var controlPixels = new byte[2000 * 1200 * 4];
        for (int y = 0; y < 1200; y++) for (int x = 0; x < 2000; x++)
        {
            byte shade = x >= 1551 && x < 1796 && y >= 325 && y < 1090 ? (byte)255 : (byte)80;
            int at = (y * 2000 + x) * 4;
            controlPixels[at] = controlPixels[at + 1] = controlPixels[at + 2] = shade; controlPixels[at + 3] = 255;
        }
        var prose = new[] { new TextRegion("\u300c\u7687\u540e\u77f3\u4e4b\u65e5\u58f2\u300d\u306b\u3064\u3044\u3066\u3002", new Rectangle(1653, 362, 56, 401)) };
        var controlScale = new SourceStyleEvidence(LetterHeight: 29);
        Require(!SourceStyleCache.MeasureHeadingContext(controlPixels, 2000, 1200, prose, 0, controlScale, 24).Heading,
            "A complete sentence in a frame with the control region's geometry is not an isolated heading.");
        var heading = new[] { prose[0] with { Text = "\u7687\u540e\u77f3\u4e4b\u65e5\u58f2" } };
        Require(SourceStyleCache.MeasureHeadingContext(controlPixels, 2000, 1200, heading, 0, controlScale, 24).Heading,
            "A non-sentence heading with the same frame and scale retains its contextual cue.");
        var balloon = new byte[width * height * 4];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            double outer = (x - 625) * (x - 625) / 6400.0 + (y - 155) * (y - 155) / 10000.0;
            double inner = (x - 625) * (x - 625) / 5776.0 + (y - 155) * (y - 155) / 9216.0;
            byte shade = outer <= 1 && inner >= 1 ? (byte)0 : (byte)255;
            int at = (y * width + x) * 4;
            balloon[at] = balloon[at + 1] = balloon[at + 2] = shade; balloon[at + 3] = 255;
        }
        var shout = new[] { new TextRegion("???", new Rectangle(610, 110, 30, 90)), contents[1] };
        Require(!SourceStyleCache.MeasureHeadingContext(balloon, width, height, shout, 0, measured, 20).Heading,
            "A short 1.5x shouted balloon without exclamation punctuation must not become a heading.");
        Require(!SourceStyleCache.MeasureHeadingContext(white, width, height, shout, 0, measured, 20,
            knownBalloon: true).Heading, "An independently known balloon vetoes a framed-context cue.");
        Require(!SourceStyleCache.MeasureHeadingContext(white, width, height, contents, 0,
            new SourceStyleEvidence(LetterHeight: 22), 20).Heading,
            "A 22px line beside 20px body has no larger-heading scale cue.");
        Require(!SourceStyleCache.MeasureHeadingContext(white, width, height, contents, 0,
            new SourceStyleEvidence(LetterHeight: 30, ScaleIsEstimate: true), 20).Heading,
            "Context estimates cannot supply the larger-heading scale cue.");
        var adjacent = new[] { contents[0], new TextRegion("??", new Rectangle(575, 110, 30, 90)) };
        Require(!SourceStyleCache.MeasureHeadingContext(white, width, height, adjacent, 0, measured, 20).Heading,
            "A 5px neighboring-line gap does not prove an isolated heading above 20px body.");
        var plain = new byte[width * height * 4]; Array.Fill(plain, (byte)255);
        Require(!SourceStyleCache.MeasureHeadingContext(plain, width, height, contents, 0, measured, 20).Heading,
            "Open paper and top-third position alone do not establish a framed heading.");
        var shifted = new byte[width * height * 4];
        Array.Fill(shifted, (byte)80);
        for (int y = 260; y < height; y++) for (int x = 80; x < 720; x++)
        { int at = (y * width + x) * 4; shifted[at] = shifted[at + 1] = shifted[at + 2] = shifted[at + 3] = 255; }
        var lower = new[] { new TextRegion("??", new Rectangle(610, 310, 30, 90)),
            new TextRegion("?????", new Rectangle(400, 380, 30, 200)) };
        Require(SourceStyleCache.MeasureHeadingContext(shifted, width, height, lower, 0, measured, 20).Heading,
            "A line near its panel top keeps its heading cue even below the capture's top third.");
        var denied = SourceStyleCache.MeasureHeadingContext(white, width, height, contents, 0, measured, 20, pixelBudget: 40);
        Require(!denied.Heading && denied.SampledPixels == 40, "A denied 40-pixel context budget abstains exactly at its limit.");
        using var cancel = new CancellationTokenSource(); cancel.Cancel(); bool cancelled = false;
        try { SourceStyleCache.MeasureHeadingContext(white, width, height, contents, 0, measured, 20, token: cancel.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        Require(cancelled, "Heading context honors cancellation before inspecting pixels.");
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < 100; i++) SourceStyleCache.MeasureHeadingContext(white, width, height, contents, 0, measured, 20);
        timer.Stop();
        Require(timer.ElapsedMilliseconds < 1000, $"100 bounded heading-context passes finish within 1000ms; got {timer.Elapsed.TotalMilliseconds:F1}ms.");
        Console.WriteLine($"heading-context: sourceCases=2 negativeCases=6 perRegionMax=16384 pixels repeated100Ms={timer.Elapsed.TotalMilliseconds:F1}");
    }
}
