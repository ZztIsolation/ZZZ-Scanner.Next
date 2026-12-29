using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Rc32ETests()
    {
        foreach (int elapsed in new[] { 115, 350, 619, 620 })
            yield return ($"RC3.2-E escalating latency {elapsed}", () =>
            {
                var observed = new ScanPacingPolicy();
                var reference = new ScanPacingPolicy();
                for (var i = 0; i < 3; i++)
                {
                    var start = observed.BeginAttempt();
                    observed.Observe(110, 110, false, false);
                    observed.Escalate(start, elapsed, false);
                    observed.Escalate(start, elapsed, false);
                    reference.Observe(elapsed, elapsed, false, false);
                    AssertEqual(reference.BeginAttempt(), observed.BeginAttempt());
                }
                for (var i = 0; i < 16; i++) observed.Observe(50, 30, false, false);
                AssertEqual(ScanPace.Normal, observed.Pace);
                return Task.CompletedTask;
            });
        foreach (string version in new[] { "1.0.54", "1.0.54-rc3.2-d", "1.0.54-rc3.2-e1", "1.0.54-rc4", "1.0.54-rc4.1-a2", "1.0.54-rc5", "2.0.1-m3", "2.0.1-s22", "2.0.1-s12", "2.0.1" })
        {
            foreach (string issue in new[] { "normal", "missing-return", "generation", "no-traversal", "duplicate-traversal", "wrong-traversal" })
                yield return ($"RC3.2-E {version} {issue}", () =>
                    WithRc21Dir(dir => EvidenceReport(dir, issue, version)));
        }
        yield return ("RC3.2-E suite rejects missing log", () => WithRc21Dir(dir =>
        {
            TestCoverageReport(Directory.CreateDirectory(Path.Combine(dir, "control")).FullName, "valid");
            var broken = Directory.CreateDirectory(Path.Combine(dir, "broken")).FullName;
            File.WriteAllText(Path.Combine(broken, "scan-summary.json"), "{}");
            var original = Console.Out;
            using var output = new StringWriter();
            try
            {
                Console.SetOut(output);
                AssertEqual(1, ScanBenchmark.RunStabilitySuite(dir));
            }
            finally { Console.SetOut(original); }
            foreach (var line in new[] { "suite.input_count=2", "suite.invalid_count=1",
                "suite.timing_eligible_count=0", "suite.recommended_candidate=false" })
                AssertTrue(output.ToString().Contains(line), line);
        }));
        foreach (var defect in new[] { "valid", "zero", "after-end", "disabled", "fallback", "missing-active" })
            yield return ($"RC3.2-E timing {defect}", () => WithRc21Dir(dir => CheckTiming(dir, defect)));
        yield return ("RC3.2-E ambiguous or unsupported stamps", () =>
        {
            AssertTrue(ScanBenchmark.ReadEvidenceLevel("pid=1, candidate=1.0.54") == ScanBenchmark.EvidenceLevel.Viewport);
            AssertTrue(ScanBenchmark.ReadEvidenceLevel("pid=1, candidate=2.0.1-m3") == ScanBenchmark.EvidenceLevel.Viewport);
            AssertTrue(ScanBenchmark.ReadEvidenceLevel("pid=1, candidate=2.0.1-s22") == ScanBenchmark.EvidenceLevel.VerifiedTwoRow);
            AssertTrue(ScanBenchmark.ReadEvidenceLevel("pid=1, candidate=2.0.1-s12") == ScanBenchmark.EvidenceLevel.EarlyPanel);
            AssertTrue(ScanBenchmark.ReadEvidenceLevel("pid=1, candidate=2.0.1") == ScanBenchmark.EvidenceLevel.EarlyPanel);
            AssertTrue(ScanBenchmark.ReadEvidenceLevel("pid=1, candidate=2.0.2") == ScanBenchmark.EvidenceLevel.EarlyPanel);
            foreach (var stamp in new[] { "", "candidate=", "candidate=1.0.54!", "candidate=1.0.54-",
                "candidate=1.0.54-final", "candidate=1.0.54.0", "candidate=1.0.55",
                "candidate=1.0.54-rc3.2-e1!", "candidate=1.0.54-rc4, candidate=1.0.54-rc3",
                "candidate=1.0.54, candidate=1.0.54-rc5", "candidate=1.0.54-rc99",
                "candidate=2.0.1-s04-observe", "candidate=2.0.1-m3!", "candidate=2.0.1-s22!", "candidate=2.0.1-s12!",
                "candidate=2.0.1-unknown", "candidate=2.0.1!", "candidate=2.0.1.0", "candidate=2.0.2-unknown",
                "candidate=2.0.1-final", "candidate=2.0.1-m3, candidate=2.0.1-m3" })
                AssertTrue(ScanBenchmark.ReadEvidenceLevel(stamp) == ScanBenchmark.EvidenceLevel.Unknown, stamp);
            return Task.CompletedTask;
        });
        yield return ("2.0.1-m3 evidence report with grid_anchor selectionSource", () =>
            WithRc21Dir(dir => M3FastWinEvidenceReport(dir)));
        yield return ("1.0.54 input reservation concurrency and elevation access denied", () =>
        {
            static ScannerFailureException ExpectBusy(Action action)
            {
                try { action(); }
                catch (ScannerFailureException ex) { return ex; }
                throw new InvalidOperationException("Expected ScannerFailureException(scan_busy).");
            }
            var mutexName = @"Local\ZZZScannerNext.TestInput." + Guid.NewGuid().ToString("N");
            using (var first = ScanController.ReserveInput(mutexName))
            {
                var busy = ExpectBusy(() => ScanController.ReserveInput(mutexName));
                AssertEqual("scan_busy", busy.Code);
            }
            using (var reacquired = ScanController.ReserveInput(mutexName))
            {
                AssertTrue(reacquired is not null);
            }
            var denied = ExpectBusy(() =>
                ScanController.ReserveInput(() => throw new UnauthorizedAccessException("Access denied by elevated owner.")));
            AssertEqual("scan_busy", denied.Code);
            return Task.CompletedTask;
        });
    }

    private static void CheckTiming(string dir, string defect)
    {
        TestCoverageReport(dir, "valid");
        var file = Path.Combine(dir, "scan.log");
        var lines = File.ReadAllText(file).Replace("Start scan.",
            $"Start scan. FastModeActive={defect != "disabled"}, CaptureModeRequested=Dxgi,");
        lines = "[2026-12-21T00:00:00Z] Capture backend active: dxgi.\n"
            + "[2026-12-21T00:00:00Z] Window client={} captureModeActive=dxgi\n"
            + (defect == "fallback" ? "[2026-12-21T00:00:00Z] Capture backend fallback\n" : "")
            + $"[2026-12-21T00:00:00Z] EVENT #0 CAPTURE_DXGI_STATS: {(defect == "missing-active" ? "" : "active=dxgi,")} count=0\n"
            + lines;
        if (defect == "after-end") lines += "[2026-12-21T00:00:00.100Z] unexpected\n";
        File.WriteAllText(file, lines);
        File.WriteAllText(Path.Combine(dir, "scan-summary.json"), defect == "zero" ? "{\"elapsedMs\":0}" : "{\"elapsedMs\":3000}");
        var original = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            AssertEqual(0, ScanBenchmark.RunStabilitySuite(dir));
        }
        finally { Console.SetOut(original); }
        AssertTrue(output.ToString().Contains($"suite.timing_eligible_count={(defect == "valid" ? 1 : 0)}"));
        AssertTrue(output.ToString().Contains("suite.recommended_candidate=false"));
    }
}
