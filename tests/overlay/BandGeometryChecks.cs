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

        foreach (var channels in new[] { new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 },
            new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 } })
        {
            var rotated = (byte[])pixels.Clone();
            for (int i = 0; i < pixels.Length; i += 4)
                for (int c = 0; c < 3; c++) rotated[i + c] = pixels[i + channels[c]];
            Color Rotate(Color color)
            {
                var values = new[] { color.B, color.G, color.R };
                return Color.FromRgb(values[channels[2]], values[channels[1]], values[channels[0]]);
            }
            var result = DisplayLettering.MeasureBand(rotated, width, height, source, default, true);
            Require(result is { LetterHeight: 40 } && result.Value.CoreFootprint == measured.Value.CoreFootprint
                && result.Value.Ink == Rotate(measured.Value.Ink) && result.Value.Outline == Rotate(measured.Value.Outline),
                "All six channel permutations preserve band geometry and sample the actual core/ring colours.");
            Require(DisplayLettering.TryCreate(rotated, width, height, source, default) is { } rebuilt
                && rebuilt.Ink == Rotate(measured.Value.Ink) && rebuilt.Outline == Rotate(measured.Value.Outline),
                "Band reconstruction must use the same hue-independent mask as measurement.");
        }

        byte[] RingColours(Func<int, Color> colour)
        {
            var sample = Frame();
            for (int y = source.Top; y < source.Bottom; y++) for (int x = source.Left; x < source.Right; x++)
            {
                int i = (y * width + x) * 4;
                if (sample[i + 2] != 230 || sample[i + 1] != 40 || sample[i] != 60) continue;
                var c = colour(x);
                sample[i] = c.B; sample[i + 1] = c.G; sample[i + 2] = c.R;
            }
            return sample;
        }
        var primaries = new[] { Color.FromRgb(230, 40, 60), Color.FromRgb(60, 230, 40), Color.FromRgb(40, 60, 230) };
        var mixed = RingColours(x => primaries[Math.Min(2, (x - source.Left) * 3 / source.Width)]);
        Require(DisplayLettering.MeasureBand(mixed, width, height, source, default, true) is null
            && DisplayLettering.TryCreate(mixed, width, height, source, default) is null,
            "Three unlike primary bands cannot be averaged into a nonexistent outline or reconstructed as one band.");
        var samePrimary = RingColours(x => x < source.Left + source.Width / 2
            ? Color.FromRgb(230, 10, 20) : Color.FromRgb(230, 160, 20));
        Require(DisplayLettering.MeasureBand(samePrimary, width, height, source, default, true) is null,
            "Red and orange with the same dominant channel still need one consistent measured colour.");
        var variation = RingColours(x => x % 2 == 0 ? primaries[0] : Color.FromRgb(220, 50, 65));
        Require(DisplayLettering.MeasureBand(variation, width, height, source, default, true)
            is { LetterHeight: 40 }, "Small colour variation from antialiasing must retain qualified band lettering.");
        var minority = RingColours(x => x < source.Left + 14 ? primaries[1] : primaries[0]);
        Require(DisplayLettering.MeasureBand(minority, width, height, source, default, true)
            is { Outline: var dominantOutline, LetterHeight: 40 } && dominantOutline == primaries[0],
            "A small art-colour minority must not tint the dominant measured outline.");

        byte[] ThinBands(bool interior)
        {
            var sample = Frame();
            for (int y = source.Top; y < source.Bottom; y++) for (int x = source.Left; x < source.Right; x++)
            {
                int i = (y * width + x) * 4;
                if (sample[i + 2] != 230 || sample[i + 1] != 40 || sample[i] != 60) continue;
                int row = (y - source.Top) % (interior ? 4 : 2);
                // Half-coverage of the red paint on gray produces this boundary blend; its centre stays red.
                Color c = row == 0 ? Color.FromRgb(180, 180, 180)
                    : !interior || row == 2 ? primaries[0] : Color.FromRgb(205, 110, 120);
                sample[i] = c.B; sample[i + 1] = c.G; sample[i + 2] = c.R;
            }
            return sample;
        }
        Require(DisplayLettering.MeasureBand(ThinBands(true), width, height, source, default, true)
            is { Outline: var interiorOutline, LetterHeight: 40 } && interiorOutline == primaries[0],
            "One-pixel antialiasing around thin paint strips cannot corrupt their actual interior colour.");
        Require(DisplayLettering.MeasureBand(ThinBands(false), width, height, source, default, true) is null,
            "One-pixel paint strips have no interior sample and must abstain instead of inventing a colour.");

        var art = Frame();
        var whiteOnly = Frame();
        for (int i = 0; i < whiteOnly.Length; i += 4)
            if (whiteOnly[i] == 30 && whiteOnly[i + 1] == 230 && whiteOnly[i + 2] == 255)
                whiteOnly[i] = whiteOnly[i + 1] = whiteOnly[i + 2] = 255;
        Require(DisplayLettering.MeasureBand(whiteOnly, width, height, source, default, true)
            is { Ink: var whiteInk, LetterHeight: 40 } && whiteInk == Colors.White,
            "Repeated white lettering on a qualified chromatic band needs no yellow core.");
        Require(DisplayLettering.MeasureBand(Frame(glyphs: 0), width, height, source, default, true) is null,
            "A lone white art component does not establish white-only lettering.");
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
