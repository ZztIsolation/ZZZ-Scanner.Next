using System.Drawing;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Rc3Tests()
    {
        foreach (var reason in new[] { "verified", "short", "identical", "noise", "border", "generation", "slow", "layout" })
            yield return ("RC3 detail decision " + reason, () => DetailDecision(reason));
        foreach (var samples in new[] { "00", "11", "010011", "01010101", "00000001", "00000011", "0000000011" })
            yield return ("RC3 pointer wait " + samples, () => PointerWait(samples));
        yield return ("RC3 frame crop and input lifetime", InputLifetime);
        yield return ("RC3 selection parity", SelectionParity);
        yield return ("RC3 hysteresis and recovery", PaceRecovery);
        foreach (var reason in new[] { "retry", "blank", "late", "slow" })
            yield return ("RC3 adaptive " + reason, () => PaceSignal(reason));
        foreach (var scenario in new[] { "identical", "number", "fade", "missing", "shift", "transient", "noise", "weak" })
            yield return ("RC3 text " + scenario, () => TextChange(scenario));
        foreach (var size in new[] { new Size(1, 1), new Size(1, 7), new Size(13, 1), new Size(23, 27),
                     new Size(310, 40), new Size(385, 219), new Size(644, 248) })
            yield return ("RC3 warehouse pixel parity " + size, () => WarehouseParity(size));
        yield return ("RC3 timing and coverage", () => WithRc21Dir(Rc3Report));
    }

    private static Task DetailDecision(string reason)
    {
        var accepted = PanelChangeEvidence.MayAccept(reason == "layout" ? 11 : reason == "short" ? 10 : 12,
            reason == "identical" ? 0 : 5, reason == "noise" ? 0 : 1, reason != "border",
            reason != "generation", reason == "slow" ? ScanPace.Slow : ScanPace.Normal);
        AssertEqual(reason is "verified" or "short", accepted);
        return Task.CompletedTask;
    }

    private static Task PointerWait(string samples)
    {
        int reads = 0, waits = 0;
        var accepted = GameWindow.AwaitOriginalTarget(() => samples.PadRight(10, '0')[reads++] == '1',
            ms => { AssertEqual(25, ms); waits++; });
        AssertEqual(samples[..Math.Min(samples.Length, 8)].Contains("11"), accepted);
        AssertTrue(reads == waits && waits <= 8);
        return Task.CompletedTask;
    }

    private static Task InputLifetime()
    {
        var input = new GameWindow.InputFrame(9, 3, 0);
        AssertTrue(input.CanUse(3, 32));
        AssertTrue(!input.CanUse(3, 32.1) && !input.CanUse(4, 0));
        AssertTrue(!default(GameWindow.InputFrame).CanUse(0, 0));
        AssertTrue(!FrameFreshness.IsDistinctNewFrame(false, 9, 8));
        AssertTrue(!FrameFreshness.IsDistinctNewFrame(true, 9, 9));
        return Task.CompletedTask;
    }

    private static Task SelectionParity()
    {
        using var bitmap = new Bitmap(127, 155);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Black);
            g.DrawRectangle(Pens.Yellow, 6, 6, 111, 127);
        }
        using var frame = new BitmapCapturedFrame((Bitmap)bitmap.Clone(), "gdi");
        AssertTrue(SelectionVisualProbe.CreateSamples(bitmap).SequenceEqual(SelectionVisualProbe.CreateSamples(frame)));
        VisualRarityCandidate[] candidates = [new("S", Color.Yellow), new("B", Color.Blue)];
        var points = Enumerable.Range(0, 20).Select(i => new Point(i, 6)).ToArray();
        AssertEqual(VisualProbeEvaluator.EvaluateRarity(bitmap, candidates, points),
            VisualProbeEvaluator.EvaluateRarity(frame.Size, frame.GetPixel, candidates, points, null));
        var patch = PanelChangeEvidence.Read(frame, new Rectangle(2, 2, 30, 72));
        AssertTrue(patch.Min() == 0 && patch.Max() > 165);
        return Task.CompletedTask;
    }

    private static Task PaceSignal(string reason)
    {
        var pacing = new ScanPacingPolicy();
        for (int i = 0; i < 3; i++)
            pacing.Observe(reason == "slow" ? 400 : 180, reason == "late" ? 150 : 42,
                reason == "retry", reason == "blank");
        AssertTrue(pacing.Pace == ScanPace.Slow && pacing.ExtraWaitMs > 0 && pacing.ChangeGraceMs > 0);
        return Task.CompletedTask;
    }

    private static Task PaceRecovery()
    {
        var p = new ScanPacingPolicy();
        AssertTrue(!ScanPacingPolicy.IsDelayedBlank(47, false));
        AssertTrue(ScanPacingPolicy.IsDelayedBlank(120, false) && ScanPacingPolicy.IsDelayedBlank(50, true));
        AssertTrue(!p.Observe(205, 45, true, false));
        for (int i = 0; i < 20; i++) p.Observe(205, 45, false, false);
        AssertTrue(p.Pace == ScanPace.Normal);
        for (int i = 0; i < 5; i++) p.Observe(700, null, false, false);
        for (int i = 0; i < 7; i++) AssertTrue(!p.Observe(160, 37, false, false));
        AssertTrue(p.Pace == ScanPace.Slow);
        p.Observe(160, 37, false, false);
        AssertTrue(p.Pace == ScanPace.Uneven);
        for (int i = 0; i < 8; i++) p.Observe(160, 37, false, false);
        AssertTrue(p.Pace == ScanPace.Normal && p.ExtraWaitMs == 0 && p.ChangeGraceMs == 0);
        return Task.CompletedTask;
    }

    private static Task TextChange(string scenario)
    {
        var old = new byte[48 * 12];
        Array.Fill(old, (byte)205, 40, 16);
        var current = new byte[old.Length];
        Array.Fill(current, (byte)210, 80, 20);
        if (scenario == "identical") current = old.ToArray();
        if (scenario == "fade") Array.Fill(current, (byte)0);
        if (scenario == "noise") { current = old.ToArray(); current[0] = 212; }
        if (scenario == "weak") Array.Fill(current, (byte)159);
        var next = current.ToArray();
        if (scenario == "missing") next = [];
        if (scenario == "shift") Array.Reverse(next);
        if (scenario == "transient") next = old;
        AssertEqual(scenario == "number", PanelChangeEvidence.Changed(old, current, next));
        return Task.CompletedTask;
    }

    private static Task WarehouseParity(Size size)
    {
        using var bitmap = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Black);
            g.FillRectangle(Brushes.SlateGray, 0, 0, size.Width / 2 + 1, size.Height / 2 + 1);
            g.DrawLine(Pens.White, 0, 0, bitmap.Width - 1, bitmap.Height - 1);
        }
        using var frame = new BitmapCapturedFrame((Bitmap)bitmap.Clone(), "gdi");
        var health = WarehousePreflightEvaluator.EvaluateCaptureHealth(frame);
        AssertEqual(WarehousePreflightEvaluator.EvaluateCaptureHealth(bitmap), health);
        int dx = Math.Max(1, bitmap.Width / 192), dy = Math.Max(1, bitmap.Height / 108);
        int pairs = 0, edges = 0;
        int Luma(int x, int y)
        {
            var c = bitmap.GetPixel(x, y);
            return (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
        }
        for (int y = 0; y < bitmap.Height; y += dy)
        for (int x = 0; x < bitmap.Width; x += dx)
        {
            int px = Luma(x, y);
            if (x + dx < bitmap.Width) { pairs++; if (Math.Abs(px - Luma(x+dx, y)) >= 18) edges++; }
            if (y + dy < bitmap.Height) { pairs++; if (Math.Abs(px - Luma(x, y+dy)) >= 18) edges++; }
        }
        AssertEqual(pairs == 0 ? 0 : (int)Math.Round(edges * 1000d / pairs), health.EdgeDensityPermille);
        var region = new Rectangle(Point.Empty, size);
        var baseline = WarehousePreflightEvaluator.CreateMonitorSignature(bitmap, [region]);
        var actual = WarehousePreflightEvaluator.CreateMonitorSignature(frame, [region]);
        AssertEqual(100, WarehousePreflightEvaluator.CompareMonitorSignature(baseline, actual));
        return Task.CompletedTask;
    }

    private static void Rc3Report(string dir)
    {
        TestCoverageReport(dir, "missing-tail");
        var path = Path.Combine(dir, "scan.log");
        var lines = File.ReadAllText(path).Replace("1.0.54-rc2.1", "1.0.54-rc3");
        string[] samples = ["ROW_SCROLL_START", "ROW_SCROLL_NO_MOVE_CONFIRMED", "ROW_SCROLL_NO_MOVE_CONFIRMED",
            "PANEL_STALE_RETRY", "CELL_TIMING", "PANEL_BLANK_RETRY"];
        File.WriteAllText(path, lines + string.Join(Environment.NewLine, samples.Select((key,i) =>
            $"[2026-12-21T00:00:04Z] EVENT #{10+i} {key}: initialWaitMs=33.0, sharedReads=4")));
        using var sink = new StringWriter();
        var original = Console.Out;
        try
        {
            Console.SetOut(sink);
            AssertEqual(1, ScanBenchmark.Run(dir, null));
        }
        finally { Console.SetOut(original); }
        foreach (var field in new[] { "scroll_transactions_with_no_move_sample=1", "panel_stale_retry_count=1",
                     "initial_wait_ms_avg=33", "shared_selection_reads_avg=4", "panel_blank_retry_count=1" })
            AssertTrue(sink.ToString().Contains("current." + field));
    }
}
