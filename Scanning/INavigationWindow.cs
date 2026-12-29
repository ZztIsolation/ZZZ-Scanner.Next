using System.Diagnostics;
using System.Drawing;

namespace ZZZScannerNext.Scanning;

// Only the live adapter may dispatch to Windows. Replay uses client-relative crops
// and a virtual clock; elapsed wall time is separate from the pause-aware clock.
internal interface INavigationWindow : IPanelWindow
{
    LeftClickRecord? LastLeftClick { get; }
    long WheelEpoch { get; }
    string LastCaptureDiagnostic { get; }
    ScrollRecovery ScrollRecovery { get; }
    bool TryMouseWheel(int delta, Func<bool>? validate);
    Bitmap Capture(Rectangle bounds);
    long Timestamp => Stopwatch.GetTimestamp();
    double Since(long start) => Stopwatch.GetElapsedTime(start, Timestamp).TotalMilliseconds;
}

internal readonly record struct ReleaseAlignment(bool Geometry, bool Travel, bool Content)
{
    public bool Accepted => Geometry && (Travel || Content);

    // Locked 2.0.1 rule. Keep the two sets of row scores distinct.
    public static ReleaseAlignment Evaluate(int anchorScore, int? delta, double pitch,
        int? freshDelta, RowAdvanceEvidence grid) => new(
            ScanController.ViewportContinuity.RowAligned(anchorScore, delta, pitch),
            freshDelta >= 2,
            grid.OneRowScore + RowAdvanceEvaluator.MovementTolerance < Math.Min(grid.NoMoveScore, grid.TwoRowScore));
}
