using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using Translumo.Local;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static void CheckBandGeometry()
    {
        const int width = 360, height = 160;
        var source = new Rectangle(40, 50, 280, 60);
        byte[] Frame(int glyphs = 3, bool clipped = false, bool red = true)
        {
            var pixels = new byte[width * height * 4];
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            Fill(pixels, source, red ? Color.FromRgb(230, 40, 60) : Colors.Navy);
            for (int glyph = 0; glyph < glyphs; glyph++)
                Fill(pixels, new Rectangle(70 + glyph * 75, clipped ? 41 : 60, 20, 40), Color.FromRgb(255, 230, 30));
            if (!clipped) Fill(pixels, new Rectangle(260, 65, 20, 30), Colors.White);
            return pixels;
        }
        void Fill(byte[] pixels, Rectangle bounds, Color color)
        {
            for (int y = bounds.Top; y < bounds.Bottom; y++) for (int x = bounds.Left; x < bounds.Right; x++)
            {
                int i = (y * width + x) * 4;
                pixels[i] = color.B; pixels[i + 1] = color.G; pixels[i + 2] = color.R;
            }
        }
        void Require(bool pass, string message) { if (!pass) throw new InvalidOperationException(message); }
        var pixels = Frame();
        var plain = DisplayLettering.MeasureBand(pixels, width, height, source, default);
        var measured = DisplayLettering.MeasureBand(pixels, width, height, source, default, measureGeometry: true);
        Require(plain is { CoreFootprint: null, LetterHeight: null }, "Render-path band sampling must not run glyph geometry.");
        Require(measured is { LetterHeight: 40, CoreFootprint: { } footprint }
            && footprint == new Rect(70, 60, 210, 40), "Three 40px yellow cores and the smaller white suffix have literal native bounds.");
        Require(DisplayLettering.BandGeometryBounds(source, width, height) == new Rectangle(31, 41, 298, 78),
            "Band geometry reserves its literal 23244-pixel native envelope before scanning.");
        Require(measured!.Value.Ink == plain!.Value.Ink && measured.Value.Highlight == plain.Value.Highlight
            && measured.Value.Outline == plain.Value.Outline, "Geometry must not change frozen band colour sampling.");
        Require(measured == DisplayLettering.MeasureBand((byte[])pixels.Clone(), width, height, source, default, true),
            "Band geometry records compare by scalar value across identical frames.");

        var art = Frame();
        Fill(art, new Rectangle(31, 41, 298, 10), Colors.White);
        Fill(art, new Rectangle(40, 42, 20, 6), Color.FromRgb(255, 230, 30));
        var guarded = DisplayLettering.MeasureBand(art, width, height, source, default, true);
        Require(guarded is { LetterHeight: 40, CoreFootprint: { } guardedFootprint }
            && guardedFootprint == new Rect(70, 60, 210, 40), "Off-box yellow art and edge-connected white art cannot grow the core footprint.");
        Require(DisplayLettering.MeasureBand(Frame(glyphs: 1), width, height, source, default, true)
            is { CoreFootprint: null, LetterHeight: null }, "Fewer than three substantial glyphs leaves geometry unknown while preserving band colours.");
        Require(DisplayLettering.MeasureBand(Frame(clipped: true), width, height, source, default, true)
            is { CoreFootprint: null, LetterHeight: null }, "Cores clipped at the measurement envelope do not prove complete glyph size.");
        Require(DisplayLettering.MeasureBand(Frame(red: false), width, height, source, default, true) is null,
            "Yellow shapes without a qualified red band must remain unknown.");
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        bool cancelled = false;
        try { DisplayLettering.MeasureBand(pixels, width, height, source, cancellation.Token, true); }
        catch (OperationCanceledException) { cancelled = true; }
        Require(cancelled, "Band geometry observes cancellation.");

        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 32; i++) DisplayLettering.MeasureBand(pixels, width, height, source, default, true);
        watch.Stop();
        Require(watch.ElapsedMilliseconds < 3000, $"32 bounded band measurements exceeded 3000 ms: {watch.Elapsed.TotalMilliseconds:F1} ms.");
        Console.WriteLine($"PASS band core geometry: literal 40px/210x40, art/clipping/unknown/value/cancellation guards; 32 measurements {watch.Elapsed.TotalMilliseconds:F1} ms (<3000 ms).");
    }
}
