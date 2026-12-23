namespace Tsuzuki.Local;

/// <summary>What one reading session does beyond the base read, fixed when the session starts.</summary>
public sealed record ReadingSessionOptions(bool Inpainting, bool AutoStyling)
{
    public static ReadingSessionOptions Fast { get; } = new(false, false);
    /// <summary>How many translations may be in flight while the page is being read: from 4, every slot, to 0, none.</summary>
    public int LlmJobsWhileOcrActive { get; init; } = 4;
}
