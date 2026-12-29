#if SCANNER_202_OBSERVE
using System.Text.Json;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static class NavigationShadowReplay202
{
    private static void Check(bool value, string reason)
    {
        if (!value) throw new InvalidDataException(reason);
    }

    private static SelectionAnchorObservation Anchor(int row, int column = 9) =>
        new(SelectionAnchorVerdict.Unique, row, column, 100, 5, [], 0);

    private static ObservedScroll202 Start(NavigationObservation202Sink sink, int iteration = 1, bool coverage = true)
    {
        var action = sink.Begin(iteration, 40, default)!;
        if (coverage) action.RecordCoverage(new HashSet<int> {40,41,42});
        action.Start(1, true, 3, 10, Anchor(3), "fixture");
        action.Wheel(1, 1, -120, 0, true);
        return action;
    }

    private static void Add(ObservedScroll202 action, int? rows, int? thumb = null, int tick = 1,
        int column = 9, int generation = 3, long? frame = null)
    {
        int n = action.Samples.Count + 1;
        // Deliberately disagree with the measured evidence. Legacy scores are diagnostic only.
        var grid = RowAdvanceEvaluator.Evaluate(0, 80, 70, 0);
        action.Record("Release", tick, n, n * 25, frame ?? 10 + n, generation,
            new(grid, 0), Anchor(3 - (rows ?? 0), column), thumb, grid);
        if (action.Samples.Count == n && rows.HasValue)
            action.Samples[^1].Pending = Task.FromResult<GridEvidence202?>(
                new(145, .5, .5, rows * 145, rows, false, [60, 2, 58]));
    }

    private static void End(ObservedScroll202 action, int rows)
    {
        var result = rows == 0 ? ScanController.ScrollRowsResult.Fail("fixture") :
            ScanController.ScrollRowsResult.Ok("fixture", rows, proof: RowShiftProof.Anchor);
        action.Complete(result, rows != 0, 40 + rows);
        action.Dispose();
    }

    private static JsonElement Export(NavigationObservation202Sink sink, string path, bool complete = true)
    {
        Directory.CreateDirectory(path);
        Check(sink.ExportToDirectory(path, "fixture", 100), "export");
        var file = Path.Combine(path, NavigationObservation202Sink.ObservationFileName);
        var bytes = File.ReadAllBytes(file);
        Check(!sink.ExportToDirectory(path, "again", 200) && bytes.SequenceEqual(File.ReadAllBytes(file)), "overwrite");
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        Check(root.GetProperty("complete").GetBoolean() == complete &&
            root.GetProperty("buildStamp").GetString() == NavigationObservation202Sink.BuildStamp, "health " + path);
        return root.Clone();
    }

    private static Dictionary<string,int> Controls(string output)
    {
        var totals = new Dictionary<string,int>();
        foreach (var (rows, legacy, expected) in new (int?, int, string)[]
        {
            (1,1,"both_accepted"), (2,2,"both_accepted"), (1,0,"shadow_only"), (1,2,"different_rows"),
            (0,1,"old_only"), (0,0,"both_stopped"), (null,1,"insufficient_evidence")
        })
        foreach (var thumb in new int?[] { null, -8, 0, 1, 2, 3, 5, 6, 220 })
        {
            var action = Start(new());
            Add(action, rows, thumb);
            Add(action, rows, thumb);
            End(action, legacy);
            action.Resolve(false);
            Check(action.Comparison == expected, $"{rows}/{legacy}: {action.Comparison}");
            totals[expected] = totals.GetValueOrDefault(expected) + 1;
        }
        var sink = new NavigationObservation202Sink();
        var first = Start(sink);
        Add(first, 1);
        Add(first, 1);
        Add(first, 0);
        End(first, 0);
        var later = Start(sink, 2);
        Add(later, 1);
        Add(later, 1);
        End(later, 1);
        Export(sink, Path.Combine(output, "fork"));
        Check(first.Comparison == "shadow_only" && first.DecisionIndex == 1 &&
            first.Samples[^1].Shadow == null && later.Comparison == "after_fork" &&
            later.Samples.All(s => s.Shadow == null), "post-fork inference");

        foreach (var kind in new[] { "retry", "generation", "duplicate", "column", "conflict", "gap" })
        {
            var action = Start(new());
            Add(action, 1);
            if (kind == "retry") action.Wheel(2, 1, -120, 30, true);
            Add(action, kind == "conflict" ? 2 : kind == "gap" ? null : 1,
                tick: kind == "retry" ? 2 : 1, column: kind == "column" ? 8 : 9,
                generation: kind == "generation" ? 4 : 3, frame: kind == "duplicate" ? 11 : 12);
            End(action, 1);
            action.Resolve(false);
            Check(action.Comparison is "old_only" or "insufficient_evidence", kind);
        }
        foreach (string kind in new[]{"missing","first-row","reversal"})
        {
            var action = Start(new(),coverage:kind=="reversal");
            if(kind=="first-row") action.RecordCoverage(new HashSet<int>{40});
            if(kind=="reversal")
            {
                var grid = RowAdvanceEvaluator.Evaluate(0,80,70,0);
                foreach(int row in new[]{2,1})
                    action.Record("Settle",1,3-row,10*(3-row),13-row,3,new(grid,0),Anchor(row),null,grid);
            }
            Add(action,1);
            Add(action,1);
            End(action,1);
            action.Resolve(false);
            Check(action.Samples.All(s=>s.Shadow?.Action!=NavigationAction202.Commit),kind);
        }
        var invalid = new NavigationObservation202Sink();
        var bad = Start(invalid);
        Add(bad, 1);
        Add(bad, 1);
        bad.Complete(ScanController.ScrollRowsResult.Ok("fixture", 1), true, 42);
        Export(invalid, Path.Combine(output, "wrong-top"), false);
        Check(bad.Comparison == "insufficient_evidence", "bad top accepted");
        var capped = new NavigationObservation202Sink(maxScrolls: 1, maxSamples: 1);
        var limited = Start(capped);
        Add(limited, 1);
        Add(limited, 1);
        End(limited, 1);
        Check(capped.Begin(2, 41, default) == null, "scroll overflow");
        var health = Export(capped, Path.Combine(output, "overflow"), false);
        Check(health.GetProperty("droppedScrolls").GetInt32() == 1 &&
            health.GetProperty("droppedSamples").GetInt32() == 1, "drop counts");
        var limitedBytes = new NavigationObservation202Sink { ByteLimit = 4 };
        using var image = new BitmapCapturedFrame(new System.Drawing.Bitmap(2, 2), "fixture");
        Check(limitedBytes.Submit<object>(image, _ => new object()) == null, "byte budget");
        var lost = Start(limitedBytes);
        Add(lost, 1);
        Add(lost, 1);
        End(lost, 1);
        var incomplete = Export(limitedBytes, Path.Combine(output, "drop-measurement"), false);
        Check(incomplete.GetProperty("droppedMeasurements").GetInt32() == 1 &&
            incomplete.GetProperty("errors").GetInt32() == 0 &&
            lost.Comparison == "insufficient_evidence" && lost.Samples.All(s => s.Shadow == null),
            "measurement loss treated as valid evidence");
        return totals;
    }

    internal static async Task<int> Run(string output)
    {
        VisionReplay202.SelfTest();
        if (Directory.Exists(output)) throw new IOException("Choose a fresh output directory");
        Directory.CreateDirectory(output);
        string key = NavigationObservation202Sink.TraceEnvVarName;
        var saved = Environment.GetEnvironmentVariable(key);
        try
        {
            foreach (var flag in new string?[] { null, "0", "true", "legacy", "1" })
            {
                Environment.SetEnvironmentVariable(key, flag);
                Check(NavigationObservation202Sink.TryCreateFromEnvironment()?.CompareEnabled ==
                    (flag == "1" ? true : flag == "legacy" ? false : (bool?)null), "mode");
            }
        }
        finally { Environment.SetEnvironmentVariable(key, saved); }

        var controls = Controls(output);
        var runs = new List<object>();
        foreach (var (id, travel, actual) in new[] { ("one",4,1), ("shift",1,0), ("tiny",1,0), ("zero",0,0),
            ("motion-tiny",1,0), ("motion-zero",0,0), ("motion-normal",4,1),
            ("double",12,2), ("reset",4,1), ("rebound",4,0), ("cancel",4,0), ("late",4,1) })
        {
            byte[]? reference = null, calls = null;
            foreach (var mode in new[] { "off", "legacy", "shadow", "fault" })
            {
                if (mode == "fault" && id != "one") continue;
                var path = Path.Combine(output, mode);
                var sink = mode switch
                {
                    "off" => null,
                    "fault" => new NavigationObservation202Sink { FaultOnMeasure = () => throw new InvalidOperationException() },
                    _ => new NavigationObservation202Sink(compare: mode == "shadow")
                };
                await NavigationReplay202.PixelCase(path, id, travel, actual, id == "late" ? 220 : id.StartsWith("motion-") ? 80 : 0,
                    id == "rebound", id == "cancel", id == "reset" ? 61 : int.MaxValue,
                    observer: sink, alignment: mode != "off");
                var directory = Path.Combine(path, id);
                var trace = File.ReadAllBytes(Path.Combine(directory, "actions.json"));
                var deviceCalls = File.ReadAllBytes(Path.Combine(directory, "calls.txt"));
                calls ??= deviceCalls;
                Check(calls.SequenceEqual(deviceCalls), "device calls changed " + id);
                reference ??= trace;
                Check(reference.SequenceEqual(trace), "observer changed device trace " + id);
                if (sink == null)
                {
                    Check(!File.Exists(Path.Combine(directory, "navigation-202.alignment.json")), "off recorded");
                    continue;
                }
                var report = Export(sink, directory, mode != "fault");
                var scroll = report.GetProperty("scrolls")[0];
                Check(scroll.GetProperty("Inputs").GetArrayLength() == 1 &&
                    scroll.GetProperty("ActualRows").GetInt32() == actual, "actual dispatch or rows");
                string? comparison = scroll.GetProperty("Comparison").GetString();
                var samples = scroll.GetProperty("Samples").EnumerateArray().ToArray();
                if (mode == "legacy") Check(comparison == "legacy_only" &&
                    samples.All(s => s.GetProperty("Shadow").ValueKind == JsonValueKind.Null), "legacy ran C3");
                if (mode == "shadow")
                {
                    Console.WriteLine($"C4 {id}: {comparison}");
                    if (id.StartsWith("motion-", StringComparison.Ordinal))
                    {
                        Check(comparison == (actual == 1 ? "both_accepted" : "shadow_only"), id);
                        int decision = scroll.GetProperty("DecisionIndex").GetInt32();
                        Check(scroll.GetProperty("Motion").GetProperty("Status").GetString() == "one_row" &&
                            samples[decision].GetProperty("Shadow").GetProperty("Rows").GetInt32() == 1 &&
                            samples[decision].GetProperty("Sample").GetInt32() == 2 &&
                            samples.Skip(decision - 1).Take(2).All(s =>
                                s.GetProperty("ObservationReason").GetString() == "motion_cross_check") &&
                            samples.Skip(decision + 1).All(s =>
                                s.GetProperty("Shadow").ValueKind == JsonValueKind.Null), "motion evidence " + id);
                    }
                    if (id is "shift" or "double")
                    {
                        Check(comparison == (id == "shift" ? "shadow_only" : "both_accepted"), id);
                        var shadow = samples[scroll.GetProperty("DecisionIndex").GetInt32()].GetProperty("Shadow");
                        Check(shadow.GetProperty("Rows").GetInt32() == (id == "shift" ? 1 : 2), "known shift");
                        Check(scroll.GetProperty("FirstPendingRow").GetInt32() == 4, "first pending");
                    }
                    if (id is "cancel" or "reset" or "rebound")
                        Check(comparison is "insufficient_evidence" or "both_stopped", id);
                    if (id is "one" or "tiny" or "zero" or "late")
                    {
                        Check(comparison == (actual==1 ? "both_accepted" : "shadow_only"), "distributed overlap " + id);
                        Check(samples.Any(s => s.GetProperty("ObservationReason").GetString()=="distributed_overlap"), "no overlap " + id);
                        Check(samples.Any(s => s.GetProperty("Vision") is { ValueKind: JsonValueKind.Object } vision &&
                            vision.GetProperty("ContentConflict").GetBoolean()), "C2 missing " + id);
                    }
                }
                runs.Add(new { mode, id, comparison, actual, samples = samples.Length,
                    copyMs = report.GetProperty("copyMs"), workerMs = report.GetProperty("workerMs") });
            }
        }
        File.WriteAllText(Path.Combine(output, "navigation-202.c4-shadow.json"),
            JsonSerializer.Serialize(new { Candidate = NavigationObservation202Sink.BuildStamp,
                ProductionInput = false, controls, runs, Result = "PASS" }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("PASS C4 replay, fork isolation and observer controls");
        return 0;
    }
}
#endif
