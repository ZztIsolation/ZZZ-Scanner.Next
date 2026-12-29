#if SCANNER_202_OBSERVE
#if SCANNER_201_OBSERVE
#error Use only one observation build.
#endif
using System.Text.Json;
namespace ZZZScannerNext.Scanning;

public sealed partial class ScanController
{
    internal sealed partial class ScanLog
    {
        internal readonly record struct Sample(int Top, int Ordinal, int Generation, long Frame, long Ms,
            int Grid0, int Grid1, int Grid2, int Anchor0, int Anchor1, int Anchor2,
            int BeforeGate, int AfterGate, ReleaseAlignment Checks, int SampleBudget, int TimeBudgetMs);
        private readonly List<Sample> alignment = new(256);
        internal bool AlignmentEnabled { get; set; } = true;
        internal int Dropped { get; private set; }

        // Single navigation producer, bounded; no formatting or file IO during sampling.
        internal void ObserveAlignment(int top, int ordinal, int generation, long frame, long elapsed,
            RowAdvanceEvidence grid, RowAdvanceEvidence anchor, int count, ReleaseAlignment checks,
            int samples, int timeMs)
        {
            if (!AlignmentEnabled) return;
            if (alignment.Count >= 4096) { Dropped++; return; }
            alignment.Add(new(top, ordinal, generation, frame, elapsed,
                grid.NoMoveScore, grid.OneRowScore, grid.TwoRowScore,
                anchor.NoMoveScore, anchor.OneRowScore, anchor.TwoRowScore,
                count, checks.Accepted ? count : 0, checks, samples, timeMs));
        }

        private void WriteAlignmentReport()
        {
            if (alignment.Count == 0) return;
            try
            {
                using var stream = File.Open(Path.Combine(_directory, "navigation-202.alignment.json"), FileMode.CreateNew);
                JsonSerializer.Serialize(stream, new { Candidate = NavigationObservation202Sink.BuildStamp, Dropped,
                    Complete = Dropped == 0, Samples = alignment });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A missing or truncated report invalidates diagnostic evidence only.
            }
        }
    }
}
#endif
