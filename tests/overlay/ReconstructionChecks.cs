using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Translumo.Local;

internal static partial class Program
{
    private static void CheckReconstructionAndBadges()
    {
        Require(CoverPolicy.PlacementGround(false, new ResolvedCover.Inpainted(), true, true),
            "Complete applied reconstruction must qualify ordinary undimmed placement.");
        Require(!CoverPolicy.PlacementGround(false, new ResolvedCover.Inpainted(false), true, true)
            && !CoverPolicy.PlacementGround(false, new ResolvedCover.Inpainted(), false, true)
            && !CoverPolicy.PlacementGround(false, new ResolvedCover.Inpainted(), true, false)
            && !CoverPolicy.PlacementGround(false, new ResolvedCover.None("no-cover"), true, true),
            "Partial, unapplied and unresolved reconstruction cannot establish placement ground.");
        Require(new ResolvedCover[] { new ResolvedCover.Inpainted(), new ResolvedCover.None("pending") }
            .MaxBy(CoverPolicy.Severity) is ResolvedCover.None,
            "A delivered part must not hide another unresolved part and qualify the whole source as reconstructed.");
        var fallback = (Bounds: new Rectangle(30, 40, 60, 100), Complete: true);
        Require(CoverPolicy.Decide(new PatchState.NotNeeded(), false, EraserVerdict.None, false, fallback)
            is ResolvedCover.FallbackSquare { Complete: true },
            "A rejected no-patch classification needs an opaque terminal cover, never bare Thai.");
        var capture = new Rectangle(0, 0, 300, 300);
        var reserved = new List<Rectangle>();
        foreach (var source in new[] { new Rectangle(159, 101, 60, 80), new Rectangle(139, 96, 60, 80),
            new Rectangle(139, 96, 60, 80), new Rectangle(280, 280, 20, 20) })
        {
            var badge = SubtitleOverlay.PlaceBadge(source, capture, reserved.ToArray());
            Require(badge is { } bounds && capture.Contains(bounds) && !reserved.Exists(bounds.IntersectsWith),
                "Every association must reserve a real nonoverlapping badge rectangle inside the capture.");
            reserved.Add(badge!.Value);
        }
        Require(reserved.Count == 4, "Collision handling must preserve every association.");
        System.Console.WriteLine("PASS: applied reconstruction, rejected no-patch cover and badge reservations.");
    }
}
