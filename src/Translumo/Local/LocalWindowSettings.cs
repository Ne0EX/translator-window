using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
namespace Translumo.Local;

internal enum ReadingMode { Fast, BestQuality, Custom }

internal sealed record LocalWindowSettings(string Source, string Target, string Python, string Model, bool Overwrite,
    int Padding, bool Comics = true, string CaptionRole = "Dialogue", string CaptionTypeface = "Leelawadee UI",
    string CaptionWeight = "Normal", string CaptionForeground = "#FF000000", string CaptionEffect = "Outline", int CaptionStyleVersion = 0,
    int SettingsVersion = 0, string Mode = "Fast", bool CustomInpainting = false, bool CustomAutoStyling = false,
    bool ModeNoticeShown = false, int AreaX = 0, int AreaY = 0, int AreaWidth = 0, int AreaHeight = 0, bool ReuseArea = true, int Capture = 0,
    int BacklightPercent = 20, int LiftHoldMs = 250, int LiftMs = 280, int BacklightFrostPercent = 10)
{
    internal const int CurrentSettingsVersion = 1;
    // Measured 2026-10-26: a 6 GB card (6144 MiB) read a whole chapter in Best at 5.5 GB device peak, no slower than Fast.
    internal const long BestQualityMinimumMiB = 6000;

    internal ReadingMode ParsedMode => Enum.TryParse<ReadingMode>(Mode, out var mode) && Enum.IsDefined(mode)
        ? mode : ReadingMode.Fast;

    internal ReadingSessionOptions Session() => ParsedMode switch
    {
        ReadingMode.BestQuality => new(true, true),
        ReadingMode.Custom => new(CustomInpainting, CustomAutoStyling),
        _ => ReadingSessionOptions.Fast
    };

    internal CaptionStyleOptions SessionCaptionStyle() => ParsedMode == ReadingMode.Custom
        ? CaptionChoices() : new(global::Translumo.Local.CaptionRole.Auto);

    internal static ReadingMode FirstRunMode(long? totalMiB) => totalMiB >= BestQualityMinimumMiB
        ? ReadingMode.BestQuality : ReadingMode.Fast;

    internal static long? ParseNvidiaSmi(string stdout)
    {
        // shortcut: multiple GPUs default to Fast; select a device when a multi-GPU reader needs it.
        return long.TryParse(stdout.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long memory) && memory > 0
            ? memory : null;
    }

    internal static long? ProbeGpuMiB()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=memory.total --format=csv,noheader,nounits")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
            if (process is null) return null;
            var watch = Stopwatch.StartNew();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(2000)) { process.Kill(entireProcessTree: true); return null; }
            if (!Task.WhenAll(output, error).Wait(Math.Max(0, 2000 - (int)watch.ElapsedMilliseconds)) || process.ExitCode != 0) return null;
            return ParseNvidiaSmi(output.GetAwaiter().GetResult());
        }
        catch (Exception) { return null; }
    }

    internal static LocalWindowSettings FirstRun(LocalWindowSettings defaults, Func<long?> probe)
    {
        var mode = FirstRunMode(probe());
        return defaults with { SettingsVersion = CurrentSettingsVersion, Mode = mode.ToString(),
            CustomInpainting = mode == ReadingMode.BestQuality, CustomAutoStyling = mode == ReadingMode.BestQuality };
    }

    internal (LocalWindowSettings Settings, bool ShowNotice) Migrate(IReadOnlySet<string> presentFields, Func<long?> probe)
    {
        if (SettingsVersion >= CurrentSettingsVersion) return (this, false);
        var caption = CaptionChoices();
        bool explicitStyle = presentFields.Contains(nameof(CaptionRole)) && caption.Role != global::Translumo.Local.CaptionRole.Auto
            || presentFields.Contains(nameof(CaptionTypeface)) && caption.Typeface is not null
            || presentFields.Contains(nameof(CaptionWeight)) && caption.Weight is not null
            || presentFields.Contains(nameof(CaptionForeground)) && caption.Foreground is not null
            || presentFields.Contains(nameof(CaptionEffect)) && caption.Effect is not null;
        bool best = FirstRunMode(probe()) == ReadingMode.BestQuality;
        return (this with
        {
            SettingsVersion = CurrentSettingsVersion, CaptionStyleVersion = 1,
            Mode = explicitStyle ? "Custom" : best ? "BestQuality" : "Fast",
            CustomInpainting = best,
            CustomAutoStyling = explicitStyle ? caption.Role == global::Translumo.Local.CaptionRole.Auto : best,
            CaptionRole = caption.Role.ToString(), CaptionTypeface = caption.Typeface ?? "Auto",
            CaptionWeight = caption.Weight?.ToString() ?? "Auto", CaptionForeground = caption.Foreground ?? "Auto",
            CaptionEffect = caption.Effect?.ToString() ?? "Auto", ModeNoticeShown = true
        }, !ModeNoticeShown);
    }

    internal CaptionStyleOptions CaptionChoices()
    {
        var role = Enum.TryParse<CaptionRole>(CaptionRole, true, out var parsedRole) ? parsedRole : global::Translumo.Local.CaptionRole.Dialogue;
        bool legacyAuto = CaptionStyleVersion == 0 && role == global::Translumo.Local.CaptionRole.Auto;
        return new(role,
            CaptionTypeface == "Auto" ? null : CaptionTypeface,
            Enum.TryParse<global::Translumo.Local.CaptionWeight>(CaptionWeight, true, out var weight)
                && !(legacyAuto && weight == global::Translumo.Local.CaptionWeight.Normal) ? weight : null,
            CaptionForeground == "Auto" || legacyAuto && CaptionStyles.TryParseColor(CaptionForeground, out var ink)
                && ink == System.Windows.Media.Colors.Black ? null : CaptionForeground,
            Enum.TryParse<global::Translumo.Local.CaptionEffect>(CaptionEffect, true, out var effect)
                && !(legacyAuto && effect == global::Translumo.Local.CaptionEffect.Outline) ? effect : null);
    }
}
