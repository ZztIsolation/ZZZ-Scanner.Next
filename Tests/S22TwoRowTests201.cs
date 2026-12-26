using System.Drawing;
using ZZZScannerNext.Core;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> S22TwoRowTests201()
    {
        yield return ("S2.2 policy: FixedTwoRowScrollPolicy CanRequestTwoRows positive and all negative guards",
            S22TestPolicyGuardsAsync);
        yield return ("S2.2 policy: FixedTwoRowScrollPolicy DetentsForTick and constants",
            S22TestDetentsForTickAsync);
        yield return ("S2.2 coordinator: allowSettledTwoRows waits for 2 stable TwoRows frames",
            S22TestCoordinatorSettledTwoRowsAsync);
        yield return ("S2.2 coordinator: allowSettledTwoRows accepts coalesced OneRow cleanly",
            S22TestCoordinatorCoalescedOneRowAsync);
        yield return ("S2.2 coordinator: allowSettledTwoRows disables earlyStrongOneRow even with EarlyOneRow mode",
            S22TestCoordinatorDisablesEarlyOneRowAsync);
        yield return ("S2.2 coordinator: default allowSettledTwoRows=false preserves accept_overshot_for_block",
            S22TestCoordinatorDefaultOvershotRegressionAsync);
        yield return ("S2.2 integration: full multi-viewport traversal mixing 1-row, 2-row, coalesced 1-row and ScanBenchmark",
            S22TestMultiViewportTraversalAndBenchmarkAsync);
        yield return ("S2.2 benchmark contract: negative counterexamples rejected by ScanBenchmark",
            S22TestBenchmarkContractNegativeAsync);
        yield return ("S2.2 counterexamples: OvershootRecovery rejects 3-row, mismatch, ratio 1.0, baseline row 2 and conflict",
            S22TestOvershootCounterexamplesAsync);
        yield return ("S2.2 pitch: fractional inlier-mean ScrollRecovery accepts S42 sequence and verified two-row samples",
            S22TestFractionalPitchAndTwoRowOvershootAsync);
    }

    private static Task S22TestPolicyGuardsAsync()
    {
        var anchorRow3 = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 3, 9, 100, 92, [], 0);
        var anchorRow2 = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 2, 9, 100, 92, [], 0);
        var anchorRow4 = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 4, 9, 100, 92, [], 0);
        var anchorMultiple = new SelectionAnchorObservation(SelectionAnchorVerdict.Multiple, 3, 9, 100, 92, [], 0);
        var anchorWeak = new SelectionAnchorObservation(SelectionAnchorVerdict.Weak, 3, 9, 100, 92, [], 0);
        var thumbFound = new ScanController.ScrollbarThumbProbe(true, 100, 200, 100, 150, IsNewFrame: true, FrameSequence: 1000);
        var thumbMissing = new ScanController.ScrollbarThumbProbe(false, 0, 0, 0, 0, IsNewFrame: true, FrameSequence: 1000);
        const double pitch = 6.0;
        const int scrollBottomY = 224; // 224 - 200 = 24 == 4 * 6.0 (exact boundary)

        bool Call(
            bool allowTwoRows = true,
            bool anchorActive = true,
            bool probeEnd = false,
            bool dxgiActive = true,
            ScanPace pace = ScanPace.Normal,
            int top = 6,
            int maxTop = 10, // top + 2 == 8 <= maxTop - 2 == 8 (exact boundary)
            SelectionAnchorObservation? baseline = null,
            bool useNullBaseline = false,
            ScanController.ScrollbarThumbProbe? thumb = null,
            double ppr = pitch,
            int bottomY = scrollBottomY) =>
            FixedTwoRowScrollPolicy.CanRequestTwoRows(
                allowTwoRows,
                anchorActive,
                probeEnd,
                dxgiActive,
                pace,
                top,
                maxTop,
                useNullBaseline ? null : (baseline ?? anchorRow3),
                thumb ?? thumbFound,
                ppr,
                bottomY);

        // Positive control at exact boundaries (top=6, top+2==maxTop-2, bottomMargin==4*pitch).
        AssertTrue(Call(), "positive boundary control must allow two-row request");
        AssertTrue(Call(top: 12, maxTop: 20, ppr: 8.5, bottomY: 234), "mid-list safe case must allow two-row request");

        // Guard 1: allowTwoRows, environmentEligible, anchorActive, probeEnd, dxgiActive, pace
        AssertTrue(!Call(allowTwoRows: false), "allowTwoRows=false must block");
        AssertTrue(!FixedTwoRowScrollPolicy.CanRequestTwoRows(
            true, true, false, true, ScanPace.Normal, 6, 10, anchorRow3, thumbFound, 6.0, 224, environmentEligible: false),
            "environmentEligible=false must block");
        AssertTrue(!Call(anchorActive: false), "anchorActive=false must block");
        AssertTrue(!Call(probeEnd: true), "probeEnd=true must block");
        AssertTrue(!Call(dxgiActive: false), "dxgiActive=false must block");
        AssertTrue(!Call(pace: ScanPace.Uneven), "pace=Uneven must block");
        AssertTrue(!Call(pace: ScanPace.Slow), "pace=Slow must block");

        // Guard 2: visibleTopLogicalRow >= MinTopRowForTwoRow (6)
        AssertTrue(!Call(top: 1), "top=1 must block");
        AssertTrue(!Call(top: 5), "top=5 must block to preserve 1-row pitch calibration");

        // Guard 3: visibleTopLogicalRow + 2 <= maxVisibleTop - 2
        AssertTrue(!Call(top: 6, maxTop: 9), "top+2 > maxTop-2 must block");
        AssertTrue(!Call(top: 7, maxTop: 10), "top=7 maxTop=10 must block");

        // Guard 4: baselineAnchor is { Unique: true, Row: 3 }
        AssertTrue(!Call(useNullBaseline: true), "null baselineAnchor must block");
        AssertTrue(!Call(baseline: anchorRow2), "baselineRow=2 must block");
        AssertTrue(!Call(baseline: anchorRow4), "baselineRow=4 must block");
        AssertTrue(!Call(baseline: anchorMultiple), "Multiple anchor must block");
        AssertTrue(!Call(baseline: anchorWeak), "Weak anchor must block");

        // Guard 5: beforeScrollbar.Found && scrollbarPixelsPerRow >= 2 && IsFinite
        AssertTrue(!Call(thumb: thumbMissing), "missing scrollbar thumb must block");
        AssertTrue(!Call(ppr: 0), "pitch=0 must block");
        AssertTrue(!Call(ppr: 1.99), "pitch<2 must block");
        AssertTrue(!Call(ppr: double.NaN), "NaN pitch must block");
        AssertTrue(!Call(ppr: double.PositiveInfinity), "infinite pitch must block");

        // Guard 6: scrollBottomY - beforeScrollbar.EndY >= 4 * scrollbarPixelsPerRow (and +1px padding when pitch < 4)
        AssertTrue(!Call(bottomY: 223), "bottom margin 23 < 4*6=24 must block");
        AssertTrue(!Call(thumb: new ScanController.ScrollbarThumbProbe(true, 100, 201, 100, 150, IsNewFrame: true, FrameSequence: 1000), bottomY: 224),
            "bottom margin 23 via EndY=201 must block");
        AssertTrue(!Call(ppr: 2.0, bottomY: 211), "pitch=2 gap=11 < 4*(2+1)=12 must block");
        AssertTrue(Call(ppr: 2.0, bottomY: 212), "pitch=2 gap=12 == 4*(2+1)=12 must allow");

        return Task.CompletedTask;
    }

    private static Task S22TestDetentsForTickAsync()
    {
        AssertEqual(6, FixedTwoRowScrollPolicy.MinTopRowForTwoRow);
        AssertEqual(4, FixedTwoRowScrollPolicy.MinRowsMarginToBottom);
        AssertEqual(2, FixedTwoRowScrollPolicy.TwoRowDetentCount);
        AssertEqual(55, FixedTwoRowScrollPolicy.TwoRowDetentIntervalMs);
        AssertEqual(650, FixedTwoRowScrollPolicy.MinTwoRowSettleBudgetMs);

        AssertEqual(2, FixedTwoRowScrollPolicy.DetentsForTick(true, 1));
        AssertEqual(1, FixedTwoRowScrollPolicy.DetentsForTick(true, 2));
        AssertEqual(1, FixedTwoRowScrollPolicy.DetentsForTick(true, 3));
        AssertEqual(1, FixedTwoRowScrollPolicy.DetentsForTick(false, 1));
        AssertEqual(1, FixedTwoRowScrollPolicy.DetentsForTick(false, 2));
        return Task.CompletedTask;
    }

    private static async Task S22TestCoordinatorSettledTwoRowsAsync()
    {
        var overshootEvidence = new RowAdvanceEvidence(
            RowAdvanceDecision.TwoRows, 2, 10, 60, 50, true, 90, 60, 10, 40,
            "scrollbar_overshot_above_single_row_limit");
        var confirmedTwoEvidence = new RowAdvanceEvidence(
            RowAdvanceDecision.TwoRows, 2, 8, 70, 62, true, 95, 70, 8, 42,
            "anchor_2_rows_confirmed");

        var frames = new[]
        {
            new RowScrollObservation(overshootEvidence, FrameDistance: 12, ScrollbarPixelDelta: 20, AnchorRowsAdvanced: null, IsNewFrame: true),
            new RowScrollObservation(confirmedTwoEvidence, FrameDistance: 12, ScrollbarPixelDelta: 24, AnchorRowsAdvanced: 2, IsNewFrame: true),
            new RowScrollObservation(confirmedTwoEvidence, FrameDistance: 0, ScrollbarPixelDelta: 24, AnchorRowsAdvanced: 2, IsNewFrame: true),
            new RowScrollObservation(confirmedTwoEvidence, FrameDistance: 0, ScrollbarPixelDelta: 24, AnchorRowsAdvanced: 2, IsNewFrame: true)
        };
        var idx = 0;
        var traces = new List<RowScrollCoordinatorTrace>();
        long nowMs = 0;

        var result = await RowScrollCoordinator.RunAsync(
            maximumTicks: 2,
            acceptMode: ScrollAcceptMode.EarlyOneRow, // earlyStrongOneRow must NOT fire for TwoRows
            settlePollMilliseconds: 10,
            issueWheelAsync: (_, _) => Task.CompletedTask,
            captureObservationAsync: (_, _, _, _) =>
            {
                nowMs += 15;
                var obs = frames[Math.Min(idx++, frames.Length - 1)];
                return Task.FromResult(obs);
            },
            trace: traces.Add,
            token: CancellationToken.None,
            settleBudgetMs: FixedTwoRowScrollPolicy.MinTwoRowSettleBudgetMs,
            elapsedMilliseconds: () => nowMs,
            allowSettledTwoRows: true);

        AssertEqual(RowScrollCoordinatorOutcome.Accepted, result.Outcome);
        AssertEqual(RowAdvanceDecision.TwoRows, result.Evidence.Decision);
        AssertTrue(!traces.Any(t => t.Action == "accept_overshot_for_block"),
            "allowSettledTwoRows=true must NOT trigger accept_overshot_for_block");
        AssertTrue(traces.Any(t => t.Action == "accept_settled"),
            "must wait until settled acceptance");
        AssertEqual(5, idx); // FastProbe(3: unstable, unstable, stable) -> enterSettle resets count -> Settle(2: stable, stable)
        AssertEqual(RowScrollPhase.Settle, result.Phase);
    }

    private static async Task S22TestCoordinatorCoalescedOneRowAsync()
    {
        var oneRowEvidence = new RowAdvanceEvidence(
            RowAdvanceDecision.OneRow, 1, 6, 66, 60, true, 88, 6, 66, 35,
            "anchor_1_row_confirmed");

        var frames = new[]
        {
            new RowScrollObservation(oneRowEvidence, FrameDistance: 12, ScrollbarPixelDelta: 6, AnchorRowsAdvanced: 1, IsNewFrame: true),
            new RowScrollObservation(oneRowEvidence, FrameDistance: 0, ScrollbarPixelDelta: 12, AnchorRowsAdvanced: 1, IsNewFrame: true),
            new RowScrollObservation(oneRowEvidence, FrameDistance: 0, ScrollbarPixelDelta: 12, AnchorRowsAdvanced: 1, IsNewFrame: true)
        };
        var idx = 0;
        var traces = new List<RowScrollCoordinatorTrace>();
        long nowMs = 0;

        var result = await RowScrollCoordinator.RunAsync(
            maximumTicks: 2,
            acceptMode: ScrollAcceptMode.Safe,
            settlePollMilliseconds: 10,
            issueWheelAsync: (_, _) => Task.CompletedTask,
            captureObservationAsync: (_, _, _, _) =>
            {
                nowMs += 15;
                var obs = frames[Math.Min(idx++, frames.Length - 1)];
                return Task.FromResult(obs);
            },
            trace: traces.Add,
            token: CancellationToken.None,
            settleBudgetMs: FixedTwoRowScrollPolicy.MinTwoRowSettleBudgetMs,
            elapsedMilliseconds: () => nowMs,
            allowSettledTwoRows: true);

        AssertEqual(RowScrollCoordinatorOutcome.Accepted, result.Outcome);
        AssertEqual(RowAdvanceDecision.OneRow, result.Evidence.Decision);
        AssertTrue(!traces.Any(t => t.Action == "accept_overshot_for_block"));
        AssertEqual(3, idx);
        AssertTrue(result.Observation.Stable);
    }

    private static async Task S22TestCoordinatorDisablesEarlyOneRowAsync()
    {
        var strongOneRow = new RowAdvanceEvidence(
            RowAdvanceDecision.OneRow, 1, 4, 84, 80, true, 90, 4, 84, 38,
            "one_row_structurally_confirmed");
        AssertTrue(!strongOneRow.UsesScrollbarPosition, "fixture must not use scrollbar reason");

        var idx = 0;
        var traces = new List<RowScrollCoordinatorTrace>();
        var result = await RowScrollCoordinator.RunAsync(
            maximumTicks: 1,
            acceptMode: ScrollAcceptMode.EarlyOneRow,
            settlePollMilliseconds: 10,
            issueWheelAsync: (_, _) => Task.CompletedTask,
            captureObservationAsync: (_, _, _, _) =>
            {
                idx++;
                return Task.FromResult(new RowScrollObservation(
                    strongOneRow, FrameDistance: 0, ScrollbarPixelDelta: null, AnchorRowsAdvanced: 1, IsNewFrame: true));
            },
            trace: traces.Add,
            token: CancellationToken.None,
            settleBudgetMs: FixedTwoRowScrollPolicy.MinTwoRowSettleBudgetMs,
            allowSettledTwoRows: true);

        AssertEqual(RowScrollCoordinatorOutcome.Accepted, result.Outcome);
        AssertEqual(RowAdvanceDecision.OneRow, result.Evidence.Decision);
        AssertEqual(2, idx);
        AssertEqual(2, result.Sample);
        AssertTrue(!traces.Any(t => t.Sample == 1 && t.Action == "accept"),
            "allowSettledTwoRows=true must disable EarlyOneRow 1-frame accept");
    }

    private static async Task S22TestCoordinatorDefaultOvershotRegressionAsync()
    {
        var overshootEvidence = new RowAdvanceEvidence(
            RowAdvanceDecision.TwoRows, 2, 10, 60, 50, true, 90, 60, 10, 40,
            "scrollbar_overshot_above_single_row_limit");
        var traces = new List<RowScrollCoordinatorTrace>();
        var result = await RowScrollCoordinator.RunAsync(
            maximumTicks: 2,
            acceptMode: ScrollAcceptMode.Safe,
            settlePollMilliseconds: 10,
            issueWheelAsync: (_, _) => Task.CompletedTask,
            captureObservationAsync: (_, _, _, _) => Task.FromResult(
                new RowScrollObservation(overshootEvidence, FrameDistance: 12, ScrollbarPixelDelta: 36, IsNewFrame: true)),
            trace: traces.Add,
            token: CancellationToken.None);

        AssertEqual(RowScrollCoordinatorOutcome.Accepted, result.Outcome);
        AssertEqual(1, result.Sample);
        AssertTrue(traces.Any(t => t.Action == "accept_overshot_for_block"),
            "default allowSettledTwoRows=false must preserve accept_overshot_for_block");
    }

    private static (List<string> LogLines, List<DriveDiscExport> Exports) S22BuildValidTraversal(string stamp, bool assertInvariants = true)
    {
        const int columns = 9;
        const int visibleRows = 4;
        const int totalRows = 20;
        const int maxVisibleTop = totalRows - visibleRows + 1; // 17
        const int inventoryCount = totalRows * columns; // 180
        const int generation = 1;
        const int scrollBottomY = 400;
        const double nominalPitch = 6.0;

        var recovery = new ScrollRecovery();
        _ = recovery.SettleBudget(generation); // initialize generation
        var traversal = new VerifiedInventoryTraversal(columns);
        var scannedRows = new HashSet<int>();
        var visitedCells = new HashSet<(int Row, int Column)>();
        var exports = new List<DriveDiscExport>();
        var logLines = new List<string>();
        var seq = 1;
        var itemIndex = 0;

        void Event(string kind, string detail) =>
            logLines.Add($"[2026-12-25T18:50:{Math.Min(59, seq / 20):D2}.{seq % 1000:D3}0000Z] EVENT #{seq++} {kind}: {detail}");

        Event("SCAN_PROCESS", $"candidate={stamp}");
        logLines.Add("[2026-12-25T18:50:00Z] Start scan. MaxItems=0, OcrWorkers=1, OcrBatchSize=1, OcrQueueCapacity=4, OcrIntraOpThreads=1");
        logLines.Add("[2026-12-25T18:50:00Z] SelectionAnchorMode=Verify");
        logLines.Add($"[2026-12-25T18:50:00Z] Traversal: overlap-signature-page. inventoryCount={inventoryCount}, columns={columns}");

        var top = 1;
        var twoRowJumps = new List<(int From, int To)>();
        var coalescedFallbackSeen = false;
        var tailOneRowGuards = 0;

        RowVisualSignature[] ViewportRows(int t) =>
            Enumerable.Range(0, visibleRows).Select(r => S22MakeRowSignature(t + r)).ToArray();

        var baselineAnchor = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 3, 9, 100, 92, [], 0);
        var afterAnchorTwo = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 1, 9, 100, 92, [], 0);
        var twoRowDecision = new RowAdvanceEvidence(RowAdvanceDecision.TwoRows, 2, 0, 80, 80, true, 90, 80, 0, 50, "anchor_2_rows_confirmed");

        while (true)
        {
            Event("VIEWPORT_CONFIRMED", $"phase=entry, top={top}, maxVisibleTop={maxVisibleTop}");
            var candidates = ScanController.BuildOverlapScanCandidates(top, maxVisibleTop, totalRows, visibleRows, scannedRows).ToArray();
            foreach (var candidate in candidates)
            {
                var logicalRow = candidate.LogicalRow;
                if (assertInvariants) AssertTrue(!scannedRows.Contains(logicalRow), $"duplicate logical row scan {logicalRow}");
                for (var col = 1; col <= columns; col++)
                {
                    itemIndex++;
                    if (assertInvariants) AssertTrue(visitedCells.Add((logicalRow, col)), $"duplicate cell ({logicalRow}, {col})");
                    var disc = SampleDisc(itemIndex);
                    disc.Name = $"S22盘_{logicalRow}_{col}";
                    exports.Add(disc);
                    Event("ITEM_TARGET_VERIFICATION", $"index={itemIndex}, kind=ChangedText");
                    Event("ITEM_POSITION_VERIFIED", $"index={itemIndex}, logicalRow={logicalRow}, column={col}");
                    if (itemIndex > 2)
                    {
                        Event("CELL_TIMING",
                            $"index={itemIndex}, pass=1, logicalRow={logicalRow}, visualRow={candidate.VisualRow}, col={col}/{columns}, afterScroll={top > 1}, postScrollFirstCell={col == 1 && top > 1}, targetVerificationKind=ChangedText");
                    }
                }
                scannedRows.Add(logicalRow);
                Event("OVERLAP_ROW_SCANNED", $"logicalRow={logicalRow}, scannedRows={scannedRows.Count}/{totalRows}");
            }

            if (top >= maxVisibleTop)
            {
                break;
            }

            var allowTwoRows = ScanController.CanRecoverOverlap(scannedRows, top, maxVisibleTop, totalRows);
            var thumbEndY = 100 + (int)Math.Round(top * nominalPitch);
            var beforeThumb = new ScanController.ScrollbarThumbProbe(true, thumbEndY - 30, thumbEndY, 100, thumbEndY - 15, IsNewFrame: true, FrameSequence: 1000 + top);
            var observedPitch = recovery.ObservedPitch(generation);
            var canTwo = FixedTwoRowScrollPolicy.CanRequestTwoRows(
                allowTwoRows,
                anchorActive: true,
                probeEnd: false,
                dxgiActive: true,
                pace: ScanPace.Normal,
                visibleTopLogicalRow: top,
                maxVisibleTop: maxVisibleTop,
                baselineAnchor: baselineAnchor,
                beforeScrollbar: beforeThumb,
                scrollbarPixelsPerRow: observedPitch,
                scrollBottomY: scrollBottomY);

            if (assertInvariants && top < FixedTwoRowScrollPolicy.MinTopRowForTwoRow)
                AssertTrue(!canTwo, $"top={top} must stay 1-row during calibration");
            if (top + 2 > maxVisibleTop - 2)
            {
                if (assertInvariants) AssertTrue(!canTwo, $"top={top} near bottom must stay 1-row");
                tailOneRowGuards++;
            }

            int actualAdvance;
            if (canTwo && top == 10)
            {
                if (assertInvariants) AssertEqual(2, FixedTwoRowScrollPolicy.DetentsForTick(true, 1));
                actualAdvance = 1;
                coalescedFallbackSeen = true;
                recovery.RecordPitch(generation, (int)nominalPitch);
                traversal.Advance(top, 1, true);
                Event("WHEEL_ANCHOR_DECISION", $"fromTop={top}, mode=Verify, rowsAdvanced=1, source=anchor, reason=anchor_1_row_confirmed");
                Event("ROW_SCROLL_DONE", $"fromTop={top}, estimatedToTop={top + 1}, requestedToTop={top + 2}, rowsAdvanced=1, reason=anchor_1_row_confirmed");
            }
            else if (canTwo)
            {
                if (assertInvariants)
                {
                    AssertEqual(2, FixedTwoRowScrollPolicy.DetentsForTick(true, 1));
                    AssertTrue(allowTwoRows, $"CanRecoverOverlap must allow jump at top={top}");
                }
                var overshoot = new OvershootRecovery();
                var beforeRows = ViewportRows(top);
                var afterRows = ViewportRows(top + 2);
                var delta = (int)Math.Round(nominalPitch * 2);
                if (assertInvariants)
                {
                    AssertTrue(!overshoot.Observe(baselineAnchor, afterAnchorTwo, twoRowDecision, beforeRows, afterRows,
                        stable: true, thumbFresh: true, delta: delta, pixelsPerRow: observedPitch, conflict: false),
                        "first matching frame alone must not confirm 2-row overshoot");
                    AssertTrue(overshoot.Observe(baselineAnchor, afterAnchorTwo, twoRowDecision, beforeRows, afterRows,
                        stable: true, thumbFresh: true, delta: delta, pixelsPerRow: observedPitch, conflict: false),
                        "second matching stable frame must confirm 2-row overshoot");
                }
                traversal.RecoverTwoRows(top);
                twoRowJumps.Add((top, top + 2));
                actualAdvance = 2;
                Event("WHEEL_ANCHOR_DECISION", $"fromTop={top}, mode=Verify, rowsAdvanced=2, source=anchor, reason=verified_two_row_recovery");
                Event("ROW_SCROLL_DONE", $"fromTop={top}, estimatedToTop={top + 2}, requestedToTop={top + 2}, rowsAdvanced=2, reason=verified_two_row_recovery");
                Event("OVERLAP_SCROLL_TWO_ROW_COVERAGE_ACCEPTED", $"fromTop={top}, toTop={top + 2}, firstPending={top + 3}, coveredThrough={top + 2}");
            }
            else
            {
                if (assertInvariants) AssertEqual(1, FixedTwoRowScrollPolicy.DetentsForTick(false, 1));
                actualAdvance = 1;
                recovery.RecordPitch(generation, (int)nominalPitch);
                traversal.Advance(top, 1, true);
                Event("WHEEL_ANCHOR_DECISION", $"fromTop={top}, mode=Verify, rowsAdvanced=1, source=anchor, reason=anchor_1_row_confirmed");
                Event("ROW_SCROLL_DONE", $"fromTop={top}, estimatedToTop={top + 1}, requestedToTop={top + 1}, rowsAdvanced=1, reason=anchor_1_row_confirmed");
            }

            Event("OVERLAP_SCROLL_ACCEPTED", $"fromTop={top}, toTop={top + actualAdvance}, rowsAdvanced={actualAdvance}");
            top += actualAdvance;
        }

        if (assertInvariants)
        {
            AssertEqual(4, twoRowJumps.Count);
            AssertEqual((6, 8), twoRowJumps[0]);
            AssertEqual((8, 10), twoRowJumps[1]);
            AssertEqual((11, 13), twoRowJumps[2]);
            AssertEqual((13, 15), twoRowJumps[3]);
            AssertTrue(coalescedFallbackSeen, "expected coalesced 1-row fallback at top=10");
            AssertEqual(2, tailOneRowGuards);
            AssertEqual(nominalPitch, recovery.ObservedPitch(generation));
            AssertTrue(traversal.Trusted, "VerifiedInventoryTraversal must remain trusted");
            AssertEqual(totalRows, scannedRows.Count);
            AssertEqual(inventoryCount, visitedCells.Count);

            var expectedCells = Enumerable.Range(1, totalRows)
                .SelectMany(r => Enumerable.Range(1, columns).Select(c => (r, c)))
                .ToHashSet();
            AssertTrue(visitedCells.SetEquals(expectedCells), "exact 100% (Row, Column) coverage with 0 gaps and 0 duplicates");
        }

        Event("INVENTORY_END_OBSERVED", $"totalRows={totalRows}, count={inventoryCount}, lastRowColumns={columns}");
        logLines.Add($"[2026-12-25T18:50:59Z] End: overlap-signature-page completed. visited={inventoryCount}, expectedInventory={inventoryCount}, queued={inventoryCount}, completed={inventoryCount}, failed=0.");
        Event("SCAN_TERMINAL", $"visited={inventoryCount}, queued={inventoryCount}, completed={inventoryCount}, failed=0, partial=False, terminationCode=, exportFile=export.json");
        return (logLines, exports);
    }

    private static Task S22TestMultiViewportTraversalAndBenchmarkAsync()
    {
        var (logLines, exports) = S22BuildValidTraversal("2.0.1-s22", assertInvariants: true);
        var tempDir = Directory.CreateTempSubdirectory("s22-bench-").FullName;
        try
        {
            File.WriteAllLines(Path.Combine(tempDir, "scan.log"), logLines);
            ScanCheckpoint.SaveAtomic(Path.Combine(tempDir, "export.json"), exports);
            var code = RunBenchmarkQuiet(tempDir, out var output);
            AssertEqual(0, code);
            AssertTrue(output.Contains("acceptance.strict_one_way_scroll=pass", StringComparison.Ordinal), output);
            AssertTrue(output.Contains("current.verified_two_row_scroll_count=4", StringComparison.Ordinal), output);
            AssertTrue(output.Contains("current.overlap_confirmed_two_row_accept_count=4", StringComparison.Ordinal), output);
            AssertTrue(output.Contains("current.row_scroll_non_unit_done_count=4", StringComparison.Ordinal), output);
            foreach (var requiredPass in new[]
            {
                "acceptance.overlap_rows_complete=pass",
                "acceptance.overlap_no_missing_rows=pass",
                "acceptance.task_complete=pass",
                "acceptance.full_scan_complete=pass",
                "acceptance.no_export_duplicates=pass",
                "acceptance.export_consistency=pass",
                "acceptance.scroll_overshot_recovered=pass",
                "acceptance.no_false_scroll_advance=pass",
                "acceptance.target_verification_consistency=pass"
            })
            {
                AssertTrue(output.Contains(requiredPass, StringComparison.Ordinal), $"Missing {requiredPass} in:\n{output}");
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }

        return Task.CompletedTask;
    }

    private static Task S22TestBenchmarkContractNegativeAsync()
    {
        void CheckCase(string label, List<string> lines, List<DriveDiscExport> exports, int expectedExit, string expectedGate)
        {
            var dir = Directory.CreateTempSubdirectory("s22-neg-").FullName;
            try
            {
                File.WriteAllLines(Path.Combine(dir, "scan.log"), lines);
                ScanCheckpoint.SaveAtomic(Path.Combine(dir, "export.json"), exports);
                var code = RunBenchmarkQuiet(dir, out var output);
                AssertTrue(code == expectedExit, $"{label}: expected exit {expectedExit}, got {code}\n{output}");
                AssertTrue(output.Contains(expectedGate, StringComparison.Ordinal), $"{label}: missing {expectedGate}\n{output}");
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        var (validLines, exports) = S22BuildValidTraversal("2.0.1-s22", assertInvariants: false);
        CheckCase("s22-valid", validLines, exports, 0, "acceptance.strict_one_way_scroll=pass");

        // (a) Same 2-row log stamped 1.0.54 or 2.0.1-m3 MUST be rejected.
        CheckCase("stamp-1.0.54", validLines.Select(l => l.Replace("candidate=2.0.1-s22", "candidate=1.0.54", StringComparison.Ordinal)).ToList(),
            exports, 1, "acceptance.strict_one_way_scroll=fail");
        CheckCase("stamp-2.0.1-m3", validLines.Select(l => l.Replace("candidate=2.0.1-s22", "candidate=2.0.1-m3", StringComparison.Ordinal)).ToList(),
            exports, 1, "acceptance.strict_one_way_scroll=fail");

        // (b) 2.0.1-s22 missing 1 OVERLAP_SCROLL_TWO_ROW_COVERAGE_ACCEPTED MUST be rejected.
        var missingCoverage = new List<string>(validLines);
        var covIdx = missingCoverage.FindIndex(l => l.Contains("OVERLAP_SCROLL_TWO_ROW_COVERAGE_ACCEPTED:", StringComparison.Ordinal));
        AssertTrue(covIdx >= 0, "expected coverage event to mutate");
        missingCoverage.RemoveAt(covIdx);
        CheckCase("missing-coverage", missingCoverage, exports, 1, "acceptance.strict_one_way_scroll=fail");

        // (c) 2.0.1-s22 with source=fallback on 1 2-row WHEEL_ANCHOR_DECISION MUST be rejected.
        var fallbackSource = new List<string>(validLines);
        var decIdx = fallbackSource.FindIndex(l => l.Contains("WHEEL_ANCHOR_DECISION:", StringComparison.Ordinal) && l.Contains("rowsAdvanced=2", StringComparison.Ordinal));
        AssertTrue(decIdx >= 0, "expected 2-row decision event to mutate");
        fallbackSource[decIdx] = fallbackSource[decIdx].Replace("source=anchor", "source=fallback", StringComparison.Ordinal);
        CheckCase("fallback-source", fallbackSource, exports, 1, "acceptance.strict_one_way_scroll=fail");

        // (d) 2.0.1-s22 with rowsAdvanced=3 on 1 jump MUST be rejected.
        var threeRows = new List<string>(validLines);
        var doneIdx = threeRows.FindIndex(l => l.Contains("ROW_SCROLL_DONE:", StringComparison.Ordinal) && l.Contains("rowsAdvanced=2", StringComparison.Ordinal));
        AssertTrue(doneIdx >= 0, "expected 2-row done event to mutate");
        threeRows[doneIdx] = threeRows[doneIdx].Replace("rowsAdvanced=2", "rowsAdvanced=3", StringComparison.Ordinal);
        CheckCase("rows-advanced-3", threeRows, exports, 1, "acceptance.strict_one_way_scroll=fail");

        // (e) Positive interleaving: concurrent OCR target/position events (from already-scanned row 8)
        // plus VIEWPORT_RECHECK and LIST_STABLE_RECOVERY inside the 2-row quartet MUST still pass.
        var interleaved = new List<string>(validLines);
        var firstTwoCovIdx = interleaved.FindIndex(l => l.Contains("OVERLAP_SCROLL_TWO_ROW_COVERAGE_ACCEPTED:", StringComparison.Ordinal));
        AssertTrue(firstTwoCovIdx >= 0, "expected coverage event for interleaving test");
        var firstTwoDoneIdx = interleaved.FindLastIndex(firstTwoCovIdx - 1, l => l.Contains("ROW_SCROLL_DONE:", StringComparison.Ordinal));
        var firstTwoAccIdx = interleaved.FindIndex(firstTwoCovIdx + 1, l => l.Contains("OVERLAP_SCROLL_ACCEPTED:", StringComparison.Ordinal));
        AssertTrue(firstTwoDoneIdx >= 0 && firstTwoAccIdx > firstTwoCovIdx, "expected intact quartet indices");
        var prevTargetIdx = interleaved.FindLastIndex(firstTwoDoneIdx - 1, l => l.Contains("ITEM_TARGET_VERIFICATION:", StringComparison.Ordinal));
        var prevPosIdx = interleaved.FindIndex(prevTargetIdx + 1, l => l.Contains("ITEM_POSITION_VERIFIED:", StringComparison.Ordinal));
        AssertTrue(prevTargetIdx >= 0 && prevPosIdx == prevTargetIdx + 1, "expected preceding target/pos pair");
        var targetLine = interleaved[prevTargetIdx];
        var posLine = interleaved[prevPosIdx];
        interleaved.Insert(firstTwoAccIdx, "[2026-12-25T18:50:15.5000000Z] EVENT #9997 VIEWPORT_RECHECK: generation=1, expected=(1,9)");
        interleaved.Insert(firstTwoCovIdx, posLine);
        interleaved.Insert(firstTwoCovIdx, targetLine);
        interleaved.Insert(firstTwoDoneIdx, "[2026-12-25T18:50:15.4000000Z] EVENT #9996 LIST_STABLE_RECOVERY: action=neutral_resample");
        interleaved.RemoveRange(prevTargetIdx, 2);
        CheckCase("interleaved-valid", interleaved, exports, 0, "current.verified_two_row_scroll_count=4");
        CheckCase("interleaved-valid-pass", interleaved, exports, 0, "acceptance.strict_one_way_scroll=pass");

        // (f) Negative interleaving: ROW_SCROLL_START inside the quartet MUST break the state machine and fail.
        var brokenByStart = new List<string>(validLines);
        brokenByStart.Insert(firstTwoCovIdx, "[2026-12-25T18:50:15.4500000Z] EVENT #9998 ROW_SCROLL_START: direction=down, fromTop=6, toTop=7");
        CheckCase("interleaved-row-scroll-start", brokenByStart, exports, 1, "acceptance.strict_one_way_scroll=fail");

        // (g) Negative interleaving: WHEEL_ANCHOR_FALLBACK inside the quartet MUST break the state machine and fail.
        var brokenByFallback = new List<string>(validLines);
        brokenByFallback.Insert(firstTwoCovIdx, "[2026-12-25T18:50:15.4500000Z] EVENT #9999 WHEEL_ANCHOR_FALLBACK: fromTop=6, reason=release_anchor_unavailable");
        CheckCase("interleaved-anchor-fallback", brokenByFallback, exports, 1, "acceptance.strict_one_way_scroll=fail");

        return Task.CompletedTask;
    }

    private static Task S22TestOvershootCounterexamplesAsync()
    {
        var base3 = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 3, 9, 100, 92, [], 0);
        var base2 = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 2, 9, 100, 92, [], 0);
        var cur1 = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 1, 9, 100, 92, [], 0);
        var curNone = new SelectionAnchorObservation(SelectionAnchorVerdict.None, null, null, 0, 0, [], 0);
        var twoStrong = new RowAdvanceEvidence(RowAdvanceDecision.TwoRows, 2, 0, 80, 80, true, 90, 80, 0, 50, "anchor_2_rows_confirmed");

        RowVisualSignature[] before = [S22MakeRowSignature(10), S22MakeRowSignature(11), S22MakeRowSignature(12), S22MakeRowSignature(13)];
        RowVisualSignature[] validAfter = [S22MakeRowSignature(12), S22MakeRowSignature(13), S22MakeRowSignature(14), S22MakeRowSignature(15)];
        RowVisualSignature[] mismatchAfter0 = [S22MakeRowSignature(99), S22MakeRowSignature(13), S22MakeRowSignature(14), S22MakeRowSignature(15)];
        RowVisualSignature[] mismatchAfter1 = [S22MakeRowSignature(12), S22MakeRowSignature(99), S22MakeRowSignature(14), S22MakeRowSignature(15)];

        bool RunTwo(
            SelectionAnchorObservation b,
            SelectionAnchorObservation c,
            RowVisualSignature[] aft,
            int delta,
            double pitch,
            bool conflictFirst = false,
            bool conflictSecond = false)
        {
            var o = new OvershootRecovery();
            var r1 = o.Observe(b, c, twoStrong, before, aft, stable: true, thumbFresh: true, delta: delta, pixelsPerRow: pitch, conflict: conflictFirst);
            var r2 = o.Observe(b, c, twoStrong, before, aft, stable: true, thumbFresh: true, delta: delta, pixelsPerRow: pitch, conflict: conflictSecond);
            return r1 || r2;
        }

        // Control: valid 2-row recovery passes on 2nd frame.
        AssertTrue(RunTwo(base3, cur1, validAfter, delta: 12, pitch: 6.0), "valid 2-row control must pass");

        // 1. 3-row overshoot (anchor gone / Unique=false)
        AssertTrue(!RunTwo(base3, curNone, validAfter, delta: 12, pitch: 6.0), "anchor Unique=false must reject");
        // 2. 3-row overshoot (delta=18, pitch=6 -> ratio 3.0)
        AssertTrue(!RunTwo(base3, cur1, validAfter, delta: 18, pitch: 6.0), "delta=18/pitch=6 (ratio 3.0) must reject");
        // 3. Mismatched before[2]/after[0] and before[3]/after[1]
        AssertTrue(!RunTwo(base3, cur1, mismatchAfter0, delta: 12, pitch: 6.0), "mismatched before[2]/after[0] must reject");
        AssertTrue(!RunTwo(base3, cur1, mismatchAfter1, delta: 12, pitch: 6.0), "mismatched before[3]/after[1] must reject");
        // 4. delta=6, pitch=6 (ratio 1.0)
        AssertTrue(!RunTwo(base3, cur1, validAfter, delta: 6, pitch: 6.0), "delta=6/pitch=6 (ratio 1.0) must reject");
        // 5. baselineRow=2
        AssertTrue(!RunTwo(base2, cur1, validAfter, delta: 12, pitch: 6.0), "baselineRow=2 must reject");
        // 6. releaseConflictSeen=true (first or second frame poisons recovery permanently)
        AssertTrue(!RunTwo(base3, cur1, validAfter, delta: 12, pitch: 6.0, conflictFirst: true, conflictSecond: false),
            "prior conflict must permanently reject");
        AssertTrue(!RunTwo(base3, cur1, validAfter, delta: 12, pitch: 6.0, conflictFirst: false, conflictSecond: true),
            "second-frame conflict must reject");

        return Task.CompletedTask;
    }

    private static Task S22TestFractionalPitchAndTwoRowOvershootAsync()
    {
        var base3 = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 3, 9, 100, 92, [], 0);
        var cur1 = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 1, 9, 100, 92, [], 0);
        var twoStrong = new RowAdvanceEvidence(RowAdvanceDecision.TwoRows, 2, 0, 80, 80, true, 90, 80, 0, 50, "anchor_2_rows_confirmed");
        RowVisualSignature[] before = [S22MakeRowSignature(10), S22MakeRowSignature(11), S22MakeRowSignature(12), S22MakeRowSignature(13)];
        RowVisualSignature[] after = [S22MakeRowSignature(12), S22MakeRowSignature(13), S22MakeRowSignature(14), S22MakeRowSignature(15)];

        bool RunTwo(int delta, double pitch)
        {
            var o = new OvershootRecovery();
            var r1 = o.Observe(base3, cur1, twoStrong, before, after, stable: true, thumbFresh: true, delta: delta, pixelsPerRow: pitch, conflict: false);
            var r2 = o.Observe(base3, cur1, twoStrong, before, after, stable: true, thumbFresh: true, delta: delta, pixelsPerRow: pitch, conflict: false);
            return !r1 && r2;
        }

        // Exact S42-live-full pure 1-row sequence -> last 9 are [5,6,6,6,5,5,6,5,5], mean = 49/9 ≈ 5.444444.
        var s42 = new ScrollRecovery();
        s42.SettleBudget(1);
        foreach (var delta in new[] { 4, 6, 5, 6, 6, 6, 5, 5, 6, 5, 5 })
            s42.RecordPitch(1, delta);
        var s42Pitch = s42.ObservedPitch(1);
        AssertTrue(s42Pitch > 5.4 && s42Pitch < 5.5, $"expected S42 pitch in (5.4, 5.5), got {s42Pitch}");
        AssertEqual(Math.Round(49d / 9d, 6), Math.Round(s42Pitch, 6));
        AssertTrue(RunTwo(12, s42Pitch), "delta=12 must be accepted at S42 fractional pitch");
        AssertTrue(RunTwo(11, s42Pitch), "delta=11 must be accepted at S42 fractional pitch");
        AssertTrue(!RunTwo(6, s42Pitch), "delta=6 (1-row) must be rejected");
        AssertTrue(!RunTwo(17, s42Pitch), "delta=17 (3-row) must be rejected");

        // Mixed verified 1-row + 2-row sequence -> mean = 50.5/9 ≈ 5.611111.
        var mixed = new ScrollRecovery();
        mixed.SettleBudget(1);
        mixed.RecordPitch(1, 11, 2);
        mixed.RecordPitch(1, 12, 2);
        mixed.RecordPitch(1, 5, 1);
        mixed.RecordPitch(1, 11, 2);
        mixed.RecordPitch(1, 12, 2);
        mixed.RecordPitch(1, 6, 1);
        mixed.RecordPitch(1, 11, 2);
        mixed.RecordPitch(1, 12, 2);
        mixed.RecordPitch(1, 5, 1);
        var mixedPitch = mixed.ObservedPitch(1);
        AssertEqual(Math.Round(50.5d / 9d, 6), Math.Round(mixedPitch, 6));
        AssertTrue(RunTwo(11, mixedPitch), "delta=11 must be accepted at mixed pitch");
        AssertTrue(RunTwo(12, mixedPitch), "delta=12 must be accepted at mixed pitch");
        AssertTrue(!RunTwo(6, mixedPitch), "delta=6 (1-row) must be rejected at mixed pitch");
        AssertTrue(!RunTwo(17, mixedPitch), "delta=17 (3-row) must be rejected at mixed pitch");

        // Counterexamples: invalid args, wrong generation, incoherent samples, 2-row outlier.
        var guard = new ScrollRecovery();
        guard.SettleBudget(1);
        guard.RecordPitch(1, 11, 2);
        guard.RecordPitch(1, 12, 2);
        guard.RecordPitch(1, 5, 1);
        guard.RecordPitch(1, 11, 2);
        guard.RecordPitch(1, 12, 2);
        AssertEqual(5.6d, Math.Round(guard.ObservedPitch(1), 6));
        guard.RecordPitch(1, 12, 0);
        guard.RecordPitch(1, 12, -2);
        guard.RecordPitch(1, 0, 1);
        guard.RecordPitch(1, -6, 2);
        guard.RecordPitch(2, 18, 1);
        AssertEqual(5.6d, Math.Round(guard.ObservedPitch(1), 6));
        guard.RecordPitch(1, 40, 2); // outlier 20.0 px/row must be ignored as non-inlier
        AssertEqual(5.6d, Math.Round(guard.ObservedPitch(1), 6));

        var noisy = new ScrollRecovery();
        noisy.SettleBudget(1);
        foreach (var delta in new[] { 5, 5, 5, 20, 20 })
            noisy.RecordPitch(1, delta);
        AssertEqual(0d, noisy.ObservedPitch(1));

        return Task.CompletedTask;
    }

    private static RowVisualSignature S22MakeRowSignature(int rowId)
    {
        var count = RowVisualSignatureExtractor.Columns * RowVisualSignatureExtractor.Rows;
        var data = new short[count];
        var hash = 14695981039346656037UL ^ (ulong)rowId;
        for (var i = 0; i < count; i++)
        {
            var value = ((rowId * 73) + (i * 31)) % 201 - 100;
            data[i] = (short)value;
            hash = (hash ^ (ulong)(byte)value) * 1099511628211UL;
        }
        return new RowVisualSignature(hash, data);
    }
}
