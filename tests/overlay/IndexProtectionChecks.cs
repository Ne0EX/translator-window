using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Controls;
using Translumo.Local;
using Drawing = System.Drawing;

internal static partial class Program
{
    private static void CheckIndexProtection()
    {
        const int width = 960, height = 700;
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)255);
        // Undetected printed "12" below the first, shorter entry. The frame and pixels are constructed once.
        void Ink(int left, int top, int inkWidth, int inkHeight)
        {
            for (int y = top; y < top + inkHeight; y++)
            for (int x = left; x < left + inkWidth; x++)
            {
                int at = (y * width + x) * 4;
                pixels[at] = pixels[at + 1] = pixels[at + 2] = 0;
            }
        }
        Ink(808, 284, 4, 20);
        Ink(820, 284, 16, 4); Ink(832, 288, 4, 6);
        Ink(820, 294, 16, 4); Ink(820, 298, 4, 2); Ink(820, 300, 16, 4);
        TextRegion Region(string text, Drawing.Rectangle bounds) => new(text, bounds,
            TextCompleteness: SourceCompleteness.Complete,
            MembershipEvidence: PassageMembershipEvidence.SourceAnnotation,
            MembershipConfidence: PassageMembershipConfidence.Confirmed);
        var regions = new TextRegion[19];
        regions[0] = Region("目次", new Drawing.Rectangle(840, 80, 24, 80));
        for (int index = 0; index < 8; index++)
            regions[index + 1] = Region("その肆三輪山の大物主神", new Drawing.Rectangle(800 - index * 28, 140, 24, index == 0 ? 128 : 420));
        for (int index = 0; index < 10; index++)
            regions[index + 9] = Region("歴代天皇系図", new Drawing.Rectangle(420 - index * 28, 140, 24, 420));
        var translations = Enumerable.Repeat("เรื่องราวของภูเขาและทะเล", regions.Length).ToArray();
        translations[0] = "สารบัญ";
        var sources = regions.Select(region => region.Bounds).ToArray();
        var profile = CaptionStyles.ResolveInstalled(new CaptionStyleOptions());
        var profiles = Enumerable.Repeat(profile, regions.Length).ToArray();
        var visuals = new List<(Border Border, Drawing.Rectangle Bounds)>();
        var capture = new Drawing.Rectangle(0, 0, width, height);
        var method = typeof(SubtitleOverlay).GetMethod("TryRenderVerticalIndex", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The index render entry point is required for this regression.");
        var arguments = new object[] { capture, regions, translations, sources, pixels, capture, 1d, 1d,
            visuals, profiles, CancellationToken.None };
        var overlay = new SubtitleOverlay();
        try
        {
            bool Render() => (bool)method.Invoke(overlay, arguments)!;
            Require(!Render() && visuals.Count == 0,
                "A19-region index with one128px entry must reject the specialized grid before adding visuals over unknown page numbers.");
            Require(pixels[(284 * width + 808) * 4] == 0 && pixels[(303 * width + 835) * 4] == 0,
                "The literal undetected numeric strokes below the short entry remain in the source frame.");
            var timing = Stopwatch.StartNew();
            for (int iteration = 0; iteration < 1000; iteration++)
                Require(!Render() && visuals.Count == 0, "Repeated index qualification must preserve the short-column rejection.");
            timing.Stop();
            Require(timing.ElapsedMilliseconds < 1000,
                $"1000 index qualifications on one prebuilt frame must finish within1000ms; got {timing.Elapsed.TotalMilliseconds:F1}ms.");
            Console.WriteLine($"index-protection: regions=19 shortHeight=128 printedNumberTop=284 calls=1000 elapsedMs={timing.Elapsed.TotalMilliseconds:F1}");
        }
        finally { overlay.Close(); }
    }
}
