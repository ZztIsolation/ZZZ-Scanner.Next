using System.Drawing;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Rc22Tests()
    {
        yield return ("RC2.2 pause excluded from waits", PauseBudget);
        yield return ("RC2.2 viewport handoff and late rebound", Handoff);
        yield return ("RC2.2 no thumb and one-page limits", ShortList);
        foreach (int count in new[] { 0, 1, 2, 27, 28, 35, 36 })
            yield return ("RC2.2 synthetic grid " + count, () => ReadShortGrid(count));
        foreach (var scenario in new[] { "empty", "unconfirmed", "clicked", "one", "missing-proof" })
            yield return ("RC2.2 benchmark " + scenario, () => WithRc21Dir(dir => VerifyShortScan(dir,scenario)));
    }

    private static async Task PauseBudget()
    {
        long time = 50;
        var clock = new ActiveScanClock(() => time);
        var start = clock.Now;
        time += 1100;
        clock.Exclude(1000);
        AssertEqual(100L, clock.Now - start);
        int calls = 0, epoch = 0;
        var result = await SelectionRefreshWaiter.WaitAsync(() =>
        {
            time += 25;
            if (++calls == 2)
            {
                time += 11000;
                clock.Exclude(11000);
                epoch++;
            }
            return new SelectionRefreshObservation(true,true);
        }, 80, 1, CancellationToken.None, () => clock.Now, () => epoch);
        AssertTrue(result.Ready && calls == 4);
        var rejected = await SelectionRefreshWaiter.WaitAsync(() =>
        {
            time += 20;
            epoch++;
            return new SelectionRefreshObservation(true,true);
        }, 80, 1, CancellationToken.None, () => clock.Now, () => epoch);
        AssertTrue(!rejected.Ready);
    }

    private static void VerifyShortScan(string dir, string scenario)
    {
        bool one = scenario is "one" or "missing-proof";
        var n = one ? 1 : 0;
        var lines = new List<string>
        {
            "SCAN_PROCESS: candidate=1.0.54-rc2.2",
            $"INVENTORY_END_OBSERVED: totalRows={n}, lastRowColumns={n}, count={n}"
        };
        if (one)
        {
            if (scenario == "one") lines.Add("SINGLE_DISC_SELECTED: logicalRow=1, column=1, stableFrames=2");
            lines.Add("ITEM_POSITION_VERIFIED: index=1, logicalRow=1, column=1, kind=SingleDisc");
            lines.Add("ITEM_TARGET_VERIFICATION: index=1, kind=SingleDisc");
            lines.Add("OVERLAP_ROW_SCANNED: logicalRow=1, scannedRows=1/1");
        }
        else
        {
            if (scenario != "unconfirmed") lines.Add("EMPTY_GRID_CONFIRMED: samples=3");
            if (scenario == "clicked") lines.Add("CELL_CLICK: col=1/9");
        }
        lines.Add($"SCAN_TERMINAL: visited={n}, queued={n}, completed={n}, failed=0, partial=False, terminationCode=, exportFile=export.json");
        var header = new[] {
            "[2026-12-22T00:00:00Z] Start scan. MaxItems=0, OcrWorkers=1, OcrBatchSize=1, OcrQueueCapacity=4, OcrIntraOpThreads=1",
            "[2026-12-22T00:00:00Z] SelectionAnchorMode=Verify",
            $"[2026-12-22T00:00:00Z] Traversal: overlap-signature-page. totalRows={n}",
            $"[2026-12-22T00:00:01Z] End: overlap-signature-page completed. visited={n}, expectedInventory={n}, queued={n}, completed={n}, failed=0."
        };
        File.WriteAllLines(Path.Combine(dir,"scan.log"),header.Concat(lines.Select((l,i) => $"[2026-12-22T00:00:02Z] EVENT #{i+1} {l}")));
        ScanCheckpoint.SaveAtomic(Path.Combine(dir,"export.json"),one ? [SampleDisc(1)] : []);
        using var writer = new StringWriter();
        var original = Console.Out;
        try
        {
            Console.SetOut(writer);
            AssertEqual(scenario is "one" or "empty" ? 0 : 1, ScanBenchmark.Run(dir,null));
        }
        finally { Console.SetOut(original); }
    }

    private static Task Handoff()
    {
        static RowVisualSignature[] Rows(int top) => Enumerable.Range(top,4)
            .Select(row => new RowVisualSignature((ulong)row, Enumerable.Repeat((short)(row * 50),192).ToArray())).ToArray();
        static SelectionAnchorObservation At(int row) => new(SelectionAnchorVerdict.Unique, row,9,100,0,[],0);
        var expected = Rows(2);
        var gate = new ViewportHandoff(expected, new SelectionGridCell(2,9));
        AssertTrue(gate.Accept(expected,At(2),0));
        foreach (var other in new[] { 1, 3 })
        {
            gate = new ViewportHandoff(expected, new SelectionGridCell(2,9));
            AssertTrue(!gate.Accept(Rows(other),At(2),0));
            AssertTrue(!gate.Accept(expected,At(other),0));
            AssertTrue(!gate.Accept(expected,null,0));
            AssertTrue(!gate.Accept(expected,At(2),0));
            AssertTrue(!gate.Accept(expected,At(2),1));
            AssertTrue(gate.Accept(expected,At(2),1));
        }
        return Task.CompletedTask;
    }

    private static Task ShortList()
    {
        foreach (int count in new[] { 1, 2, 27, 28, 35, 36, 37 })
        {
            var state = new InventoryCountState(null,null);
            AssertTrue(!state.ConfirmSingle(count,true,36,true,true));
            AssertTrue(!state.ConfirmSingle(count,false,36,false,true));
            AssertEqual(count < 36, state.ConfirmSingle(count,false,36,true));
            AssertEqual(count <= 36, state.ConfirmSingle(count,false,36,true,true));
            AssertEqual(count == 1, InventoryCountState.IsSingleTarget(state.Confirmed,1,1,1));
        }
        var estimate = new InventoryCountState(36,36);
        AssertTrue(!estimate.ConfirmSingle(36,false,36,true));
        AssertTrue(!InventoryCountState.IsSingleTarget(1,2,1,1));
        return Task.CompletedTask;
    }

    private static Task ReadShortGrid(int count)
    {
        var profile = ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
        var client = new Rectangle(0,0,1920,1080);
        var grid = new Rectangle(96,208,1216,684);
        using var bitmap = new Bitmap(grid.Width,grid.Height);
        AssertTrue(ScanController.ReadVisiblePrefix(bitmap,client,grid,profile,1) is null);
        using (var g = Graphics.FromImage(bitmap))
        using (var pen = new Pen(Color.FromArgb(38,38,38),9))
        {
            g.Clear(Color.Black);
            for (int i = 0; i < 36; i++)
            {
                int x = 70 + 135 * (i % 9), y = 59 + 175 * (i / 9);
                if (i < count)
                {
                    for (int k = -30; k <= 30; k += 6) g.FillRectangle(Brushes.White,x+k,y-30,3,60);
                }
                else
                {
                    g.DrawLine(pen,x-35,y-35,x+35,y+35);
                    g.DrawLine(pen,x+35,y-35,x-35,y+35);
                }
            }
        }
        AssertEqual(count, ScanController.ReadVisiblePrefix(bitmap,client,grid,profile,1) ?? -1);
        return Task.CompletedTask;
    }
}
