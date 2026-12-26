using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

// Offline-only evidence replay for a single fixed two-row candidate request (S2).
// Uses real internal evaluators/coordinator/policies with scripted in-memory frames and a fake clock.
// Does not call production ScanController scrolling, windows, wheels or OCR, and does not prove end-to-end gameplay behavior.
internal static partial class Program
{
    private enum S2OfflineVerdict
    {
        ConfirmedTwoRows,
        ConfirmedOneRow,
        ConfirmedNoMove,
        BottomConfirmed,
        Ambiguous,
        Rejected
    }

    private sealed record S2FrameSpec(
        int TopOffsetTenths,
        SelectionAnchorVerdict? AnchorVerdict = null,
        int? AnchorRow = null,
        int FrameDistance = 0,
        bool IsNewFrame = true,
        bool CaptureInterrupted = false,
        int? Generation = null,
        long? Sequence = null,
        int? ScrollbarPixelDelta = null,
        bool ScrollbarAbsent = false,
        bool ThumbAtTrackEnd = false);

    private sealed record S2ScenarioSpec(
        string Name,
        int InitialTop = 40,
        int TotalRows = 120,
        int BaselineAnchorRow = 3,
        bool AllowTwoRows = true,
        bool AtTrackEndBefore = false,
        int MaximumTicks = 2,
        ScrollAcceptMode AcceptMode = ScrollAcceptMode.Safe,
        IReadOnlyList<S2FrameSpec>? CoordinatorFrames = null,
        IReadOnlyList<S2FrameSpec>? ReleaseFrames = null,
        int UnscannedLeavingRow = 0,
        bool AnchorActive = true,
        Func<int, int>? VisualKeySelector = null)
    {
        public int MaxVisibleTop => TotalRows - 3;
    }

    private sealed record S2Sample(
        RowScrollObservation Observation,
        RowAdvanceEvidence Overlap,
        RowAdvanceEvidence ReconciledScrollbarOnly,
        RowAdvanceEvidence ScrollbarEvidence,
        double? EstimatedScrollbarRows,
        RowAdvanceEvidence AnchoredEvidence,
        SelectionAnchorObservation Anchor,
        RowVisualSignature[] AfterRows,
        long Sequence,
        int Generation,
        bool IsFresh,
        bool ThumbAtTrackEnd);

    private sealed record S2StateSnapshot(
        int LogicalTopRow,
        HashSet<int> ScannedRows,
        HashSet<int> UnscannedRows,
        HashSet<(int Row, int Column)> CommittedCells,
        bool TraversalTrusted)
    {
        public bool SameAs(S2StateSnapshot other) =>
            LogicalTopRow == other.LogicalTopRow
            && TraversalTrusted == other.TraversalTrusted
            && ScannedRows.SetEquals(other.ScannedRows)
            && UnscannedRows.SetEquals(other.UnscannedRows)
            && CommittedCells.SetEquals(other.CommittedCells);
    }

    private sealed record S2ReplayOutcome(
        S2OfflineVerdict Verdict,
        string Reason,
        int CommittedTopDelta,
        int NewlyCommittedCells,
        RowScrollCoordinatorOutcome CoordinatorOutcome,
        RowAdvanceDecision? CoordinatorDecision,
        int CoordinatorTick,
        int CoordinatorSample,
        bool TwoRowsConfirmedInRelease,
        bool ReleaseConfirmed,
        bool ChainConsecutive,
        bool GenerationUnchanged,
        bool EndConfirmedByTracker,
        IReadOnlyList<S2Sample> CoordinatorSamples,
        IReadOnlyList<S2Sample> ReleaseSamples,
        IReadOnlyList<RowScrollCoordinatorTrace> Traces,
        int WheelGesturesIssued,
        S2StateSnapshot Before,
        S2StateSnapshot After,
        SelectionAnchorObservation BaselineAnchor);

    private sealed class S2ReplayState
    {
        public required int LogicalTopRow;
        public required HashSet<int> ScannedRows;
        public required HashSet<int> UnscannedRows;
        public required HashSet<(int Row, int Column)> CommittedCells;
        public required VerifiedInventoryTraversal Traversal;

        public S2StateSnapshot Snapshot() => new(
            LogicalTopRow,
            new HashSet<int>(ScannedRows),
            new HashSet<int>(UnscannedRows),
            new HashSet<(int Row, int Column)>(CommittedCells),
            Traversal.Trusted);
    }

    private const long S2BaselineSequence = 1000;
    private const int S2BaselineGeneration = 7;
    private const double S2PixelsPerRow = 20.0;
    private const int S2RequiredStableFrames = 2;
    private const int S2Columns = 9;

    private static IEnumerable<(string Name, Func<Task> Run)> S2OfflineEvidenceTests()
    {
        yield return ("S2 offline 2-row: 0 rows swallowed move keeps top unscanned and committed unchanged",
            () => S2TestZeroRowsMiddleAsync());
        yield return ("S2 offline 2-row: 1 row actual on 2-row request commits only 1 row and only new overlap rows",
            () => S2TestOneRowOnTwoRowRequestAsync());
        yield return ("S2 offline 2-row: 2 rows actual commits only after joint anchor overlap 2 fresh frames and gap coverage",
            () => S2TestTwoRowsPositiveControlAsync());
        yield return ("S2 offline 2-row: allowTwoRows=false blocks 2 rows despite full joint evidence",
            () => S2TestTwoRowsDisallowedPolicyAsync());
        yield return ("S2 offline 2-row: 3 rows actual with visible anchor row is anchor_impossible_shift and Ambiguous",
            () => S2TestThreeRowsAnchorImpossibleShiftAsync());
        yield return ("S2 offline 2-row: 3 rows actual with anchor above viewport yields Ambiguous and no state update",
            () => S2TestThreeRowsAnchorLeftViewportAsync());
        yield return ("S2 offline half-row: pause at half row with anchor still at row 3 is grid movement conflict",
            () => S2TestHalfRowPauseWithUniqueAnchorAsync());
        yield return ("S2 offline half-row: pause at half row with weak mid-scroll anchor stays Ambiguous",
            () => S2TestHalfRowPauseWeakAnchorAsync());
        yield return ("S2 offline bounce: 2 rows during coordinator rebound to 1 row on release never commits",
            () => S2TestBounceTwoToOneAsync());
        yield return ("S2 offline bounce: 2 rows during coordinator rebound to 0 rows never commits",
            () => S2TestBounceTwoToZeroAsync());
        yield return ("S2 offline duplicate anchor: Multiple verdict leaves Reconcile TwoRows but blocks S2 commit",
            () => S2TestDuplicateMultipleAnchorAsync());
        yield return ("S2 offline duplicate rows: identical row signatures fool Reconcile and OvershootRecovery but not overlap gate",
            () => S2TestDuplicateRowContentAmbiguousOverlapAsync());
        yield return ("S2 offline conflict: anchor says 2 rows while overlap says 1 row holds position",
            () => S2TestAnchorTwoOverlapOneConflictAsync());
        yield return ("S2 offline conflict: anchor says 1 row while overlap says 2 rows holds position",
            () => S2TestAnchorOneOverlapTwoConflictAsync());
        yield return ("S2 offline conflict: anchor_2_rows_confirmed cannot override no_structural_match overlap",
            () => S2TestAnchorUpgradeCannotOverrideBadOverlapAsync());
        yield return ("S2 offline thumb conflict: 1-row thumb travel vetoes 2-row anchor and overlap evidence",
            () => S2TestThumbTravelContradictsTwoRowsAsync());
        yield return ("S2 offline scrollbar overshoot: unstable single-row-limit reason accepted by coordinator but held by S2",
            () => S2TestUnstableScrollbarOvershootNotCommittedAsync());
        foreach (var shift in new[] { 1, 2 })
        {
            yield return ($"S2 offline frame sequence: {shift}-row sequence jump accepted by FrameFreshness/coordinator is rejected by S2",
                () => S2TestFrameSequenceJumpAsync(shift));
        }
        yield return ("S2 offline generation change: coordinator recovers and accepts 1 row on new generation but S2 rejects",
            () => S2TestGenerationChangeInCoordinatorAsync());
        yield return ("S2 offline generation change: release generation reset never commits 2 rows",
            () => S2TestGenerationChangeInReleaseAsync());
        yield return ("S2 offline capture interrupt: CaptureInterrupted sample blocks 1-row commit even without generation change",
            () => S2TestCaptureInterruptedBlocksCommitAsync());
        yield return ("S2 offline cached frames: non-new TwoRows frames never confirm 2 rows or move logical top",
            () => S2TestCachedNonNewFramesNeverConfirmAsync());
        foreach (var leavingRow in new[] { 40, 41 })
        {
            yield return ($"S2 offline gap coverage: leaving row {leavingRow} unscanned blocks proven 2-row jump",
                () => S2TestUnscannedLeavingRowBlocksTwoRowsAsync(leavingRow));
        }
        yield return ("S2 offline bottom: only one row left advances only 1 to maxVisibleTop and commits tail rows once",
            () => S2TestBottomOneRowLeftAsync());
        yield return ("S2 offline bottom: already at maxVisibleTop confirms probe end in 1 tick without state update",
            () => S2TestBottomZeroLeftProbeEndAsync());
        yield return ("S2 offline bottom: non-probe IsObservedBottom path requires 2 ticks and keeps state unchanged",
            () => S2TestBottomNonProbeTwoTicksAsync());
        yield return ("S2 offline bottom bounce: elastic stretch springs back to track end with 0 net advance and no commits",
            () => S2TestBottomRubberBandReturnsToEndAsync());
    }

    private static async Task S2TestZeroRowsMiddleAsync()
    {
        var spec = new S2ScenarioSpec("zero-middle", MaximumTicks: 1,
            CoordinatorFrames: Repeat(new S2FrameSpec(0), 30));
        var outcome = await S2RunOfflineReplayAsync(spec);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.ConfirmedNoMove);
        AssertEqual(0, outcome.CommittedTopDelta);
        AssertTrue(outcome.CoordinatorOutcome == RowScrollCoordinatorOutcome.NoMovementStop, "expected NoMovementStop");
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestOneRowOnTwoRowRequestAsync()
    {
        var spec = new S2ScenarioSpec("one-row-actual", MaximumTicks: 2,
            CoordinatorFrames: Repeat(new S2FrameSpec(10), 8));
        var outcome = await S2RunOfflineReplayAsync(spec);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.ConfirmedOneRow);
        AssertEqual(1, outcome.CommittedTopDelta);
        AssertEqual(spec.InitialTop + 1, outcome.After.LogicalTopRow);
        S2AssertExactCommit(spec, outcome, Enumerable.Range(1, spec.InitialTop + 3), new[] { 43 });
        AssertTrue(outcome.After.ScannedRows.Contains(43) && !outcome.After.UnscannedRows.Contains(43), "row 43 should be scanned once");
        AssertTrue(outcome.After.TraversalTrusted, "traversal provenance must stay trusted");
    }

    private static async Task S2TestTwoRowsPositiveControlAsync()
    {
        var spec = new S2ScenarioSpec("two-rows-positive", MaximumTicks: 2,
            CoordinatorFrames: new[]
            {
                new S2FrameSpec(20, FrameDistance: 25),
                new S2FrameSpec(20, FrameDistance: 0),
                new S2FrameSpec(20, FrameDistance: 0)
            });
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(outcome.CoordinatorOutcome == RowScrollCoordinatorOutcome.Accepted && outcome.CoordinatorDecision == RowAdvanceDecision.TwoRows,
            "coordinator must accept the TwoRows overshoot");
        AssertEqual(2, outcome.CoordinatorSample);
        AssertTrue(!outcome.CoordinatorSamples[0].Observation.Stable && outcome.CoordinatorSamples[1].Observation.Stable,
            "first coordinator sample is unstable, only one stable TwoRows frame existed before coordinator acceptance");
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.ConfirmedTwoRows);
        AssertEqual(2, outcome.CommittedTopDelta);
        AssertEqual(spec.InitialTop + 2, outcome.After.LogicalTopRow);
        S2AssertExactCommit(spec, outcome, Enumerable.Range(1, spec.InitialTop + 4), new[] { 43, 44 });
        AssertTrue(outcome.After.TraversalTrusted);
        AssertTrue(ScanController.CanRecoverOverlap(outcome.Before.ScannedRows, spec.InitialTop, spec.MaxVisibleTop, spec.TotalRows));
    }

    private static async Task S2TestTwoRowsDisallowedPolicyAsync()
    {
        var spec = new S2ScenarioSpec("allow-two-false", AllowTwoRows: false,
            CoordinatorFrames: Repeat(new S2FrameSpec(20), 8));
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(outcome.CoordinatorOutcome == RowScrollCoordinatorOutcome.Accepted, "coordinator itself still sees TwoRows");
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Rejected, "two_rows_disallowed");
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestThreeRowsAnchorImpossibleShiftAsync()
    {
        var spec = new S2ScenarioSpec("three-rows-anchor-visible", BaselineAnchorRow: 4, MaximumTicks: 2,
            CoordinatorFrames: Repeat(new S2FrameSpec(30), 30));
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(Enum.GetNames<RowAdvanceDecision>().All(name => !name.Contains("Three", StringComparison.Ordinal)),
            "RowAdvanceDecision must be checked before claiming ThreeRows support");
        var first = outcome.CoordinatorSamples[0];
        AssertEqual(RowAdvanceDecision.Ambiguous, first.Overlap.Decision);
        AssertEqual("no_structural_match", first.Overlap.Reason);
        AssertTrue(first.Overlap.AcceptedRows is null);
        AssertEqual(RowAdvanceDecision.Ambiguous, first.AnchoredEvidence.Decision);
        AssertEqual("anchor_impossible_shift", first.AnchoredEvidence.Reason);
        AssertEqual(3, first.AnchoredEvidence.BestRows);
        AssertTrue(first.AnchoredEvidence.AcceptedRows is null);
        var scrollbarThree = RowAdvanceEvaluator.ReconcileScrollbarPosition(first.Overlap, 60, S2PixelsPerRow);
        AssertEqual(RowAdvanceDecision.Ambiguous, scrollbarThree.Decision);
        AssertEqual("scrollbar_advanced_more_than_two_rows", scrollbarThree.Reason);
        AssertEqual(3, scrollbarThree.BestRows);
        AssertTrue(scrollbarThree.AcceptedRows is null);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Ambiguous);
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestThreeRowsAnchorLeftViewportAsync()
    {
        var spec = new S2ScenarioSpec("three-rows-anchor-gone", BaselineAnchorRow: 3, MaximumTicks: 2,
            CoordinatorFrames: Repeat(new S2FrameSpec(30), 30));
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(outcome.CoordinatorSamples.All(s => s.Anchor.Verdict == SelectionAnchorVerdict.None));
        AssertTrue(outcome.CoordinatorSamples.All(s => s.Overlap.Decision == RowAdvanceDecision.Ambiguous));
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Ambiguous);
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestHalfRowPauseWithUniqueAnchorAsync()
    {
        var spec = new S2ScenarioSpec("half-row-unique-anchor", MaximumTicks: 2,
            CoordinatorFrames: Repeat(new S2FrameSpec(5, AnchorVerdict: SelectionAnchorVerdict.Unique, AnchorRow: 3), 30));
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertEqual(RowAdvanceDecision.Ambiguous, outcome.CoordinatorSamples[0].Overlap.Decision);
        AssertEqual("anchor_grid_movement_conflict", outcome.CoordinatorSamples[0].AnchoredEvidence.Reason);
        var halfThumb = RowAdvanceEvaluator.ReconcileScrollbarPosition(outcome.CoordinatorSamples[0].Overlap, 10, S2PixelsPerRow);
        AssertEqual("scrollbar_position_between_rows", halfThumb.Reason);
        AssertEqual(RowAdvanceDecision.Ambiguous, halfThumb.Decision);
        AssertEqual(RowAdvanceDecision.Ambiguous, outcome.CoordinatorSamples[^1].Observation.Evidence.Decision);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Ambiguous);
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestHalfRowPauseWeakAnchorAsync()
    {
        var spec = new S2ScenarioSpec("half-row-weak-anchor", MaximumTicks: 2,
            CoordinatorFrames: Repeat(new S2FrameSpec(5), 30));
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(outcome.CoordinatorSamples.All(s => s.Anchor.Verdict == SelectionAnchorVerdict.Weak));
        AssertTrue(outcome.CoordinatorSamples[0].AnchoredEvidence.Reason.EndsWith("_anchor_unavailable", StringComparison.Ordinal));
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Ambiguous);
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestBounceTwoToOneAsync()
    {
        var release = new[]
        {
            new S2FrameSpec(20),
            new S2FrameSpec(10), new S2FrameSpec(10), new S2FrameSpec(10),
            new S2FrameSpec(10), new S2FrameSpec(10)
        };
        var spec = new S2ScenarioSpec("bounce-2-to-1", MaximumTicks: 2,
            CoordinatorFrames: new[] { new S2FrameSpec(20, FrameDistance: 20), new S2FrameSpec(20) },
            ReleaseFrames: release);
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(outcome.CoordinatorOutcome == RowScrollCoordinatorOutcome.Accepted && outcome.CoordinatorDecision == RowAdvanceDecision.TwoRows,
            "coordinator accepted TwoRows before rebound");
        AssertTrue(!outcome.TwoRowsConfirmedInRelease && !outcome.ReleaseConfirmed);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Ambiguous, "overlap_not_unique_two_rows");
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestBounceTwoToZeroAsync()
    {
        var release = new[]
        {
            new S2FrameSpec(20),
            new S2FrameSpec(0), new S2FrameSpec(0), new S2FrameSpec(0),
            new S2FrameSpec(0), new S2FrameSpec(0)
        };
        var spec = new S2ScenarioSpec("bounce-2-to-0", MaximumTicks: 2,
            CoordinatorFrames: new[] { new S2FrameSpec(20, FrameDistance: 20), new S2FrameSpec(20) },
            ReleaseFrames: release);
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(outcome.CoordinatorOutcome == RowScrollCoordinatorOutcome.Accepted && outcome.CoordinatorDecision == RowAdvanceDecision.TwoRows);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Ambiguous, "overlap_not_unique_two_rows");
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestDuplicateMultipleAnchorAsync()
    {
        var frame = new S2FrameSpec(20, AnchorVerdict: SelectionAnchorVerdict.Multiple);
        var spec = new S2ScenarioSpec("multiple-anchor", MaximumTicks: 2,
            CoordinatorFrames: Repeat(frame, 10), ReleaseFrames: Repeat(frame, 8));
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(outcome.CoordinatorSamples.All(s => s.Anchor.Verdict == SelectionAnchorVerdict.Multiple && !s.Anchor.Unique));
        AssertEqual(RowAdvanceDecision.TwoRows, outcome.CoordinatorSamples[0].AnchoredEvidence.Decision);
        AssertTrue(outcome.CoordinatorSamples[0].AnchoredEvidence.Reason.EndsWith("_anchor_unavailable", StringComparison.Ordinal));
        AssertTrue(outcome.CoordinatorOutcome == RowScrollCoordinatorOutcome.Accepted);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Ambiguous, "multiple_anchor_candidates");
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestDuplicateRowContentAmbiguousOverlapAsync()
    {
        var spec = new S2ScenarioSpec("duplicate-row-overlap", MaximumTicks: 2,
            CoordinatorFrames: Repeat(new S2FrameSpec(20), 8),
            VisualKeySelector: _ => 999);
        var outcome = await S2RunOfflineReplayAsync(spec);
        var last = outcome.ReleaseSamples[^1];
        AssertEqual(RowAdvanceDecision.Ambiguous, last.Overlap.Decision);
        AssertEqual("insufficient_margin", last.Overlap.Reason);
        AssertTrue(!last.Overlap.Strong);
        AssertEqual("anchor_2_rows_confirmed", last.AnchoredEvidence.Reason);
        AssertTrue(outcome.CoordinatorOutcome == RowScrollCoordinatorOutcome.Accepted);
        AssertTrue(outcome.TwoRowsConfirmedInRelease && outcome.ReleaseConfirmed,
            "documents that Reconcile and OvershootRecovery alone both confirm this duplicate-row case");
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Ambiguous, "overlap_not_unique_two_rows");
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestAnchorTwoOverlapOneConflictAsync()
    {
        var frame = new S2FrameSpec(10, AnchorVerdict: SelectionAnchorVerdict.Unique, AnchorRow: 1);
        var spec = new S2ScenarioSpec("anchor-2-overlap-1", MaximumTicks: 2,
            CoordinatorFrames: Repeat(frame, 30), ReleaseFrames: Repeat(frame, 8));
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertEqual("anchor_structure_conflict", outcome.CoordinatorSamples[0].AnchoredEvidence.Reason);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Ambiguous, "anchor_evidence_conflict");
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestAnchorOneOverlapTwoConflictAsync()
    {
        var frame = new S2FrameSpec(20, AnchorVerdict: SelectionAnchorVerdict.Unique, AnchorRow: 2);
        var spec = new S2ScenarioSpec("anchor-1-overlap-2", MaximumTicks: 2,
            CoordinatorFrames: Repeat(frame, 30), ReleaseFrames: Repeat(frame, 8));
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertEqual("anchor_structure_conflict", outcome.CoordinatorSamples[0].AnchoredEvidence.Reason);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Ambiguous, "anchor_evidence_conflict");
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestAnchorUpgradeCannotOverrideBadOverlapAsync()
    {
        var frame = new S2FrameSpec(30, AnchorVerdict: SelectionAnchorVerdict.Unique, AnchorRow: 1);
        var spec = new S2ScenarioSpec("anchor-override-bad-overlap", MaximumTicks: 2,
            CoordinatorFrames: Repeat(frame, 10), ReleaseFrames: Repeat(frame, 8));
        var outcome = await S2RunOfflineReplayAsync(spec);
        var first = outcome.CoordinatorSamples[0];
        AssertEqual("no_structural_match", first.Overlap.Reason);
        AssertEqual(RowAdvanceDecision.TwoRows, first.AnchoredEvidence.Decision);
        AssertEqual("anchor_2_rows_confirmed", first.AnchoredEvidence.Reason);
        AssertTrue(first.AnchoredEvidence.Strong);
        AssertTrue(outcome.CoordinatorOutcome == RowScrollCoordinatorOutcome.Accepted);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Ambiguous, "overlap_not_unique_two_rows");
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestThumbTravelContradictsTwoRowsAsync()
    {
        var frame = new S2FrameSpec(20, ScrollbarPixelDelta: 20);
        var spec = new S2ScenarioSpec("thumb-travel-conflict", MaximumTicks: 2,
            CoordinatorFrames: Repeat(frame, 8), ReleaseFrames: Repeat(frame, 8));
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(outcome.CoordinatorOutcome == RowScrollCoordinatorOutcome.Accepted && outcome.CoordinatorDecision == RowAdvanceDecision.TwoRows);
        AssertTrue(!outcome.TwoRowsConfirmedInRelease && !outcome.ReleaseConfirmed);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Rejected, "two_row_release_unconfirmed");
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestUnstableScrollbarOvershootNotCommittedAsync()
    {
        AssertTrue(typeof(S2FrameSpec).GetProperty("ForceEvidenceReason") is null,
            "S2 frame input must not accept a forced evidence reason string");
        foreach (var pixelDelta in new[] { 32, 40 })
        {
            AssertTrue(pixelDelta > 1.5 * S2PixelsPerRow, $"pixelDelta={pixelDelta} must exceed 1.5 * pixelsPerRow");
            var coordinatorFrame = new S2FrameSpec(20, FrameDistance: 20, ScrollbarPixelDelta: pixelDelta);
            var releaseFrame = new S2FrameSpec(20, FrameDistance: 20, ScrollbarPixelDelta: pixelDelta);
            var spec = new S2ScenarioSpec($"unstable-scrollbar-overshoot-{pixelDelta}px", MaximumTicks: 2,
                AnchorActive: false, CoordinatorFrames: Repeat(coordinatorFrame, 8), ReleaseFrames: Repeat(releaseFrame, 8));
            var outcome = await S2RunOfflineReplayAsync(spec);
            var first = outcome.CoordinatorSamples[0];
            AssertTrue(first.ReconciledScrollbarOnly.Equals(
                    RowAdvanceEvaluator.ReconcileScrollbarPosition(first.Overlap, pixelDelta, S2PixelsPerRow)),
                "ReconcileScrollbarPosition output must be computed from real overlap and pixelDelta, not bypassed");
            if (pixelDelta == 32)
            {
                AssertEqual(RowAdvanceDecision.Ambiguous, first.ReconciledScrollbarOnly.Decision);
                AssertEqual("scrollbar_position_between_rows", first.ReconciledScrollbarOnly.Reason);
            }
            else
            {
                AssertEqual(RowAdvanceDecision.TwoRows, first.ReconciledScrollbarOnly.Decision);
                AssertEqual("scrollbar_2_row_position_confirmed", first.ReconciledScrollbarOnly.Reason);
            }
            AssertTrue(first.EstimatedScrollbarRows is double est && est > 1.5 && est == pixelDelta / S2PixelsPerRow,
                $"estimatedScrollbarRows must come from pixelDelta/pixelsPerRow (actual={first.EstimatedScrollbarRows})");
            AssertEqual(RowAdvanceDecision.TwoRows, first.Observation.Evidence.Decision);
            AssertEqual(2, first.Observation.Evidence.BestRows);
            AssertTrue(first.Observation.Evidence.Strong, "overshoot branch must mark evidence Strong");
            AssertEqual("scrollbar_overshot_above_single_row_limit", first.Observation.Evidence.Reason);
            AssertTrue(first.Observation.Evidence.UsesScrollbarPosition, "natural overshoot reason must carry scrollbar_ prefix");
            AssertTrue(outcome.CoordinatorSamples.All(s => s.Observation.Evidence.Reason == "scrollbar_overshot_above_single_row_limit"));
            AssertTrue(outcome.CoordinatorOutcome == RowScrollCoordinatorOutcome.Accepted && outcome.CoordinatorSample == 1);
            AssertTrue(outcome.Traces.Any(t => t.Action == "accept_overshot_for_block"),
                "coordinator must accept via its overshot_for_block branch on the naturally produced reason");
            AssertTrue(!outcome.CoordinatorSamples[0].Observation.Stable, "coordinator accepted an unstable frame via scrollbar reason");
            AssertTrue(!outcome.ReleaseConfirmed && !outcome.TwoRowsConfirmedInRelease,
                "unstable release with unconverged anchor/thumb must not confirm one or two rows");
            S2AssertVerdict(spec, outcome, S2OfflineVerdict.Rejected, "two_row_release_unconfirmed");
            S2AssertUnchanged(spec, outcome);
        }
    }

    private static async Task S2TestFrameSequenceJumpAsync(int shift)
    {
        var jump = (long)(1000 + (shift == 2 ? 5 : 4));
        var tenths = shift * 10;
        var frames = new[]
        {
            new S2FrameSpec(tenths, FrameDistance: 25, Sequence: S2BaselineSequence + 1),
            new S2FrameSpec(tenths, FrameDistance: 0, Sequence: jump),
            new S2FrameSpec(tenths, FrameDistance: 0)
        };
        var spec = new S2ScenarioSpec($"sequence-jump-{shift}", MaximumTicks: 2, CoordinatorFrames: frames);
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(FrameFreshness.IsDistinctNewFrame(true, jump, S2BaselineSequence + 1),
            "FrameFreshness treats a sequence jump as a distinct new frame");
        AssertTrue(outcome.CoordinatorOutcome == RowScrollCoordinatorOutcome.Accepted, "coordinator accepts across sequence jump");
        AssertTrue(!outcome.ChainConsecutive);
        if (shift == 2)
            AssertTrue(outcome.TwoRowsConfirmedInRelease && outcome.ReleaseConfirmed, "release otherwise confirmed two rows");
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Rejected, "confirming_frames_not_consecutive");
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestGenerationChangeInCoordinatorAsync()
    {
        var spec = new S2ScenarioSpec("generation-change-coordinator", MaximumTicks: 2,
            CoordinatorFrames: new[]
            {
                new S2FrameSpec(10, Generation: S2BaselineGeneration),
                new S2FrameSpec(10, Generation: S2BaselineGeneration + 1),
                new S2FrameSpec(10, Generation: S2BaselineGeneration + 1),
                new S2FrameSpec(10, Generation: S2BaselineGeneration + 1),
                new S2FrameSpec(10, Generation: S2BaselineGeneration + 1)
            });
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(outcome.CoordinatorOutcome == RowScrollCoordinatorOutcome.Accepted && outcome.CoordinatorDecision == RowAdvanceDecision.OneRow);
        AssertTrue(!outcome.GenerationUnchanged);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Rejected, "generation_or_capture_interrupted");
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestGenerationChangeInReleaseAsync()
    {
        var spec = new S2ScenarioSpec("generation-change-release", MaximumTicks: 2,
            CoordinatorFrames: new[] { new S2FrameSpec(20, FrameDistance: 20), new S2FrameSpec(20) },
            ReleaseFrames: Repeat(new S2FrameSpec(20, Generation: S2BaselineGeneration + 1), 6));
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(outcome.CoordinatorOutcome == RowScrollCoordinatorOutcome.Accepted && outcome.CoordinatorDecision == RowAdvanceDecision.TwoRows);
        AssertTrue(!outcome.GenerationUnchanged);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Rejected, "generation_or_capture_interrupted");
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestCaptureInterruptedBlocksCommitAsync()
    {
        var spec = new S2ScenarioSpec("capture-interrupted-flag", MaximumTicks: 2,
            CoordinatorFrames: new[]
            {
                new S2FrameSpec(10, FrameDistance: 0),
                new S2FrameSpec(10, FrameDistance: 0, CaptureInterrupted: true),
                new S2FrameSpec(10, FrameDistance: 0),
                new S2FrameSpec(10, FrameDistance: 0),
                new S2FrameSpec(10, FrameDistance: 0)
            });
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(!outcome.GenerationUnchanged);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Rejected, "generation_or_capture_interrupted");
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestCachedNonNewFramesNeverConfirmAsync()
    {
        var frame = new S2FrameSpec(20, IsNewFrame: false);
        var spec = new S2ScenarioSpec("cached-non-new", MaximumTicks: 1,
            CoordinatorFrames: Repeat(frame, 8), ReleaseFrames: Repeat(frame, 8));
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(outcome.CoordinatorSamples.All(s => !s.Observation.IsNewFrame));
        AssertTrue(outcome.CoordinatorSamples[0].Observation.Stable, "FrameDistance-only Stable is true even for cached frames");
        AssertTrue(outcome.CoordinatorOutcome != RowScrollCoordinatorOutcome.Accepted);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Ambiguous);
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestUnscannedLeavingRowBlocksTwoRowsAsync(int leavingRow)
    {
        var spec = new S2ScenarioSpec($"unscanned-leaving-{leavingRow}", MaximumTicks: 2, UnscannedLeavingRow: leavingRow,
            CoordinatorFrames: new[] { new S2FrameSpec(20, FrameDistance: 20), new S2FrameSpec(20) });
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(outcome.TwoRowsConfirmedInRelease && outcome.ReleaseConfirmed && outcome.ChainConsecutive,
            "movement evidence itself is fully proven; only coverage vetoes");
        AssertTrue(!ScanController.CanRecoverOverlap(outcome.Before.ScannedRows, spec.InitialTop, spec.MaxVisibleTop, spec.TotalRows));
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.Rejected, "leaving_rows_unscanned_gap_risk");
        S2AssertUnchanged(spec, outcome);
        AssertTrue(outcome.After.UnscannedRows.Contains(leavingRow), "unscanned leaving row remains tracked as unscanned");
    }

    private static async Task S2TestBottomOneRowLeftAsync()
    {
        var spec = new S2ScenarioSpec("bottom-one-row-left", InitialTop: 116, TotalRows: 120, MaximumTicks: 1,
            CoordinatorFrames: Repeat(new S2FrameSpec(10, ThumbAtTrackEnd: true), 8),
            ReleaseFrames: Repeat(new S2FrameSpec(10, ThumbAtTrackEnd: true), 6));
        var outcome = await S2RunOfflineReplayAsync(spec);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.ConfirmedOneRow);
        AssertEqual(spec.MaxVisibleTop, outcome.After.LogicalTopRow);
        AssertEqual(1, outcome.CommittedTopDelta);
        S2AssertExactCommit(spec, outcome, Enumerable.Range(1, spec.TotalRows), new[] { 119, 120 });
        AssertTrue(outcome.After.TraversalTrusted);
    }

    private static async Task S2TestBottomZeroLeftProbeEndAsync()
    {
        var spec = new S2ScenarioSpec("bottom-zero-left-probe", InitialTop: 117, TotalRows: 120,
            AtTrackEndBefore: true, MaximumTicks: 1,
            CoordinatorFrames: Repeat(new S2FrameSpec(0, ThumbAtTrackEnd: true), 30),
            ReleaseFrames: Repeat(new S2FrameSpec(0, ThumbAtTrackEnd: true), 8));
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(outcome.Traces.Any(t => t.Action == "verify_track_end_after_settle"));
        AssertEqual(1, outcome.WheelGesturesIssued);
        AssertTrue(!SelectionAnchorAdvancePolicy.IsObservedBottom(outcome.CoordinatorTick, 2, 0, 2, S2RequiredStableFrames),
            "non-probe IsObservedBottom rejects a single tick");
        AssertTrue(outcome.EndConfirmedByTracker);
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.BottomConfirmed);
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestBottomNonProbeTwoTicksAsync()
    {
        var spec = new S2ScenarioSpec("bottom-non-probe-two-ticks", InitialTop: 117, TotalRows: 120,
            AtTrackEndBefore: false, MaximumTicks: 2,
            CoordinatorFrames: Repeat(new S2FrameSpec(0, ThumbAtTrackEnd: true), 60),
            ReleaseFrames: Repeat(new S2FrameSpec(0, ThumbAtTrackEnd: true), 8));
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertEqual(2, outcome.CoordinatorTick);
        AssertEqual(2, outcome.WheelGesturesIssued);
        AssertTrue(SelectionAnchorAdvancePolicy.IsObservedBottom(outcome.CoordinatorTick, S2RequiredStableFrames, 0, 2, S2RequiredStableFrames));
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.BottomConfirmed);
        S2AssertUnchanged(spec, outcome);
    }

    private static async Task S2TestBottomRubberBandReturnsToEndAsync()
    {
        var spec = new S2ScenarioSpec("bottom-rubber-band", InitialTop: 117, TotalRows: 120,
            AtTrackEndBefore: true, MaximumTicks: 1,
            CoordinatorFrames: new[]
            {
                new S2FrameSpec(10, FrameDistance: 25, ThumbAtTrackEnd: false),
                new S2FrameSpec(0, FrameDistance: 12, ThumbAtTrackEnd: true)
            }.Concat(Repeat(new S2FrameSpec(0, ThumbAtTrackEnd: true), 30)).ToArray(),
            ReleaseFrames: Repeat(new S2FrameSpec(0, ThumbAtTrackEnd: true), 8));
        var outcome = await S2RunOfflineReplayAsync(spec);
        AssertTrue(outcome.Traces.Any(t => t.Action == "verify_track_end_after_settle"));
        S2AssertVerdict(spec, outcome, S2OfflineVerdict.BottomConfirmed);
        S2AssertUnchanged(spec, outcome);
    }

    private static IReadOnlyList<S2FrameSpec> Repeat(S2FrameSpec frame, int count) =>
        Enumerable.Range(0, count).Select(_ => frame).ToArray();

    private static HashSet<int> S2ExpectedInitialScanned(S2ScenarioSpec spec)
    {
        var rows = Enumerable.Range(1, Math.Min(spec.TotalRows, spec.InitialTop + 2)).ToHashSet();
        if (spec.UnscannedLeavingRow != 0) rows.Remove(spec.UnscannedLeavingRow);
        return rows;
    }

    private static HashSet<(int Row, int Column)> S2ExpectedCells(IEnumerable<int> rows) =>
        rows.SelectMany(row => Enumerable.Range(1, S2Columns).Select(column => (Row: row, Column: column))).ToHashSet();

    private static void S2AssertExactInitialState(S2ScenarioSpec spec, S2StateSnapshot before)
    {
        var expectedScanned = S2ExpectedInitialScanned(spec);
        AssertTrue(before.ScannedRows.SetEquals(expectedScanned),
            $"{spec.Name}: initial ScannedRows must be exact set {string.Join(",", expectedScanned.OrderBy(r => r))}");
        AssertTrue(before.UnscannedRows.SetEquals(Enumerable.Range(1, spec.TotalRows).Except(expectedScanned)),
            $"{spec.Name}: initial UnscannedRows must be exact complement of initial ScannedRows");
        AssertTrue(before.CommittedCells.SetEquals(S2ExpectedCells(expectedScanned)),
            $"{spec.Name}: initial CommittedCells must be exact (Row, Column) tuples of initial ScannedRows");
        AssertEqual(spec.InitialTop, before.LogicalTopRow);
        AssertTrue(before.TraversalTrusted, $"{spec.Name}: initial traversal state must be trusted");
    }

    private static void S2AssertExactCommit(
        S2ScenarioSpec spec,
        S2ReplayOutcome outcome,
        IEnumerable<int> expectedScannedRows,
        IEnumerable<int> expectedNewlyCommittedRows)
    {
        S2AssertExactInitialState(spec, outcome.Before);
        var expectedScanned = expectedScannedRows.ToHashSet();
        var expectedNewRows = expectedNewlyCommittedRows.ToHashSet();
        var actualNewCells = new HashSet<(int Row, int Column)>(outcome.After.CommittedCells);
        actualNewCells.ExceptWith(outcome.Before.CommittedCells);

        AssertTrue(outcome.After.ScannedRows.SetEquals(expectedScanned),
            $"{spec.Name}: exact ScannedRows mismatch (missing=[{string.Join(",", expectedScanned.Except(outcome.After.ScannedRows))}], extra=[{string.Join(",", outcome.After.ScannedRows.Except(expectedScanned))}])");
        AssertTrue(outcome.After.UnscannedRows.SetEquals(Enumerable.Range(1, spec.TotalRows).Except(expectedScanned)),
            $"{spec.Name}: exact UnscannedRows must be the exact complement of expected ScannedRows");
        AssertTrue(outcome.After.CommittedCells.SetEquals(S2ExpectedCells(expectedScanned)),
            $"{spec.Name}: exact committed (Row, Column) cell tuples must cover all columns of expected ScannedRows");
        AssertTrue(actualNewCells.SetEquals(S2ExpectedCells(expectedNewRows)),
            $"{spec.Name}: newly committed (Row, Column) tuples must be exactly rows [{string.Join(",", expectedNewRows.OrderBy(r => r))}]");
        AssertEqual(expectedNewRows.Count * S2Columns, outcome.NewlyCommittedCells);
    }

    private static void S2AssertVerdict(S2ScenarioSpec spec, S2ReplayOutcome outcome, S2OfflineVerdict expected, string? expectedReason = null)
    {
        AssertTrue(outcome.Verdict == expected,
            $"{spec.Name}: expected {expected} ({expectedReason ?? "any reason"}) but got {outcome.Verdict} ({outcome.Reason}); " +
            $"coordinator={outcome.CoordinatorOutcome}/{outcome.CoordinatorDecision}, twoConfirmed={outcome.TwoRowsConfirmedInRelease}, " +
            $"releaseConfirmed={outcome.ReleaseConfirmed}, chain={outcome.ChainConsecutive}, genOk={outcome.GenerationUnchanged}");
        if (expectedReason is not null)
            AssertEqual(expectedReason, outcome.Reason);
        if (outcome.Verdict is S2OfflineVerdict.Ambiguous or S2OfflineVerdict.Rejected)
        {
            AssertEqual(0, outcome.CommittedTopDelta);
            AssertEqual(0, outcome.NewlyCommittedCells);
        }
        S2AssertConsistent(spec, outcome.After);
    }

    private static void S2AssertUnchanged(S2ScenarioSpec spec, S2ReplayOutcome outcome)
    {
        S2AssertExactInitialState(spec, outcome.Before);
        AssertTrue(outcome.Before.SameAs(outcome.After),
            $"{spec.Name}: top/unscanned/committed must not change on {outcome.Verdict} ({outcome.Reason}); " +
            $"top {outcome.Before.LogicalTopRow}->{outcome.After.LogicalTopRow}, " +
            $"committed {outcome.Before.CommittedCells.Count}->{outcome.After.CommittedCells.Count}");
    }

    private static void S2AssertConsistent(S2ScenarioSpec spec, S2StateSnapshot snapshot)
    {
        AssertTrue(snapshot.LogicalTopRow >= 1 && snapshot.LogicalTopRow <= spec.MaxVisibleTop, $"top {snapshot.LogicalTopRow} out of range");
        AssertTrue(!snapshot.ScannedRows.Overlaps(snapshot.UnscannedRows), "scanned and unscanned must be disjoint");
        var union = new HashSet<int>(snapshot.ScannedRows);
        union.UnionWith(snapshot.UnscannedRows);
        AssertTrue(union.SetEquals(Enumerable.Range(1, spec.TotalRows)), "every logical row must remain in exactly one bucket");
        AssertTrue(snapshot.CommittedCells.SetEquals(S2ExpectedCells(snapshot.ScannedRows)),
            "committed (Row, Column) cell tuples must equal all columns of every scanned logical row exactly");
        AssertTrue(snapshot.TraversalTrusted, "traversal trust must remain intact when S2 gate holds or confirms");
    }

    private static async Task<S2ReplayOutcome> S2RunOfflineReplayAsync(S2ScenarioSpec scenario)
    {
        const int baselineColumn = 9;
        var baselineAnchor = new SelectionAnchorObservation(
            SelectionAnchorVerdict.Unique, scenario.BaselineAnchorRow, baselineColumn, 100, 92, [], 0);
        var beforeRows = Enumerable.Range(0, 4).Select(i => S2Signature(scenario, scenario.InitialTop + i)).ToArray();
        var traversal = new VerifiedInventoryTraversal(S2Columns);
        for (var t = 1; t < scenario.InitialTop; t++) traversal.Advance(t, 1, true);
        var state = new S2ReplayState
        {
            LogicalTopRow = scenario.InitialTop,
            ScannedRows = Enumerable.Range(1, Math.Min(scenario.TotalRows, scenario.InitialTop + 2)).ToHashSet(),
            UnscannedRows = Enumerable.Range(scenario.InitialTop + 3, Math.Max(0, scenario.TotalRows - scenario.InitialTop - 2)).ToHashSet(),
            CommittedCells = new HashSet<(int Row, int Column)>(),
            Traversal = traversal
        };
        if (scenario.UnscannedLeavingRow != 0 && state.ScannedRows.Remove(scenario.UnscannedLeavingRow))
            state.UnscannedRows.Add(scenario.UnscannedLeavingRow);
        state.CommittedCells = S2ExpectedCells(state.ScannedRows);
        var beforeSnapshot = state.Snapshot();

        var coordinatorSamples = new List<S2Sample>();
        var releaseSamples = new List<S2Sample>();
        var releaseFreshCounted = new List<S2Sample>();
        var traces = new List<RowScrollCoordinatorTrace>();
        var coordinatorFrames = scenario.CoordinatorFrames is { Count: > 0 } cf ? cf : new[] { new S2FrameSpec(0) };
        var coordinatorIndex = 0;
        long lastSequence = S2BaselineSequence;
        long autoSequence = S2BaselineSequence + 1;
        var currentGeneration = S2BaselineGeneration;
        long fakeMs = 0;
        var wheelGestures = 0;

        S2Sample BuildSample(S2FrameSpec spec, bool isRelease)
        {
            var afterRows = S2AfterRows(scenario, spec.TopOffsetTenths);
            var overlap = S2EvaluateOverlap(beforeRows, afterRows);
            SelectionAnchorVerdict verdict;
            if (spec.AnchorVerdict.HasValue) verdict = spec.AnchorVerdict.Value;
            else if (spec.AnchorRow.HasValue) verdict = SelectionAnchorVerdict.Unique;
            else if (spec.TopOffsetTenths % 10 != 0) verdict = SelectionAnchorVerdict.Weak;
            else
            {
                var expectedRow = scenario.BaselineAnchorRow - spec.TopOffsetTenths / 10;
                verdict = expectedRow is >= 1 and <= 4 ? SelectionAnchorVerdict.Unique : SelectionAnchorVerdict.None;
            }
            var anchorRow = spec.AnchorRow ?? (verdict == SelectionAnchorVerdict.Unique
                ? scenario.BaselineAnchorRow - spec.TopOffsetTenths / 10
                : null);
            var anchor = new SelectionAnchorObservation(verdict, anchorRow,
                verdict == SelectionAnchorVerdict.Unique ? baselineColumn : null, 100, 92, [], 0);
            var anchored = SelectionAnchorAdvancePolicy.Reconcile(overlap, anchor, scenario.BaselineAnchorRow);
            int? scrollbarDelta = spec.ScrollbarAbsent
                ? null
                : spec.ScrollbarPixelDelta ?? (int)Math.Round(spec.TopOffsetTenths / 10.0 * S2PixelsPerRow, MidpointRounding.AwayFromZero);
            var (scrollbarEvidence, reconciledScrollbarOnly, estimatedScrollbarRows) =
                S2ReconcileScrollbarEvidence(overlap, scrollbarDelta, S2PixelsPerRow);
            var evidence = scenario.AnchorActive ? anchored : scrollbarEvidence;
            var generation = spec.Generation ?? S2BaselineGeneration;
            var generationChanged = generation != currentGeneration;
            if (generationChanged) currentGeneration = generation;
            var interrupted = spec.CaptureInterrupted || generationChanged;
            var sequence = spec.Sequence ?? autoSequence;
            autoSequence = Math.Max(autoSequence, sequence + 1);
            var isFresh = FrameFreshness.IsDistinctNewFrame(spec.IsNewFrame, sequence, lastSequence);
            if (isFresh) lastSequence = sequence;
            int? anchorRowsAdvanced = anchor.Unique && anchor.Row.HasValue ? scenario.BaselineAnchorRow - anchor.Row.Value : null;
            var observation = new RowScrollObservation(evidence, spec.FrameDistance, scrollbarDelta,
                anchorRowsAdvanced, isFresh, interrupted);
            var sample = new S2Sample(observation, overlap, reconciledScrollbarOnly, scrollbarEvidence, estimatedScrollbarRows,
                anchored, anchor, afterRows, sequence, generation, isFresh, spec.ThumbAtTrackEnd);
            if (isRelease) releaseSamples.Add(sample);
            return sample;
        }

        var coordinatorResult = await RowScrollCoordinator.RunAsync(
            scenario.MaximumTicks,
            scenario.AcceptMode,
            settlePollMilliseconds: 10,
            (tick, _) =>
            {
                wheelGestures++;
                return Task.CompletedTask;
            },
            (_, _, phase, _) =>
            {
                if (phase == RowScrollPhase.Settle) fakeMs += 60;
                var spec = coordinatorFrames[Math.Min(coordinatorIndex++, coordinatorFrames.Count - 1)];
                var sample = BuildSample(spec, isRelease: false);
                coordinatorSamples.Add(sample);
                return Task.FromResult(sample.Observation);
            },
            traces.Add,
            CancellationToken.None,
            settleBudgetMs: 500,
            recoveryMs: 100,
            quietWindowMs: 0,
            elapsedMilliseconds: () => fakeMs,
            endProbe: scenario.AtTrackEndBefore);

        var timeoutProvisional = RowScrollReleasePolicy.TryCreateSettleTimeoutProvisional(coordinatorResult, out var timeoutEvidence);
        var provisionalRows = coordinatorResult.Accepted
            ? coordinatorResult.Evidence.AcceptedRows
            : timeoutProvisional ? timeoutEvidence.BestRows : null;

        var unsafeShift = coordinatorSamples.Any(s =>
            s.Observation.IsNewFrame
            && s.Observation.FrameDistance <= RowScrollCoordinator.StableFrameTolerance
            && s.Observation.Evidence.Decision == RowAdvanceDecision.TwoRows
            && s.Observation.Evidence.Strong);
        var releaseConfirmed = false;
        var releaseStableFrames = 0;
        var anchorReleaseStable = 0;
        var bottomStableFrames = 0;
        var releaseDecision = (RowAdvanceDecision?)null;
        RowAdvanceDecision? releaseEvidenceDecision = null;
        int? releasedAnchorRows = null;
        var releaseConflictSeen = false;
        var twoRowsConfirmed = false;
        var tracker = new SelectionAnchorReleaseTracker();
        var overshoot = new OvershootRecovery();
        long lastThumbSequence = -1;
        var releaseGeneration = S2BaselineGeneration;

        var lastCoordinatorSpec = coordinatorFrames[Math.Min(coordinatorIndex, coordinatorFrames.Count) - 1];
        var releaseFrames = scenario.ReleaseFrames is { Count: > 0 } rf
            ? rf
            : Repeat(lastCoordinatorSpec with
            {
                FrameDistance = 0,
                IsNewFrame = true,
                CaptureInterrupted = false,
                Generation = null,
                Sequence = null
            }, 8);

        for (var i = 0; i < releaseFrames.Count; i++)
        {
            var sample = BuildSample(releaseFrames[i], isRelease: true);
            if (sample.Generation != releaseGeneration)
            {
                releaseGeneration = sample.Generation;
                releaseStableFrames = 0;
                anchorReleaseStable = 0;
                bottomStableFrames = 0;
                releasedAnchorRows = null;
                releaseDecision = null;
                releaseEvidenceDecision = null;
                tracker = new SelectionAnchorReleaseTracker();
                twoRowsConfirmed = false;
                lastThumbSequence = -1;
                continue;
            }
            if (!sample.IsFresh) continue;
            releaseFreshCounted.Add(sample);

            var thumbFresh = FrameFreshness.IsDistinctNewFrame(true, sample.Sequence, lastThumbSequence);
            if (thumbFresh) lastThumbSequence = sample.Sequence;
            bottomStableFrames = thumbFresh && sample.ThumbAtTrackEnd
                && (!scenario.AtTrackEndBefore || sample.Observation.ScrollbarPixelDelta == 0)
                ? bottomStableFrames + 1
                : 0;

            var anchor = sample.Anchor;
            var anchored = sample.AnchoredEvidence;
            var stableFrame = sample.Observation.Stable;
            tracker.Observe(anchor, anchored, stableFrame, isNewFrame: true);
            anchorReleaseStable = tracker.StableFrames;
            releasedAnchorRows = anchor.Unique && anchor.Row.HasValue ? scenario.BaselineAnchorRow - anchor.Row.Value : null;
            var releaseAnchorConflict = anchored.Reason is "anchor_structure_conflict" or "anchor_grid_movement_conflict" or "anchor_impossible_shift";
            releaseConflictSeen |= stableFrame && releaseAnchorConflict;

            if (scenario.AllowTwoRows && sample.Generation == S2BaselineGeneration)
            {
                twoRowsConfirmed = overshoot.Observe(baselineAnchor, anchor, anchored, beforeRows, sample.AfterRows,
                    stableFrame, thumbFresh, sample.Observation.ScrollbarPixelDelta, S2PixelsPerRow, releaseConflictSeen);
            }
            else
            {
                twoRowsConfirmed = false;
            }

            unsafeShift |= stableFrame && (releasedAnchorRows is < 0 or > 1
                || (sample.Overlap.Strong && sample.Overlap.Decision == RowAdvanceDecision.TwoRows));

            releaseEvidenceDecision = anchored.Decision;
            if (stableFrame && anchored.Decision is RowAdvanceDecision.OneRow or RowAdvanceDecision.TwoRows)
            {
                releaseStableFrames = releaseDecision == anchored.Decision ? releaseStableFrames + 1 : 1;
                releaseDecision = anchored.Decision;
            }
            else
            {
                releaseDecision = null;
                releaseStableFrames = 0;
            }

            if (scenario.AtTrackEndBefore && coordinatorResult.Outcome == RowScrollCoordinatorOutcome.NoMovementStop
                && ObservedInventory.ConfirmEnd(true, releasedAnchorRows, anchorReleaseStable, bottomStableFrames,
                    S2RequiredStableFrames, releaseConflictSeen))
                break;
            if (unsafeShift && !scenario.AllowTwoRows) break;
            if (unsafeShift && !twoRowsConfirmed) continue;

            if (releaseStableFrames >= 2 && anchorReleaseStable >= S2RequiredStableFrames)
            {
                releaseConfirmed = true;
                break;
            }
        }

        var generationUnchanged = coordinatorSamples.Concat(releaseSamples)
            .All(s => s.Generation == S2BaselineGeneration && !s.Observation.CaptureInterrupted);
        var chain = coordinatorSamples.Where(s => s.Observation.IsNewFrame && !s.Observation.CaptureInterrupted)
            .Concat(releaseFreshCounted).ToArray();
        var chainConsecutive = S2ChainConsecutive(chain);
        var lastSample = releaseFreshCounted.Count > 0 ? releaseFreshCounted[^1] : coordinatorSamples[^1];
        var overlapTwo = lastSample.Overlap.Decision == RowAdvanceDecision.TwoRows && lastSample.Overlap.Strong;
        var overlapOne = lastSample.Overlap.Decision == RowAdvanceDecision.OneRow && lastSample.Overlap.Strong
            && lastSample.Overlap.OneRowScore <= RowAdvanceEvaluator.MatchTolerance
            && lastSample.Overlap.OneRowScore + RowAdvanceEvaluator.MovementTolerance
                < Math.Min(lastSample.Overlap.NoMoveScore, lastSample.Overlap.TwoRowScore);
        S2OfflineVerdict verdict;
        string reason;
        int committedTopDelta = 0;

        if (!generationUnchanged)
        {
            verdict = S2OfflineVerdict.Rejected;
            reason = "generation_or_capture_interrupted";
        }
        else if (coordinatorResult.Outcome == RowScrollCoordinatorOutcome.NoMovementStop && !unsafeShift)
        {
            if (scenario.AtTrackEndBefore && ObservedInventory.ConfirmEnd(true, releasedAnchorRows,
                    anchorReleaseStable, bottomStableFrames, S2RequiredStableFrames, releaseConflictSeen))
            {
                verdict = S2OfflineVerdict.BottomConfirmed;
                reason = "probe_end_confirm_end";
            }
            else if (!scenario.AtTrackEndBefore && SelectionAnchorAdvancePolicy.IsObservedBottom(
                    coordinatorResult.Tick, anchorReleaseStable, releasedAnchorRows, bottomStableFrames, S2RequiredStableFrames))
            {
                verdict = S2OfflineVerdict.BottomConfirmed;
                reason = "is_observed_bottom";
            }
            else if (unsafeShift || provisionalRows == 2)
            {
                (verdict, reason) = TwoRowDecision();
            }
            else if (coordinatorResult.Observation.ConfirmedZeroMovement && coordinatorResult.Observation.IsNewFrame)
            {
                verdict = S2OfflineVerdict.ConfirmedNoMove;
                reason = "confirmed_zero_movement";
            }
            else
            {
                verdict = S2OfflineVerdict.Ambiguous;
                reason = "evidence_conflict_or_unstable";
            }
        }
        else if (unsafeShift || provisionalRows == 2)
        {
            (verdict, reason) = TwoRowDecision();
        }
        else if (coordinatorResult.Outcome == RowScrollCoordinatorOutcome.NoMovementStop
            && coordinatorResult.Observation.ConfirmedZeroMovement && coordinatorResult.Observation.IsNewFrame)
        {
            verdict = S2OfflineVerdict.ConfirmedNoMove;
            reason = "confirmed_zero_movement";
        }
        else if (releaseConfirmed && releasedAnchorRows == 1 && lastSample.Anchor.Unique
            && releaseEvidenceDecision == RowAdvanceDecision.OneRow && overlapOne && !releaseConflictSeen)
        {
            if (!chainConsecutive)
            {
                verdict = S2OfflineVerdict.Rejected;
                reason = "confirming_frames_not_consecutive";
            }
            else
            {
                verdict = S2OfflineVerdict.ConfirmedOneRow;
                reason = "joint_anchor_overlap_one_row";
            }
        }
        else
        {
            verdict = S2OfflineVerdict.Ambiguous;
            reason = "evidence_conflict_or_unstable";
        }

        var cellsBefore = state.CommittedCells.Count;
        if (verdict == S2OfflineVerdict.ConfirmedOneRow)
        {
            var newTop = Math.Min(scenario.MaxVisibleTop, state.LogicalTopRow + 1);
            traversal.Advance(state.LogicalTopRow, 1, true);
            state.LogicalTopRow = newTop;
            CommitViewportCandidates(newTop);
            committedTopDelta = 1;
        }
        else if (verdict == S2OfflineVerdict.ConfirmedTwoRows)
        {
            var newTop = Math.Min(scenario.MaxVisibleTop, state.LogicalTopRow + 2);
            traversal.RecoverTwoRows(state.LogicalTopRow);
            state.LogicalTopRow = newTop;
            CommitViewportCandidates(newTop);
            committedTopDelta = 2;
        }

        void CommitViewportCandidates(int top)
        {
            var candidates = ScanController.BuildOverlapScanCandidates(
                top, scenario.MaxVisibleTop, scenario.TotalRows, 4, state.ScannedRows).ToArray();
            foreach (var candidate in candidates)
            {
                state.UnscannedRows.Remove(candidate.LogicalRow);
                if (state.ScannedRows.Add(candidate.LogicalRow))
                    for (var column = 1; column <= S2Columns; column++)
                        state.CommittedCells.Add((candidate.LogicalRow, column));
            }
        }

        (S2OfflineVerdict, string) TwoRowDecision()
        {
            if (lastSample.Anchor.Verdict == SelectionAnchorVerdict.Multiple)
                return (S2OfflineVerdict.Ambiguous, "multiple_anchor_candidates");
            if (lastSample.AnchoredEvidence.Decision == RowAdvanceDecision.Ambiguous)
                return (S2OfflineVerdict.Ambiguous, "anchor_evidence_conflict");
            if (!overlapTwo)
                return (S2OfflineVerdict.Ambiguous, "overlap_not_unique_two_rows");
            if (!scenario.AllowTwoRows)
                return (S2OfflineVerdict.Rejected, "two_rows_disallowed");
            if (!releaseConfirmed || !twoRowsConfirmed || releasedAnchorRows != 2
                || anchorReleaseStable < S2RequiredStableFrames || releaseStableFrames < 2)
                return (S2OfflineVerdict.Rejected, "two_row_release_unconfirmed");
            if (!chainConsecutive)
                return (S2OfflineVerdict.Rejected, "confirming_frames_not_consecutive");
            if (!ScanController.CanRecoverOverlap(state.ScannedRows, state.LogicalTopRow, scenario.MaxVisibleTop, scenario.TotalRows))
                return (S2OfflineVerdict.Rejected, "leaving_rows_unscanned_gap_risk");
            return (S2OfflineVerdict.ConfirmedTwoRows, "joint_anchor_overlap_two_rows");
        }

        return new S2ReplayOutcome(
            verdict,
            reason,
            committedTopDelta,
            state.CommittedCells.Count - cellsBefore,
            coordinatorResult.Outcome,
            coordinatorResult.Evidence.Decision,
            coordinatorResult.Tick,
            coordinatorResult.Sample,
            twoRowsConfirmed,
            releaseConfirmed,
            chainConsecutive,
            generationUnchanged,
            ObservedInventory.ConfirmEnd(scenario.AtTrackEndBefore, releasedAnchorRows, anchorReleaseStable,
                bottomStableFrames, S2RequiredStableFrames, releaseConflictSeen),
            coordinatorSamples,
            releaseSamples,
            traces,
            wheelGestures,
            beforeSnapshot,
            state.Snapshot(),
            baselineAnchor);
    }

    private static bool S2ChainConsecutive(IReadOnlyList<S2Sample> samples)
    {
        if (samples.Count < 2) return false;
        for (var i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            if (!s.Observation.IsNewFrame || s.Observation.CaptureInterrupted) return false;
            if (i > 0 && s.Sequence != samples[i - 1].Sequence + 1) return false;
        }
        return true;
    }

    private static (RowAdvanceEvidence Evidence, RowAdvanceEvidence ReconciledScrollbarOnly, double? EstimatedScrollbarRows)
        S2ReconcileScrollbarEvidence(RowAdvanceEvidence structuralEvidence, int? directionalScrollbarDelta, double scrollbarPixelsPerRow)
    {
        var evidence = directionalScrollbarDelta is int pixelDelta
            ? RowAdvanceEvaluator.ReconcileScrollbarPosition(structuralEvidence, pixelDelta, scrollbarPixelsPerRow)
            : structuralEvidence;
        var reconciledScrollbarOnly = evidence;
        var estimatedScrollbarRows = directionalScrollbarDelta is int overshotPixelDelta && scrollbarPixelsPerRow >= 1
            ? Math.Max(0, overshotPixelDelta) / scrollbarPixelsPerRow
            : (double?)null;
        if (estimatedScrollbarRows > 1.5)
        {
            evidence = evidence with
            {
                Decision = RowAdvanceDecision.TwoRows,
                BestRows = Math.Max(2, (int)Math.Round(estimatedScrollbarRows.Value, MidpointRounding.AwayFromZero)),
                Strong = true,
                Reason = "scrollbar_overshot_above_single_row_limit"
            };
        }
        return (evidence, reconciledScrollbarOnly, estimatedScrollbarRows);
    }

    private static RowAdvanceEvidence S2EvaluateOverlap(RowVisualSignature[] beforeRows, RowVisualSignature[] afterRows)
    {
        static int Average(RowVisualSignature[] before, RowVisualSignature[] after, params (int B, int A)[] pairs) =>
            (int)Math.Round(pairs.Average(p => RowVisualSignatureExtractor.Distance(before[p.B], after[p.A])),
                MidpointRounding.AwayFromZero);
        var noMove = Average(beforeRows, afterRows, (0, 0), (1, 1), (2, 2), (3, 3));
        var oneRow = Average(beforeRows, afterRows, (1, 0), (2, 1), (3, 2));
        var twoRows = Average(beforeRows, afterRows, (2, 0), (3, 1));
        return RowAdvanceEvaluator.Evaluate(noMove, oneRow, twoRows, noMove);
    }

    private static RowVisualSignature[] S2AfterRows(S2ScenarioSpec scenario, int tenths)
    {
        var baseRows = scenario.InitialTop + tenths / 10;
        var rows = new RowVisualSignature[4];
        for (var visual = 0; visual < 4; visual++)
        {
            var first = S2Signature(scenario, baseRows + visual);
            if (tenths % 10 == 0)
            {
                rows[visual] = first;
            }
            else
            {
                var second = S2Signature(scenario, baseRows + visual + 1);
                var blended = new short[first.NormalizedLuminance.Length];
                for (var i = 0; i < blended.Length; i++)
                    blended[i] = (short)((first.NormalizedLuminance[i] + second.NormalizedLuminance[i]) / 2);
                rows[visual] = new RowVisualSignature(first.Hash ^ second.Hash, blended);
            }
        }
        return rows;
    }

    private static RowVisualSignature S2Signature(S2ScenarioSpec scenario, int logicalRow)
    {
        var key = scenario.VisualKeySelector?.Invoke(logicalRow) ?? logicalRow;
        var samples = new short[192];
        for (var i = 0; i < samples.Length; i++)
        {
            var h = ((uint)(key * 2654435761) & 0xFFFFFFFFu) ^ ((uint)((i + 1) * 2246822519) & 0xFFFFFFFFu);
            h ^= h >> 15;
            h *= 2246822519u;
            h ^= h >> 13;
            h *= 3266489917u;
            h ^= h >> 16;
            samples[i] = (h & 1u) == 0 ? (short)100 : (short)-100;
        }
        return new RowVisualSignature(unchecked((ulong)key), samples);
    }
}
