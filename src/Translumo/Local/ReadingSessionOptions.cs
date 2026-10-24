namespace Translumo.Local;

/// <summary>What one reading session does beyond the base read, fixed when the session starts.</summary>
public sealed record ReadingSessionOptions(bool Inpainting, bool AutoStyling)
{
    public static ReadingSessionOptions Fast { get; } = new(false, false);
}
