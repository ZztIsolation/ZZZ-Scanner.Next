using System.Text.Json;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static class NavigationDecisionReplay202
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private static NavigationObservation202 Sample(
        long sequence,
        NavigationCandidate202 candidate,
        int time = 0,
        int generation = 1,
        bool fresh = true,
        bool stable = true,
        int movement = 30,
        bool focused = true,
        bool cancelled = false,
        string reason = "") => new(
            sequence, generation, time, candidate, fresh, stable, true, true,
            movement, focused, cancelled, reason);

    private static void Expect(
        IReadOnlyList<NavigationObservation202> observations,
        NavigationAction202 action,
        int rows,
        string reasonPart,
        int maxSamples = NavigationRecovery202.DefaultMaxSamples,
        int maxElapsedMs = NavigationRecovery202.DefaultMaxElapsedMs)
    {
        var stream = new NavigationRecovery202(maxSamples, maxElapsedMs);
        NavigationDecision202 result = default;
        foreach (var sample in observations) result = stream.Observe(sample);
        Check(result.Action == action, $"expected {action}, got {result.Action}: {result.Reason}");
        Check(result.Rows == rows, $"expected rows={rows}, got {result.Rows}: {result.Reason}");
        Check(result.Reason.Contains(reasonPart, StringComparison.Ordinal),
            $"expected reason containing {reasonPart}, got {result.Reason}");
    }

    private static void TestPositiveOneRow()
    {
        var observations = new[]
        {
            Sample(1, NavigationCandidate202.OneRow, movement: 31),
            Sample(2, NavigationCandidate202.OneRow, time: 80, movement: 30)
        };
        var stream = new NavigationRecovery202();
        Check(stream.Observe(observations[0]).Action == NavigationAction202.Observe, "first positive");
        Check(stream.Observe(observations[1]).Action == NavigationAction202.Commit, "consecutive positives");
        Expect([observations[0], observations[1] with { TimeMs = 0 }],
            NavigationAction202.Freeze, 0, "stale");
        var pause = observations[1] with { Stable = false };
        Expect([observations[0], pause, observations[1] with {Sequence=3, TimeMs=100}],
            NavigationAction202.Observe, 0, "waiting");
        Expect(observations, NavigationAction202.Commit, 1, "one_row");
    }

    private static void TestPositiveTwoRows()
    {
        var twoRows = new[]
        {
            Sample(1, NavigationCandidate202.TwoRows, movement: 70),
            Sample(2, NavigationCandidate202.TwoRows, time: 80, movement: 71)
        };
        Expect(twoRows, NavigationAction202.Commit, 2, "two_rows");
    }

    private static void TestUnsafeCasesFreeze()
    {
        var rebound = new[] { Sample(1, NavigationCandidate202.Rebound, reason: "rebounded_to_origin") };
        Expect(rebound, NavigationAction202.Freeze, 0, "rebounded");

        var layoutConflict = new[]
        {
            Sample(1, NavigationCandidate202.OneRow, movement: 30),
            Sample(2, NavigationCandidate202.OneRow, time: 50, movement: 30) with { LayoutConsistent = false }
        };
        Expect(layoutConflict, NavigationAction202.Freeze, 0, "layout");
        Expect([layoutConflict[0] with { AnchorConsistent = false },
            Sample(2, NavigationCandidate202.OneRow, time: 50)], NavigationAction202.Freeze, 0, "anchor");
        Expect([Sample(1, NavigationCandidate202.Conflict)], NavigationAction202.Freeze, 0, "conflict");
    }

    private static void TestFreshnessAndGenerationGuards()
    {
        var stale = new[]
        {
            Sample(1, NavigationCandidate202.OneRow, movement: 30),
            Sample(1, NavigationCandidate202.OneRow, time: 20, movement: 30)
        };
        Expect(stale, NavigationAction202.Freeze, 0, "stale");
        Expect([Sample(1, NavigationCandidate202.OneRow, fresh: false)], NavigationAction202.Freeze, 0, "stale");

        var generation = new[]
        {
            Sample(1, NavigationCandidate202.OneRow, movement: 30),
            Sample(2, NavigationCandidate202.OneRow, time: 20, generation: 2, movement: 30)
        };
        Expect(generation, NavigationAction202.Freeze, 0, "generation");

        var cancelled = new[] { Sample(1, NavigationCandidate202.Unknown, cancelled: true) };
        Expect(cancelled, NavigationAction202.Freeze, 0, "cancelled");

        var lostFocus = new[] { Sample(1, NavigationCandidate202.Unknown, focused: false) };
        Expect(lostFocus, NavigationAction202.Freeze, 0, "focus");
    }

    private static void TestNoMoveStopsWithoutInput()
    {
        var recovery = new NavigationRecovery202();
        var first = recovery.Observe(Sample(1, NavigationCandidate202.NoMove, movement: 0));
        Check(first.Action == NavigationAction202.Observe, "first no-move must collect a second sample");
        var stop = recovery.Observe(Sample(2, NavigationCandidate202.NoMove, time: 80, movement: 0));
        Check(stop.Action == NavigationAction202.Stop && stop.Rows == 0, "confirmed no movement");
        Check(recovery.Observe(Sample(3, NavigationCandidate202.OneRow, time: 160)) == stop, "terminal changed");
        Expect([Sample(1, NavigationCandidate202.NoMove, movement: RowAdvanceEvaluator.MovementTolerance + 1)],
            NavigationAction202.Freeze, 0, "unrecognized");
    }

    private static void TestRecoveryBudget()
    {
        var recovery = new NavigationRecovery202(maxSamples: 4, maxElapsedMs: 500);
        for (var i = 1; i <= 4; i++)
        {
            var result = recovery.Observe(Sample(i, NavigationCandidate202.Partial, (i - 1) * 40,
                movement: 15, reason: "half_row_alignment"));
            Check(result.Action == (i == 4 ? NavigationAction202.Freeze : NavigationAction202.Observe),
                "bounded partial recovery");
        }
        Expect([Sample(1, NavigationCandidate202.OneRow), Sample(2, NavigationCandidate202.OneRow, time: 900)],
            NavigationAction202.Commit, 1, "one_row", maxSamples: 2);

        var timeBudget = new[]
        {
            Sample(1, NavigationCandidate202.Unknown, time: 0),
            Sample(2, NavigationCandidate202.Unknown, time: 901)
        };
        Expect(timeBudget, NavigationAction202.Freeze, 0, "time_budget");
    }

    private static void TestMixedEvidenceDoesNotVoteByMajority()
    {
        var observations = new[]
        {
            Sample(1, NavigationCandidate202.OneRow, movement: 30),
            Sample(2, NavigationCandidate202.Unknown, time: 50, movement: 30),
            Sample(3, NavigationCandidate202.OneRow, time: 100, movement: 30),
            Sample(4, NavigationCandidate202.OneRow, time: 150, movement: 30)
        };
        Expect(observations, NavigationAction202.Commit, 1, "one_row");

        var conflicting = new[]
        {
            Sample(1, NavigationCandidate202.OneRow, movement: 30),
            Sample(2, NavigationCandidate202.Unknown, time: 50),
            Sample(3, NavigationCandidate202.TwoRows, time: 100, movement: 60),
            Sample(4, NavigationCandidate202.TwoRows, time: 150, movement: 60)
        };
        Expect(conflicting, NavigationAction202.Freeze, 0, "conflicting_positive");
    }

    internal static int Run(string output)
    {
        if (Directory.Exists(output)) throw new IOException("Choose a fresh output directory");
        Directory.CreateDirectory(output);
        TestPositiveOneRow();
        TestPositiveTwoRows();
        TestUnsafeCasesFreeze();
        TestFreshnessAndGenerationGuards();
        TestNoMoveStopsWithoutInput();
        TestRecoveryBudget();
        TestMixedEvidenceDoesNotVoteByMajority();
        var report = new
        {
            Candidate = "2.0.2-c3-offline",
            ProductionInput = false,
            Cases = 7,
            RequiredProperties = new[] { "freshness", "generation", "bounded_observation", "rebound_freeze", "two_consecutive_confirmations" },
            Result = "PASS"
        };
        File.WriteAllText(Path.Combine(output, "navigation-202.c3-decision.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("PASS C3 offline decisions and bounded recovery");
        return 0;
    }
}
