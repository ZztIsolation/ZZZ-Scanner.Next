using System.Text.Json;
using ZZZScannerNext.Scanning;
using ZZZScannerNext.WebSocket;

namespace ZZZScannerNext.RegressionTests;

// Offline contract replay. The device owns the physical cards and origin. The scanner
// sees row evidence and occupancy, never the physical ordinal used as the oracle.
internal static class NavigationCoverageReplay202
{
#if SCANNER_202_TRIAL
    private const bool AllowRemoval = false;
#else
    private const bool AllowRemoval = true;
#endif
    private const int Columns = 9;
    private const int TrackEnd = 862;
    private static readonly int GuardRows =
        (new WarehousePreflightPolicy().MaximumInventoryCapacity + Columns - 1) / Columns + 1;
    private static readonly SelectionAnchorObservation Anchor =
        new(SelectionAnchorVerdict.Unique, 3, Columns, 100, 0, [], 0);

    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidDataException(detail);
    }

    internal static void Run()
    {
        foreach (var size in new[] { 1, 2, 8, 9, 10, 26, 27, 28, 35, 36, 37, 44, 45, 46,
                     711, 986, 990, 1016, 1533, 2000, 2500, 3000 })
        {
            Traverse(size, mixed: false);
            if (size > 36) Traverse(size, mixed: true);
        }
        CheckHoles();
        CheckEndpoints();
        CheckAuthorization();
    }

    private static void Traverse(int size, bool mixed)
    {
        var warehouse = Enumerable.Range(1, size).Chunk(Columns).ToArray();
        var origin = 0;
        var top = 1;
        var scanned = new HashSet<int>();
        var positions = new VerifiedInventoryTraversal(Columns);
        var recovery = new ScrollRecovery();
        recovery.SettleBudget(0);
        var counters = new ScanController.Counters();
        var inventory = counters.Inventory = new InventoryCountState(mixed ? size : null, mixed ? size : null);
        int stableSteps = 0;
        var guard = new DuplicateGuard(1);
        var single = size <= 36;
        var sawShortStep = false;
        var sawDouble = false;
        var sawOvershoot = false;
        string Context() => $"size={size}, mixed={mixed}, physicalTop={origin + 1}, logicalTop={top}";

        // Upstream origin and short-page checks are assumed successful in this replay.
        if (single)
            Check(inventory.ConfirmSingle(Prefix(size, 36), false, 36, true, true), Context());

        while (true)
        {
            // Until the end is verified, use the controller's guard range even for a known header.
            var totalRows = inventory.Confirmed is int total ? (total + Columns - 1) / Columns : GuardRows;
            var maxTop = Math.Max(1, totalRows - 3);
            foreach (var row in ScanController.BuildOverlapScanCandidates(top, maxTop, totalRows, 4, scanned))
            {
                Check(row.VisualRow is >= 1 and <= 4 && (row.VisualRow != 1 || origin == 0)
                    && (row.VisualRow != 4 || inventory.Confirmed.HasValue), $"unsafe row {row} {Context()}");
                var cards = warehouse[origin + row.VisualRow - 1];
                var columns = row.LogicalRow == totalRows ? inventory.Confirmed!.Value - (totalRows - 1) * Columns : Columns;
                Check(cards.Length == columns, $"wrong occupied width {Context()}");
                for (var col = 1; col <= columns; col++)
                {
                    var ordinal = cards[col - 1];
                    var position = positions.Capture(row.LogicalRow, row.VisualRow, col);
                    Check(ordinal == counters.Visited + 1 && position == new VerifiedInventoryPosition(
                        (ordinal - 1) / Columns + 1, col), $"unexpected physical card {ordinal} {Context()}");
                    Check(counters.VisitedPositions.Add((row.LogicalRow, col)), $"duplicate {ordinal} {Context()}");
                    counters.Visited++;
                    if (mixed && ordinal % 7 == 0)
                    {
                        counters.Filtered++;
                        continue;
                    }
                    // Every card has the same attributes, including both sides of a handoff.
                    var item = new DriveDiscExport { Index = counters.ReserveIndex(default), Name = "same", Slot = 1 };
                    Check(guard.Observe(item, TargetVerificationKind.IdenticalNeighborRoundTrip, out _, position),
                        $"distinct card discarded {ordinal} {Context()}");
                    counters.Completed++;
                }
                Check(scanned.Add(row.LogicalRow), $"row repeated {Context()}");
            }

            if (inventory.Confirmed.HasValue) break;
            Check(counters.Visited == (origin + 3) * Columns, $"unsafe prefix {Context()}");
            var remaining = warehouse.Length - 4 - origin;
            var end = TrackEnd - 2 * remaining;
            var thumb = new ScanController.ScrollbarThumbProbe(true, end - 12, end, 100, end - 6);
            var atEnd = ObservedInventory.AtTrackEnd(thumb.Found, thumb.StartY, thumb.EndY, TrackEnd);
            if (atEnd)
            {
                Check(ObservedInventory.ConfirmEnd(atEnd, 0, 3, 3, 3, false), $"true end missed {Context()}");
                var tail = Prefix(warehouse[origin + 3].Length, Columns);
                Check(inventory.ConfirmTail(scanned, top, Columns, counters.Visited, tail), $"tail rejected {Context()}");
                continue;
            }

            var allowed = ScanController.CanRecoverOverlap(scanned, top, maxTop, totalRows);
            var pitch = recovery.ObservedPitch(0);
            var requested = FixedTwoRowScrollPolicy.CanRequestGridPair(allowed, top != 9, atEnd,
                ScanPace.Normal, top, inventory.Estimate, stableSteps, Anchor.Row);
            var detents = FixedTwoRowScrollPolicy.DetentsForTick(requested, 1);
            // First double coalesces. At top 9 a single input moves two rows.
            var actual = mixed && top == 9 ? 2 : top == 6 ? 1 : detents;
            Check(actual <= remaining && (actual == 1 || allowed), $"unreachable advance {Context()}");
            sawShortStep |= detents == 2 && actual == 1;
            sawDouble |= detents == 2 && actual == 2;
            sawOvershoot |= detents == 1 && actual == 2;
            var before = Signatures(warehouse, origin);
            origin += actual;
            var after = Signatures(warehouse, origin);
            var selected = Anchor with { Row = 3 - actual };
            var observed = ObserveShift(before, after, selected, pitch, 2 * actual);
            Check(observed == actual, $"shift mismatch {Context()}");
            stableSteps = requested == (observed == 2) ? stableSteps + 1 : 0;
            if (observed == 2) positions.RecoverTwoRows(top);
            else positions.Advance(top, observed, true);
            top += observed;
            recovery.RecordPitch(0, actual * 2, observed);
        }

        Check(!mixed || size < 711 || sawShortStep && sawDouble && sawOvershoot, $"missing mixed steps {Context()}");
        Check(positions.Trusted && counters.Visited == size && scanned.Count == warehouse.Length
            && inventory.Covers(counters.VisitedPositions, Columns) && counters.CoversCount(inventory.Confirmed),
            $"incomplete traversal {Context()}");
        Check(Eligible(counters) == AllowRemoval, $"lost full coverage {Context()}");
        Check(!guard.Observe(new DriveDiscExport { Index = counters.Queued + 1, Name = "same", Slot = 1 },
            TargetVerificationKind.IdenticalNeighborRoundTrip, out _, new VerifiedInventoryPosition(1, 1)),
            $"replayed physical cell {Context()}");
    }

    private static RowVisualSignature[] Signatures(int[][] warehouse, int origin) =>
        warehouse.Skip(origin).Take(4).Select(row =>
        {
            short value = (short)((row[0] - 1) / Columns % 3 * 80);
            return new RowVisualSignature((ulong)value, [value, value]);
        }).ToArray();

    private static int ObserveShift(RowVisualSignature[] before, RowVisualSignature[] after,
        SelectionAnchorObservation selected, double pitch, int travel)
    {
        int Score(int shift) => RowVisualSignatureExtractor.Distance(before[shift], after[0]);
        var evidence = SelectionAnchorAdvancePolicy.Reconcile(
            RowAdvanceEvaluator.Evaluate(Score(0), Score(1), Score(2), Score(0)), selected, 3);
        var shift = evidence.AcceptedRows ?? throw new InvalidDataException(evidence.Reason);
        if (shift == 2)
        {
            var recovery = new OvershootRecovery();
            bool Sample() => recovery.Observe(Anchor, selected, evidence, before, after, true, true, travel, pitch, false);
            Check(!Sample() && Sample(), "double advance requires two settled observations");
        }
        var handoff = new ViewportHandoff(after, new SelectionGridCell(3 - shift, Columns));
        Check(handoff.Accept(after, selected, 0), "stable handoff rejected");
        return shift;
    }

    private static int? Prefix(int count, int capacity) =>
        ObservedInventory.CountPrefix(Enumerable.Range(0, capacity).Select(i => i < count).ToArray());

    private static void CheckHoles()
    {
        foreach (var top in new[] { 1, 6, 77, 168, 330 })
        {
            // Exercise VerifyOverlapGapCoverage through the public recovery decision.
            for (var mask = 0; mask < 8; mask++)
            {
                var scanned = Enumerable.Range(1, top - 1).ToHashSet();
                for (var i = 0; i < 3; i++)
                    if ((mask & (1 << i)) != 0) scanned.Add(top + i);
                foreach (var remaining in new[] { 0, 1, 2, 3 })
                    Check(ScanController.CanRecoverOverlap(scanned, top, top + remaining, top + remaining + 3)
                        == (mask == 7 && remaining >= 2), $"gap policy top={top}, mask={mask}, remaining={remaining}");
            }

            var partial = Enumerable.Range(1, top + 1).ToHashSet();
            var resume = ScanController.BuildOverlapScanCandidates(top + 1, GuardRows - 3, GuardRows, 4, partial).First();
            Check(resume.LogicalRow == top + 2 && resume.VisualRow == 2, $"lost deferred row at {top}");
            var prefix = Enumerable.Range(1, top + 2).ToHashSet();
            foreach (var pendingColumn in new[] { 1, 5, 9 })
            {
                var visited = partial.Count * Columns + pendingColumn - 1;
                var unverified = new InventoryCountState(null, null);
                Check(!unverified.ConfirmTail(prefix, top, Columns, visited, 9),
                    $"partial row counted as complete at {top + 2}/{pendingColumn}");
            }
            prefix.Remove(top);
            prefix.Add(top + 3);
            var inventory = new InventoryCountState(null, null);
            Check(!inventory.ConfirmTail(prefix, top, Columns, prefix.Count * Columns, 9),
                $"same count concealed a row hole at {top}");
        }
    }

    private static void CheckEndpoints()
    {
        foreach (var gap in new[] { 0, 1, 2 })
        {
            var top = TopAnchorPolicy.AtTrackStart(new(true, 120 + gap, 132 + gap, 100, 126 + gap), 120);
            Check(TopAnchorPolicy.IsNoMovementAtTop(2, 0, 3, top) == (gap == 0), $"top gap {gap}");
            var bottom = ObservedInventory.AtTrackEnd(true, TrackEnd - 12 - gap, TrackEnd - gap, TrackEnd);
            Check(ObservedInventory.ConfirmEnd(bottom, 0, 3, 3, 3, false) == (gap == 0), $"bottom gap {gap}");
        }
        foreach (var shift in new int?[] { null, 1, 2 })
            Check(!ObservedInventory.ConfirmEnd(true, shift, 3, 3, 3, false), $"false bottom with shift {shift}");
        Check(!ObservedInventory.ConfirmEnd(true, 0, 3, 3, 3, true), "conflicting release");

        // At the penultimate viewport even a full fourth row must wait for a real shift.
        // A swallowed wheel with identical observations remains outside this contract.
        foreach (var realCount in new[] { 37, 45, 5400 })
        {
            var prefixRows = (realCount - 1) / Columns;
            var top = prefixRows - 3;
            var scanned = Enumerable.Range(1, prefixRows - 1).ToHashSet();
            var inventory = new InventoryCountState(realCount, realCount);
            if (top == 1)
                Check(!inventory.ConfirmSingle(36, false, 36, true), $"false single page {realCount}");
            Check(!ScanController.BuildOverlapScanCandidates(top, GuardRows - 3, GuardRows, 4, scanned).Any(),
                $"premature last row {realCount}");
            var next = ScanController.BuildOverlapScanCandidates(top + 1, GuardRows - 3, GuardRows, 4, scanned).Single();
            Check(next.VisualRow == 3 && next.LogicalRow == prefixRows, $"wrong post-shift row {realCount}");
            scanned.Add(next.LogicalRow);
            var prefixCount = prefixRows * Columns;
            Check(inventory.ConfirmTail(scanned, top + 1, Columns, prefixCount, realCount - prefixCount)
                && inventory.Confirmed == realCount, $"wrong physical count {realCount}");
            var incomplete = new ScanController.Counters { Inventory = inventory,
                Visited = prefixCount, Queued = prefixCount, Completed = prefixCount };
            for (var i = 0; i < prefixCount; i++) incomplete.VisitedPositions.Add((i / Columns + 1, i % Columns + 1));
            Check(!Eligible(incomplete), $"truncated inventory {realCount} to {prefixCount}");
        }
        for (var hole = 0; hole < Columns - 1; hole++)
        {
            var occupancy = Enumerable.Range(0, Columns).Select(i => i != hole).ToArray();
            Check(ObservedInventory.CountPrefix(occupancy) is null, $"tail hole accepted at {hole + 1}");
        }
    }

    private static bool Eligible(ScanController.Counters counters, int limit = 0, int missing = 0)
    {
        var inventory = counters.Inventory;
        var complete = inventory.Covers(counters.VisitedPositions, Columns);
        var outcome = ScanOutcome.Decide(null, false, true, complete, counters.Queued, counters.Completed,
            counters.Failed, limit, coverageVerified: counters.HasVerifiedCoverage);
        var result = new ScanSessionResult
        {
            Outcome = outcome, Visited = counters.Visited, Queued = counters.Queued,
            Completed = counters.Completed, Failed = counters.Failed,
            Items = Enumerable.Range(1, counters.Completed - missing).Select(i => new DriveDiscExport { Index = i }).ToList()
        };
        var payload = JsonSerializer.SerializeToElement(WebSocketHost.CompletionPayload(result, true));
        return payload.GetProperty("eligibleForRemoveMissing").GetBoolean();
    }

    private static void CheckAuthorization()
    {
        var counters = new ScanController.Counters();
        counters.Inventory.ConfirmEmpty();
        Check(!Eligible(counters), "empty inventory granted removal");
        counters.Inventory = new InventoryCountState(37, 37);
        Check(counters.Inventory.ConfirmTail(new HashSet<int> { 1, 2, 3, 4 }, 2, Columns, 36, 1), "37th card");
        counters.Visited = counters.Queued = counters.Completed = 37;
        for (var i = 0; i < 37; i++) counters.VisitedPositions.Add((i / Columns + 1, i % Columns + 1));
        Check(Eligible(counters) == AllowRemoval, "valid complete inventory denied");
        Check(!Eligible(counters, limit: 37) && !Eligible(counters, missing: 1), "limit or missing result authorized");
        counters.VisitedPositions.Remove((5, 1));
        counters.VisitedPositions.Add((5, 2));
        Check(!Eligible(counters), "37th card replaced without changing count");
        counters.VisitedPositions.Remove((5, 2));
        counters.VisitedPositions.Add((5, 1));
        counters.Queued = counters.Completed = 36;
        Check(!Eligible(counters), "unresolved visit granted removal");
        counters.Filtered = 1;
        Check(Eligible(counters) == AllowRemoval, "verified filter lost coverage");
    }
}
