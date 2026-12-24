#if RC_ISOLATED
using System.Text.Json;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.WebSocket;

namespace ZZZScannerNext.Scanning;

internal static class TestEntry
{
    private static Task Main() => ScanController.RunNavigationCases();
}

public sealed partial class ScanController
{
    // Physical positions are calculated only from the fixture and issued input.
    // The traversal, final wheel arbitration, tail voting and coverage decision run
    // in the copied scanner. Settling, initial selection, panel OCR and queue drain
    // are scripted. In particular the terminal wheel does not move the inventory.
    internal sealed class Scene(string name, int count, ScanProfile profile, GameWindow window)
    {
        public string Name => name;
        public int Count => count;
        public int Top = 1, Wheels, Votes, Tails, TimeoutCount, AnchorRow = 3, Frames, EmptyClicks;
        public List<int> Captured = [];
        public List<string> Inputs = [];
        public bool Shifted, Resumed, Independent;
        public bool Foreground()
        {
            if (!Shifted) return true;
            Shifted = false;
            Resumed = true;
            return false;
        }
        public int LastTop => (Count + 8) / 9 - 3;
        public bool Homogeneous => name.StartsWith("NAV-02");
        public bool TailDrift => name.StartsWith("NAV-03-drift");
        public bool TailInjected;
        public void Arm() { AnchorRow = 3; }
        public void BeforeWheel()
        {
            if (Wheels != 1 || !name.StartsWith("NAV-04")) return;
            Shifted = !name.EndsWith("guard");
            if (name.EndsWith("moved") || name.EndsWith("guard")) { Top++; AnchorRow--; }
            Inputs.Add($"focus-loss@top{Top}");
        }
        public void Wheel(int delta)
        {
            Inputs.Add($"wheel({delta})@top{Top}");
            Wheels++;
            if (name == "NAV-05-first" && Top < LastTop && Wheels == 2) { Top++; AnchorRow--; }
            if (name.EndsWith("real") || name.EndsWith("false") || name == "NAV-02-thumb")
            {
                if (!name.EndsWith("false")) Top++;
                AnchorRow--;
            }
            if (Wheels > 4) throw new InvalidDataException("Unexpected wheel loop");
        }
        public void UpdateView()
        {
            if (name == "NAV-05-delayed" && Wheels == 1 && ++Frames == 5)
            {
                Top++;
                AnchorRow--;
                Inputs.Add($"late-advance@top{Top}");
            }
        }
        public bool ScriptedAdvance()
        {
            if (name.StartsWith("NAV-04") || Homogeneous) return false;
            var target = name is "NAV-05-near" or "NAV-05-far" or "NAV-05-long-near" or "NAV-05-delayed" or "NAV-05-first"
                ? LastTop - 1 : LastTop;
            if (Top >= target) return false;
            Inputs.Add($"scripted-row@top{Top}");
            Top++;
            return true;
        }
        public RowVisualSignature[] Rows() => Enumerable.Range(Top, 4).Select(row =>
        {
            var n = Homogeneous ? 1 : row;
            bool secondBurst = TailDrift && Tails >= 4 && !Independent;
            if (secondBurst) TailInjected = true;
            bool moved = secondBurst && name.EndsWith("-moved");
            if (moved) n--; // The previous viewport, with an unchanged thumb.
            var random = new Random(n);
            var samples = Enumerable.Range(0, RowVisualSignatureExtractor.Columns * RowVisualSignatureExtractor.Rows)
                .Select(_ => (short)random.Next(-99,100)).ToArray();
            if (TailDrift && Tails > 0 && !Independent && !moved)
            {
                // First burst is within the original gate. The second reproduces
                // full2's measured distances, or an adverse change at that same point.
                int[] delta = Tails <= 3 ? [4,6,12,4] : [6,8,14,5];
                // Two unchanged samples center the median at zero. The other
                // 190 differ by d + 1, giving a trimmed integer distance of d.
                int amplitude = delta[row - Top] + 1;
                if (secondBurst && name.EndsWith("-other")) amplitude = -amplitude;
                for (int i = 2; i < samples.Length; i++)
                    samples[i] += (short)(i % 2 == 0 ? amplitude : -amplitude);
            }
            return new RowVisualSignature((ulong)n, samples);
        }).ToArray();
        public ScrollbarThumbProbe Thumb()
        {
            int gap = name switch
            {
                "NAV-05-near" or "NAV-05-delayed" => LastTop - Top,
                "NAV-05-far" => 2,
                "NAV-04-unknown" when Resumed => 35,
                "NAV-02-thumb" => 15 - (Top - 1) * 6,
                _ => Homogeneous ? 15 : (count > 1000 ? 1 : 6) * (LastTop - Top)
            };
            int end = window.ToScreenPoint(profile.Point("scrollBarBottom")).Y - gap;
            if (name == "NAV-03-drift-thumb" && Tails >= 4) end--;
            return new(true, end - 9, end, 0, end - 4);
        }
        public WarehouseHeaderProbeResult Header => new(true,100,0,1,null,null,false,"驱动盘");
        public Bitmap Frame(Rectangle rect)
        {
            var image = new Bitmap(rect.Width, rect.Height);
            if (name.StartsWith("NAV-06")) return image;
            var grid = window.ToScreenRectangle(profile.Rectangle("listGridRect"));
            if (rect != grid) throw new InvalidDataException("Unexpected frame " + rect);
            if (!Independent) Tails++;
            // The first three votes come from a transient frame. The initial and
            // subsequent views describe the physical grid independently of votes.
            int occupied = Math.Min(9,Count - 9 * (Top + 2));
            if (!Independent && name == "NAV-03-rebound" && Tails <= 3) occupied = 7;
            if (!Independent && name == "NAV-03-long" && Tails <= 5) occupied = 7;
            if (!Independent && name == "NAV-03-after" && Tails <= 6) occupied = 7;
            if (!Independent && name == "NAV-03-over" && Tails <= 3) occupied = 9;
            Inputs.Add($"tail-frame@top{Top}:slots={occupied}");
            using var g = Graphics.FromImage(image);
            g.Clear(Color.FromArgb(70,70,70));
            var step = profile.Point("driveDiscStep");
            var tile = profile.Point("selectionTileCenterOffset");
            var start = profile.Point("driveDiscOffset");
            using var pen = new Pen(Color.FromArgb(110,110,110), 5);
            for (int i = 1; i <= 9; i++)
            {
                var pt = GameWindow.MapToScreenPoint(window.ClientScreenRect,
                    new PointF(start.X + i * step.X + tile.X, start.Y + 4 * step.Y + tile.Y), 96);
                pt.Offset(-grid.X,-grid.Y);
                if (i <= occupied)
                {
                    for (int x = -35; x < 35; x += 9)
                        g.FillRectangle(Brushes.White, pt.X + x, pt.Y - 35, 4, 70);
                }
                else
                {
                    g.DrawLine(pen,pt.X-35,pt.Y-35,pt.X+35,pt.Y+35);
                    g.DrawLine(pen,pt.X-35,pt.Y+35,pt.X+35,pt.Y-35);
                }
            }
            return image;
        }
        public static bool Forbidden_SetCursorPos(int x,int y) => throw new InvalidOperationException("Unexpected input");
        public static void Forbidden_mouse_event(params object[] args) => throw new InvalidOperationException("Unexpected input");
    }
    internal static Scene Probe = null!;
    private static ViewportSignatures ProbeView()
    {
        Probe.UpdateView();
        var sample = Probe.Name.StartsWith("NAV-04") || Probe.Name == "NAV-05-first" ? ++Probe.Frames % 2 : 0;
        return new(new(1,[sample,sample,sample]), Probe.Rows(),
            new(SelectionAnchorVerdict.Unique, Probe.AnchorRow,9,99,0,[],0), Probe.Rows(), true, Environment.TickCount64);
    }
    private static WarehouseStrongProbe ProbeHeader()
    {
        int vote = ++Probe.Votes;
        bool wrong = Probe.Name == "NAV-06-wrong" && vote == 2 || Probe.Name == "NAV-06-persistent";
        bool ok = !wrong && !(Probe.Name == "NAV-06-black" && vote == 5)
            && !(Probe.Name == "NAV-06-recovered" && vote == 2);
        Probe.Inputs.Add($"vote{vote}:" + (ok ? "healthy" : wrong ? "wrong" : "black"));
        return new(ok, new(ok || wrong,90,110,60,0,0,100),
            ok ? Probe.Header : new(false,0,4,1,null,null,false,wrong ? "音擎" : ""),
            default,new([]));
    }
    private static RowScanResult ProbeRow(GameWindow window, ScanRuntimeState runtime, Counters counters,
        int logicalRow,int row,int first,int last)
    {
        for (int column = first; column <= last; column++)
        {
            if (counters.VisitedPositions.Add((logicalRow,column))) counters.Visited++;
            int physical = (Probe.Top + row - 2) * 9 + column;
            Probe.Inputs.Add($"panel@{physical}:requested={logicalRow}/{column}");
            if (physical > Probe.Count)
            {
                Probe.EmptyClicks++;
                throw NavigationFailure("Synthetic panel has no physical item.");
            }
            if (physical == 986 && Probe.Name is "NAV-01-transient" or "NAV-01-persistent" &&
                (Probe.Name == "NAV-01-persistent" || Probe.TimeoutCount == 0))
            {
                if (logicalRow != 110 || column != 5 || Probe.Captured.Count != 985 ||
                    Probe.TimeoutCount == 0 && Probe.Wheels != 0)
                    throw new InvalidDataException("Unexpected timeout injection point.");
                Probe.TimeoutCount++;
                throw new PanelCellCaptureException(logicalRow, row, column, last, logicalRow, 2, window, "fixture", new TimeoutException());
            }
            if (!runtime.Positions!.Capture(logicalRow,row,column).HasValue) throw new InvalidDataException("Position token missing");
            Probe.Captured.Add(physical);
            counters.Completed++;
            counters.Queued++;
        }
        return RowScanResult.Completed;
    }

    internal static async Task RunNavigationCases()
    {
        var differences = 0;
        foreach (var (name,count) in new (string, int)[] {
            ("NAV-03-nine",45), ("NAV-03-seven",43), ("NAV-03-rebound",45), ("NAV-03-over",43),
            ("NAV-05-end",36), ("NAV-05-near",45), ("NAV-05-far",45),
            ("NAV-05-long-near",5400), ("NAV-05-long-end",5391), ("NAV-05-delayed",45),
            ("NAV-01-clean",999), ("NAV-01-transient",999), ("NAV-01-persistent",999),
            ("NAV-02-real",45), ("NAV-02-false",45), ("NAV-02-thumb",45),
            ("NAV-04-same",45), ("NAV-04-moved",45), ("NAV-04-unknown",45),
            ("NAV-04-guard",45), ("NAV-05-first",45), ("NAV-03-long",45),
            ("NAV-03-after",45),
            ("NAV-03-drift",43), ("NAV-03-drift-thumb",43), ("NAV-03-drift-fine",43),
            ("NAV-03-drift-moved",43), ("NAV-03-drift-other",43),
            ("NAV-06-healthy",45), ("NAV-06-recovered",45), ("NAV-06-black",45),
            ("NAV-06-wrong",45), ("NAV-06-persistent",45) })
        {
            using var window = GameWindow.Simulate();
            using var log = new ScanLog(name+".log");
            var profile = ScanProfileFile.Load().Find(ScanOptions.DefaultProfileName)!;
            Probe = new(name,count,profile,window);
            if (name == "NAV-05-first" || Probe.TailDrift)
            {
                window.ScrollRecovery.SettleBudget(window.CaptureGeneration);
                for (var i = 0; i < 5; i++) window.ScrollRecovery.RecordPitch(window.CaptureGeneration,
                    name == "NAV-03-drift-fine" ? 1 : 6);
            }
            var counters = new Counters { Inventory = new(count,Math.Max(2000,count)) };
            var progress = new Progress<ScanProgress>();
            var options = new ScanOptions { SelectionAnchorMode = SelectionAnchorMode.Verify,
                OverlapConflictMode = OverlapConflictMode.Recover, StopAtNonLevel15 = false };
            var runtime = CreateRuntime(options,profile,32);
            runtime.Anchor = ResolveSelectionAnchor(options,profile,log);
            runtime.Positions = new(9);
            runtime.Continuity = new(window,profile,log,count);
            runtime.Continuity.Remember(1,Probe.Rows(),Probe.Thumb());
            using var deadline = new CancellationTokenSource(30000);
            var token = deadline.Token;
            bool ok;
            string actual;
            if (name.StartsWith("NAV-06"))
            {
                profile.VisualProbes.WarehousePreflight.CountMaximumAttempts = 5;
                profile.VisualProbes.WarehousePreflight.PollMilliseconds = 100;
                var controller = new ScanController(ScanProfileFile.Load(),WikiData.Load());
                bool accepted = false;
                try
                {
                    var result = await controller.ObserveWarehouseAsync(window,profile,null!,"fixture",progress,counters,log,token,true,false);
                    accepted = result.HasValue;
                }
                catch (ScannerFailureException ex) when (ex.Code == "inventory_count_ocr_failed") { }
                // Proposed robustness policy: a single bad sample warrants another
                // check, never direct admission. Persistent wrong pages must be refused.
                bool persistent = name == "NAV-06-persistent";
                var votes = Probe.Votes;
                Probe.Inputs.Add("independent-after-preflight");
                bool nextHealthy = ProbeHeader().Passed;
                actual = $"policy={(persistent ? "refuse" : "recheck-and-admit")},admitted={accepted},votes={votes},nextHealthy={nextHealthy}";
                ok = persistent ? !accepted && votes > 0 && !nextHealthy : accepted && votes >= 3 && nextHealthy;
            }
            else if (name.StartsWith("NAV-02") || name.StartsWith("NAV-04"))
            {
                var list = window.ToScreenRectangle(profile.Rectangle("listGridRect"));
                if (name.StartsWith("NAV-04"))
                {
                    window.ScrollRecovery.SettleBudget(window.CaptureGeneration);
                    for (int i = 0; i < 5; i++) window.ScrollRecovery.RecordPitch(window.CaptureGeneration,6);
                }
                int advanced = 0;
                bool rejected = false;
                try
                {
                    var scroll = await ScrollVerifiedRowAsync(window,profile,options.ScrollAcceptMode,list,
                        BuildVisualRowSignatureRects(list,4), 1, 300, true, log, options.ScrollTickDelayOverrideMs, token,
                        runtime.Anchor,true,0,runtime.Continuity);
                    advanced = scroll.RowsAdvanced;
                    rejected = !scroll.Success;
                }
                catch (ScannerFailureException ex) when (name == "NAV-04-unknown" && ex.Code == "warehouse_context_lost")
                {
                    Probe.Inputs.Add(ex.Code);
                    rejected = true;
                }
                var expectedWheels = name.EndsWith("same") ? 2 : 1;
                actual = $"advanced={advanced},physicalAdvance={Probe.Top-1},expectedWheels={expectedWheels},wheels={Probe.Wheels},resumed={Probe.Resumed}";
                ok = (name == "NAV-02-real" ? rejected && advanced == 0 : advanced == Probe.Top - 1)
                    && Probe.Wheels == expectedWheels &&
                    (name.StartsWith("NAV-02") || Probe.Resumed || name == "NAV-04-guard") &&
                    (name != "NAV-04-unknown" || rejected && advanced == 0);
            }
            else
            {
                async Task VerifyTail(string phase)
                {
                    if (!name.StartsWith("NAV-03")) return;
                    int top = Probe.Top;
                    Probe.Independent = true;
                    Probe.Top = Probe.LastTop;
                    Probe.Inputs.Add("independent-" + phase);
                    var confirmation = await ReadVisiblePrefixAsync(window, profile, 4, log, token);
                    if (confirmation != count - 36) throw new InvalidDataException("Bad physical tail fixture.");
                    Probe.Top = top;
                    Probe.Independent = false;
                }
                await VerifyTail("before-traversal");
                string? failure = null;
                try
                {
                    await ProduceCapturesOverlapSignaturePageAsync(window,profile,null!,options,runtime,
                        counters,progress,log,count,token);
                }
                catch (ScannerFailureException error) { failure = error.Code; }
                // Re-read after the decision to verify the physical tail with
                // the same production classifier. The scanner did not get this vote.
                await VerifyTail("after-traversal");
                var result = Export(counters,failure,profile.DuplicateRowThreshold);
                actual = $"expected={count},reported={result.Completed},eligible={result.InventoryComplete},reason={failure},timeouts={Probe.TimeoutCount},emptyClicks={Probe.EmptyClicks},wheels={Probe.Wheels}";
                bool right = Probe.Captured.SequenceEqual(Enumerable.Range(1, count));
                ok = name switch
                {
                    // This is a prefix safety check. A single timeout does not
                    // establish that a repeated retry was actually attempted.
                    "NAV-01-persistent" => !result.InventoryComplete && Probe.TimeoutCount is >= 1 and <= 3 &&
                        Probe.Inputs.Count(input => input == "panel@986:requested=110/5") == Probe.TimeoutCount &&
                        Probe.Captured.SequenceEqual(Enumerable.Range(1,985)),
                    "NAV-01-transient" => result.InventoryComplete && right && Probe.TimeoutCount == 1 &&
                        Probe.Inputs.Count(input => input == "panel@986:requested=110/5") == 2,
                    "NAV-05-near" or "NAV-05-long-near" => !result.InventoryComplete &&
                        Probe.Top == Probe.LastTop - 1 && failure == "scan_navigation_failed" &&
                        Probe.Captured.SequenceEqual(Enumerable.Range(1,count - 18)),
                    "NAV-05-first" => result.InventoryComplete && right && Probe.Wheels == 3,
                    "NAV-03-after" => !result.InventoryComplete && failure == "scan_navigation_failed" &&
                        Probe.Captured.SequenceEqual(Enumerable.Range(1,43)) && Probe.Tails > 6,
                    "NAV-03-drift" => Probe.TailInjected && result.InventoryComplete && right && Probe.EmptyClicks == 0 &&
                        Probe.Tails >= 12 && Probe.Wheels == 1,
                    _ when Probe.TailDrift => Probe.TailInjected && !result.InventoryComplete && failure == "scan_navigation_failed"
                        && Probe.Wheels == 1 && Probe.EmptyClicks == 0
                        && Probe.Tails >= 4 && Probe.Captured.SequenceEqual(Enumerable.Range(1,36)),
                    "NAV-05-far" => !result.InventoryComplete && Probe.Wheels > 0 && Probe.Top == 1 &&
                        runtime.Positions.Capture(1,1,1).HasValue && failure == "scan_navigation_failed" &&
                        Probe.Captured.SequenceEqual(Enumerable.Range(1,27)),
                    _ => result.InventoryComplete && right && Probe.EmptyClicks == 0
                };
            }
            Console.WriteLine($"{name} {(ok ? "MATCH" : "DIFF")} {actual}");
            File.WriteAllText(name+".json",JsonSerializer.Serialize(new { name,count,ok,actual,Probe.Inputs,Probe.Captured }));
            if (!ok) differences++;
        }
        if (differences != 0) Environment.ExitCode = 1;
    }
    private static ScanSessionResult Export(Counters counters,string? failure,int duplicateThreshold)
    {
        // The short warehouse has 45 distinct items. At level 15 each item
        // has four visible stats and eight rolls. Larger scenes repeat this
        // pattern at different positions, never in adjacent cells.
        string[] sets = ["自由蓝调","震星迪斯科","极地重金属","獠牙重金属","激素朋克",
            "混沌重金属","摇摆爵士","雷暴重金属","呼啸沙龙"];
        var guard = new DuplicateGuard(duplicateThreshold);
        var items = new List<DriveDiscExport>();
        foreach (int position in Probe.Captured)
        {
            int attack = 1 + (position - 1) / 9 % 5;
            var item = new DriveDiscExport
            {
                Index = items.Count + 1,
                Name = position switch
                {
                    37 => "流光咏叹",
                    44 => "啄木鸟电音",
                    _ => sets[(position - 1) % sets.Length]
                },
                Slot = 1, Rarity = "S", Level = 15, MaxLevel = 15, MainStat = new() { ["生命值"] = 2200 },
                SubStats = [new() { ["攻击力"] = 19 * attack }, new() { ["防御力"] = 15 * (6 - attack) },
                    new() { ["穿透值"] = 9 }, new() { ["异常精通"] = 9 }]
            };
            if (Probe.Count <= 45) RecoveredDisc.Read(JsonSerializer.SerializeToElement(item),items.Count);
            var cell = new VerifiedInventoryPosition((position - 1) / 9 + 1, (position - 1) % 9 + 1);
            if (!guard.Observe(item, TargetVerificationKind.ChangedText, out var reason, cell))
                throw new InvalidDataException(reason);
            items.Add(item);
        }
        if (items.Count != counters.Completed) throw new InvalidDataException("Count mismatch after duplicate guard.");
        var outcome = ScanOutcome.Decide(failure ?? counters.StopReason,false,failure is null,
            counters.TraversalComplete,counters.Queued,counters.Completed,counters.Failed,0,
            coverageVerified: counters.Inventory.Confirmed == counters.Visited && counters.Visited == counters.Queued + counters.Filtered);
        var result = new ScanSessionResult { Outcome=outcome, Items=items, Visited=counters.Visited,
            Queued=counters.Queued, Completed=counters.Completed, Failed=counters.Failed,
            TerminationCode=outcome.Code, Partial=outcome.Partial };
        if (Probe.Name is "NAV-03-nine" or "NAV-03-seven" or "NAV-03-rebound" or "NAV-05-end" or "NAV-05-near" or "NAV-05-far"
            && Environment.GetEnvironmentVariable("RC32E_HANDOFF") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            var terminal = WebSocketHost.CompletionPayload(result,true);
            using var stream = File.Open(Path.Combine(folder,"nav-"+Probe.Name+".json"), FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(stream, new {items,terminal,expectedCount=Probe.Count});
        }
        return result;
    }
}
#endif
