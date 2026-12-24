using System.Drawing;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Rc31Tests()
    {
        yield return ("RC3.1 pending detail survives threshold crossing", PendingDetail);
        yield return ("RC3.1 panel and text stability", PanelStability);
        yield return ("RC3.1 current stall feedback", CurrentStall);
        yield return ("RC3.1 slow wheel budget", SlowWheelBudget);
        yield return ("RC3.1 confirmed two identical discs", ConfirmedPair);
        foreach (int x in Enumerable.Range(-2, 5))
        foreach (int y in Enumerable.Range(-2, 5))
            yield return ($"RC3.1 unchanged digits shifted {x},{y}", () => ShiftedDigits(x, y));
        foreach (var issue in new[] { "normal", "position", "target", "pair", "broken-pair", "moved", "no-detail",
            "wrong-cell", "same-frame", "generation", "deferred" })
            yield return ("RC3.1 benchmark " + issue, () => WithRc21Dir(dir => EvidenceReport(dir, issue)));
    }

    private static Task ShiftedDigits(int dx, int dy)
    {
        var rectangle = new Rectangle(0, 0, 100, 41);
        using var bitmap = new Bitmap(100, 41);
        using var ink = new SolidBrush(Color.FromArgb(220, 220, 220));
        using var background = new SolidBrush(Color.FromArgb(20, 20, 20));
        void Draw(int x, int y)
        {
            using var g = Graphics.FromImage(bitmap);
            g.Clear(background.Color);
            for (int i = 0; i < 2; i++)
            {
                g.FillRectangle(ink, x + 15 * i, y, 12, 22);
                g.FillRectangle(background, x + 3 + 15 * i, y + 3, 6, 16);
            }
        }
        using var frame = new BitmapCapturedFrame(bitmap, "synthetic");
        for (int start = 30; start <= 71; start++)
        {
            Draw(start, 7);
            var before = PanelChangeEvidence.Read(frame, rectangle);
            Draw(start + dx, 7 + dy);
            var after = PanelChangeEvidence.Read(frame, rectangle);
            if (start == 60 && dx == 1 && dy == 0) AssertTrue(PanelChangeEvidence.Changed(before, after, after));
            AssertTrue(!PanelChangeEvidence.ConfirmedChange(before, after, after, frame, rectangle));
            if (start == 30)
            {
                Draw(60, 7);
                var other = PanelChangeEvidence.Read(frame, rectangle);
                AssertTrue(PanelChangeEvidence.ConfirmedChange(before, other, other, frame, rectangle));
            }
        }
        return Task.CompletedTask;
    }

    private static Task PendingDetail()
    {
        foreach (var seq in new[] { new[] { 8, 9 }, new[] { 7, 9, 7 }, new[] { 8, 8, 9 }, new[] { 9, 8 } })
        {
            bool pending = false;
            foreach (var d in seq)
            {
                var raw = PanelCaptureGate.RequiresNeighborRoundTripForFinalFrame(true, false, false, d, 8);
                pending = PanelChangeEvidence.NeedsReview(pending, raw);
            }
            AssertTrue(pending);
        }
        AssertTrue(!PanelChangeEvidence.NeedsReview(false, false));
        AssertTrue(PanelChangeEvidence.CanContinue(false, null, 12));
        AssertTrue(PanelChangeEvidence.CanContinue(true, 10, 10));
        AssertTrue(!PanelChangeEvidence.CanContinue(true, 12, 10));
        AssertTrue(!PanelChangeEvidence.CanContinue(true, null, 12));
        return Task.CompletedTask;
    }

    private static Task PanelStability()
    {
        AssertEqual(1, ScanController.SelectStableFrames(true, 1, 4));
        AssertEqual(1, ScanController.SelectStableFrames(true, 4, 1));
        AssertEqual(4, ScanController.SelectStableFrames(false, 0, 4));
        return Task.CompletedTask;
    }

    private static Task CurrentStall()
    {
        AssertTrue(!ScanPacingPolicy.IsDelayedAttempt(105, false, false));
        AssertTrue(ScanPacingPolicy.IsDelayedAttempt(110, false, false));
        AssertTrue(!ScanPacingPolicy.IsDelayedAttempt(115, false, true));
        AssertTrue(ScanPacingPolicy.IsDelayedAttempt(120, false, true));
        AssertTrue(ScanPacingPolicy.IsDelayedAttempt(320, true, false));
        var pace = new ScanPacingPolicy();
        pace.Observe(120, null, false, true);
        AssertEqual(1500, pace.TimeoutMs(1200));
        AssertEqual(2500, pace.TimeoutMs(2400));
        return Task.CompletedTask;
    }

    private static async Task SlowWheelBudget()
    {
        foreach (int budget in new[] { 500, 750, 830, 950 })
        {
            long time = 0;
            var partial = new RowAdvanceEvidence(RowAdvanceDecision.Ambiguous,1,45,46,1,false,22,28,30,18,"partial");
            var result = await RowScrollCoordinator.RunAsync(1, ScrollAcceptMode.Safe,10,
                (_,_) => Task.CompletedTask, (_,_,phase,_) =>
                {
                    if (phase == RowScrollPhase.Settle) time += 10;
                    return Task.FromResult(new RowScrollObservation(partial, 9));
                }, null, CancellationToken.None, budget, 300, 1400, () => time);
            AssertTrue(result.Outcome == RowScrollCoordinatorOutcome.AmbiguousStop);
            AssertEqual((long)budget + 300, time);
        }
    }

    private static Task ConfirmedPair()
    {
        AssertTrue(ScanController.IsConfirmedPair(2,1,1,1,2));
        foreach (int? count in new int?[] { null, 0, 1, 3, 988 })
            AssertTrue(!ScanController.IsConfirmedPair(count,1,1,1,2));
        AssertTrue(!ScanController.IsConfirmedPair(2,1,1,2,2));
        var guard = new DuplicateGuard(9);
        for (int i = 1; i <= 2; i++)
        {
            var kind = TargetVerificationKind.IdenticalNeighborRoundTrip;
            AssertTrue(guard.Observe(SampleDisc(i), kind, out _, new VerifiedInventoryPosition(1,i)));
        }
        return Task.CompletedTask;
    }

    private static void EvidenceReport(string dir, string issue, string version = "1.0.54-rc3.1")
    {
        TestCoverageReport(dir, "valid");
        var path = Path.Combine(dir, "scan.log");
        var lines = File.ReadAllText(path).Replace("1.0.54-rc2.1", version);
        void Add(string message, int seconds = 4) =>
            lines += $"[2026-12-21T00:00:{seconds:00}Z] EVENT #99 {message}{Environment.NewLine}";
        if (issue is "return" or "missing-return" or "wrong-return"
            or "pair-return" or "pair-retry" or "pair-no-details" or "pair-mixed-generation")
        {
            var proof = new List<string>();
            if (issue.StartsWith("pair-"))
            {
                foreach (char col in issue == "pair-retry" ? "121212" : "1212") proof.Add($"PAIR_SELECTION_CONFIRMED: column={col}, generation=3, stableFrames=2");
                if (issue != "pair-no-details")
                    proof.Add($"PAIR_DETAILS_CONFIRMED: generation={(issue == "pair-mixed-generation" ? 4 : 3)}, rounds={(issue == "pair-retry" ? 3 : 2)}, identical=True");
                lines = lines.Replace("kind=ChangedText", "kind=IdenticalNeighborRoundTrip");
            }
            else
            {
                if (issue != "missing-return")
                    proof.Add($"PANEL_RETURN_CONFIRMED: logicalRow=1, column={(issue == "return" ? 2 : 1)}, generation=3");
                lines = lines.Replace("index=2, kind=ChangedText", "index=2, kind=IdenticalNeighborRoundTrip");
            }
            lines = lines.Insert(lines.IndexOf("[2026-12-21T00:00:01Z] EVENT #3", StringComparison.Ordinal),
                string.Concat(proof.Select(x => $"[2026-12-21T00:00:01Z] EVENT #2 {x}{Environment.NewLine}")));
        }
        if (issue == "lost-version") lines = lines.Replace("SCAN_PROCESS:", "MISSING:");
        if (issue == "no-traversal") lines = lines.Replace("Traversal:", "LOST:");
        if (issue == "wrong-traversal") lines = lines.Replace("Traversal: overlap-signature-page.", "Traversal: calibrated-page.");
        if (issue == "duplicate-traversal") Add("Traversal: calibrated-page.");
        if (issue == "duplicate-version") Add($"SCAN_PROCESS: candidate={version}");
        if (issue == "position") lines = lines.Replace("column=2","column=1");
        if (issue == "target") lines = lines.Replace("ITEM_TARGET_VERIFICATION:", "LOST:");
        if (issue is "pair" or "broken-pair")
            foreach (var column in issue == "pair" ? "1212" : "1222")
                Add($"PAIR_SELECTION_CONFIRMED: column={column}, generation=3, stableFrames=2");
        if (issue is "moved" or "no-detail" or "wrong-cell" or "same-frame" or "generation")
        {
            var detail = "PANEL_DETAIL_CHECK: logicalRow=1, column=2, generation=1, sameSession=True, firstFrame=2, secondFrame=3, firstDistance=7, changedFields=1, distance=7, fields=10, onTarget=True, accepted=True";
            if (issue == "moved") detail = detail.Replace("onTarget=True","onTarget=False");
            if (issue == "same-frame") detail = detail.Replace("secondFrame=3","secondFrame=2");
            if (issue == "generation") detail = detail.Replace("sameSession=True","sameSession=False");
            if (issue != "no-detail") Add(detail);
            Add("CELL_TIMING: logicalRow=1, col=" + (issue == "wrong-cell" ? 1 : 2) + "/2, accept=aligned_text_stable_full_roi");
        }
        if (issue == "deferred")
        {
            Add("PANEL_SESSION_RETRY: logicalRow=82, col=4/9");
            Add("OVERLAP_ROW_DEFERRED_AFTER_PANEL_TIMEOUT: logicalRow=82");
            Add("CELL_MOVE: logicalRow=82, col=4/9",5);
            Add("CELL_TIMING: logicalRow=82, col=4/9",6);
        }
        File.WriteAllText(path,lines);
        using var sink = new StringWriter();
        var original = Console.Out;
        try
        {
            Console.SetOut(sink);
            AssertEqual(issue is "normal" or "pair" or "deferred" or "return" or "pair-return" or "pair-retry" ? 0 : 1, ScanBenchmark.Run(dir,null));
        }
        finally { Console.SetOut(original); }
        if (issue == "deferred") AssertTrue(sink.ToString().Contains("retry_to_cell_done_ms_avg=2000"));
    }
}
