using System.Drawing;
using System.Text.Json;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static Task TestAnchorBaselineClickMappingAsync()
    {
        var cases = new[]
        {
            (new Rectangle(339, 618, 1920, 1080), new Point(1634, 1288), new SelectionGridCell(3, 9)),
            (new Rectangle(11, 22, 1600, 900),
                GameWindow.MapToScreenPoint(new Rectangle(11, 22, 1600, 900), new PointF(80 / 1920f + 9 * 135 / 1920f, 145 / 1080f + 2 * 175 / 1080f), 96),
                new SelectionGridCell(2, 9)),
            (new Rectangle(100, 200, 1280, 720),
                GameWindow.MapToScreenPoint(new Rectangle(100, 200, 1280, 720), new PointF(80 / 1920f + 135 / 1920f, 145 / 1080f + 175 / 1080f), 96),
                new SelectionGridCell(1, 1))
        };
        var offset = new PointF(80 / 1920f, 145 / 1080f);
        var step = new PointF(135 / 1920f, 175 / 1080f);
        foreach (var (client, screen, expected) in cases)
        {
            AssertTrue(SelectionClickMapper.Map(client, offset, step, 4, 9, screen) == expected);
        }

        var nearGap = new Point(339 + (int)Math.Round((80 / 1920.0 + 9.4 * 135 / 1920.0) * 1920), 1288);
        AssertTrue(SelectionClickMapper.Map(
            new Rectangle(339, 618, 1920, 1080), offset, step, 4, 9, nearGap) is null);
        AssertTrue(SelectionClickMapper.Map(
            new Rectangle(339, 618, 1920, 1080), offset, step, 4, 9, new Point(100, 100)) is null);
        return Task.CompletedTask;
    }

    private static Task TestAnchorBaselineClickEpochAsync()
    {
        var click = new LeftClickRecord(new Point(100, 200), WheelEpoch: 4, Sequence: 1, Timestamp: 10);
        AssertTrue(SelectionClickMapper.IsEpochCurrent(click, 4));
        AssertTrue(!SelectionClickMapper.IsEpochCurrent(click, 5));
        return Task.CompletedTask;
    }

    private static Task TestAnchorBaselineGateAsync()
    {
        var expected = new SelectionGridCell(3, 9);
        var selected = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 3, 9, 100, 0, [], 0);
        var wrongRow = selected with { Row = 2 };
        var weak = selected with { Verdict = SelectionAnchorVerdict.Weak, Row = null, Column = null };

        var direct = new SelectionAnchorBaselineGate(expected);
        AssertTrue(!direct.Observe(selected, stableWithPrevious: false));
        AssertTrue(direct.Observe(selected, stableWithPrevious: true));

        var delayed = new SelectionAnchorBaselineGate(expected);
        AssertTrue(!delayed.Observe(wrongRow, stableWithPrevious: false));
        AssertTrue(!delayed.Observe(wrongRow, stableWithPrevious: true));
        AssertTrue(!delayed.Observe(selected, stableWithPrevious: false));
        AssertTrue(delayed.Observe(selected, stableWithPrevious: true));

        var interrupted = new SelectionAnchorBaselineGate(expected);
        AssertTrue(!interrupted.Observe(selected, stableWithPrevious: false));
        AssertTrue(!interrupted.Observe(weak, stableWithPrevious: true));
        AssertTrue(!interrupted.Observe(selected, stableWithPrevious: false));
        AssertTrue(interrupted.Observe(selected, stableWithPrevious: true));

        var wrongColumn = new SelectionAnchorBaselineGate(expected);
        AssertTrue(!wrongColumn.Observe(selected with { Column = 8 }, stableWithPrevious: true));
        AssertTrue(!wrongColumn.Confirmed);
        return Task.CompletedTask;
    }

    private static Task TestAnchorBaselineUserFixtureAsync()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "AnchorBaseline", "user-20261128-1080p-dpi168.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var transaction = document.RootElement.GetProperty("transactions")[1];
        var clickRow = transaction.GetProperty("lastClickBeforeBaseline").GetProperty("visualRow").GetInt32();
        var baselineRow = int.Parse(transaction.GetProperty("baseline").GetProperty("row").GetString()!);
        var samples = transaction.GetProperty("samples");
        var lastSample = samples[samples.GetArrayLength() - 1];
        var observedRow = int.Parse(lastSample.GetProperty("row").GetString()!);
        var scores = lastSample.GetProperty("scores").EnumerateArray().Select(x => x.GetInt32()).ToArray();
        var structure = RowAdvanceEvaluator.Evaluate(scores[0], scores[1], scores[2], lastSample.GetProperty("movedDistance").GetInt32());
        var observed = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, observedRow, 9, 100, 0, [], 0);

        var stale = SelectionAnchorAdvancePolicy.Reconcile(structure, observed, baselineRow);
        AssertEqual(RowAdvanceDecision.Ambiguous, stale.Decision);
        AssertEqual("anchor_grid_movement_conflict", stale.Reason);

        var corrected = SelectionAnchorAdvancePolicy.Reconcile(structure, observed, clickRow);
        AssertEqual(RowAdvanceDecision.OneRow, corrected.Decision);
        AssertEqual("anchor_1_row_confirmed", corrected.Reason);
        AssertEqual(1, clickRow - observedRow);
        return Task.CompletedTask;
    }

    private static Task TestAnchorBaselineBlocksSilentSecondTickAsync()
    {
        var content = RowAdvanceEvaluator.Evaluate(2, 5, 10, 2);
        var staleAnchor = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 2, 9, 100, 0, [], 0);
        var stale = SelectionAnchorAdvancePolicy.Reconcile(content, staleAnchor, baselineRow: 2);
        AssertEqual(RowAdvanceDecision.NoMove, stale.Decision);
        AssertEqual("anchor_no_move_confirmed", stale.Reason);

        var observation = new RowScrollObservation(stale, FrameDistance: 0, AnchorRowsAdvanced: 0);
        AssertTrue(observation.ConfirmedZeroMovement);

        var corrected = SelectionAnchorAdvancePolicy.Reconcile(content, staleAnchor, baselineRow: 3);
        AssertEqual(RowAdvanceDecision.OneRow, corrected.Decision);
        AssertEqual("anchor_1_row_confirmed", corrected.Reason);
        return Task.CompletedTask;
    }

    private static Task TestAnchorBaselineTransactionSimulationAsync()
    {
        var expected = new SelectionGridCell(3, 9);
        var stale = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 2, 9, 100, 0, [], 0);
        var selected = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 3, 9, 100, 0, [], 0);
        var wheelInputs = 0;

        // Reproduce the user's sequence: the first baseline is the previous row.
        var firstAttempt = new SelectionAnchorBaselineGate(expected);
        AssertTrue(!firstAttempt.Observe(stale, stableWithPrevious: false));
        AssertTrue(!firstAttempt.Observe(stale, stableWithPrevious: true));
        AssertEqual(0, wheelInputs);

        // 1.0.52 repairs the baseline by clicking the known cell once, then waits for
        // two matching, stable observations before allowing the wheel input.
        var repairedAttempt = new SelectionAnchorBaselineGate(expected);
        AssertTrue(!repairedAttempt.Observe(selected, stableWithPrevious: false));
        AssertTrue(repairedAttempt.Observe(selected, stableWithPrevious: true));
        if (repairedAttempt.Confirmed)
        {
            wheelInputs++;
        }
        AssertEqual(1, wheelInputs);

        var settledContent = RowAdvanceEvaluator.Evaluate(12, 7, 21, 12);
        var settledAnchor = SelectionAnchorAdvancePolicy.Reconcile(settledContent, stale, baselineRow: expected.Row);
        AssertEqual(RowAdvanceDecision.OneRow, settledAnchor.Decision);
        AssertEqual("anchor_1_row_confirmed", settledAnchor.Reason);

        // If the repair never makes the expected cell visible, the transaction ends
        // without sending a wheel and therefore cannot silently skip a row.
        var failedAttempt = new SelectionAnchorBaselineGate(expected);
        AssertTrue(!failedAttempt.Observe(stale, stableWithPrevious: false));
        AssertTrue(!failedAttempt.Observe(stale, stableWithPrevious: true));
        AssertEqual(1, wheelInputs);
        return Task.CompletedTask;
    }
}
