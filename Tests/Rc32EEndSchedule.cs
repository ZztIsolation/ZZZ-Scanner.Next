#if RC_END_COPY
// Compiled only in Probe-RcEnd.ps1's isolated scanner copy. No production references to these barriers.
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;
using ZZZScannerNext.RegressionTests;
using ZZZScannerNext.Scanning;
using ZZZScannerNext.WebSocket;

static partial class Program
{
    internal static int RunCliFixture() => RunScanOnce([]);
}

internal static class EndSchedule
{
    private static string scenario = "";
    private static TaskCompletionSource second = null!;
    private static bool? accepted;
    public static Func<bool?>? Stop;
    private static bool triggered;
    private static int differences;

    public static void Pending(int index)
    {
        if (index == 2) second.SetResult();
    }

    public static void Barrier(string point)
    {
        if (scenario == point || (scenario == "nav-stop" && point == "before-decision"))
        {
            if (triggered) throw new InvalidOperationException("Stop requested twice");
            triggered = true;
            accepted = Stop!();
        }
    }

    public static void BlockRenameIfRequested(string path)
    {
        if (scenario == "write-failed") Directory.CreateDirectory(path);
    }

    public static void AfterCapture(TaskCompletionSource first)
    {
        if (scenario == "worker-late") first.SetException(new InvalidOperationException("OCR restart failed"));
    }

    public static async Task Produce(BlockingCollection<ScanController.OcrWorkResult> results,
        TaskCompletionSource first, ScanController.Counters counters, CancellationToken producer)
    {
        void Publish(int index) => results.Add(ScanController.OcrWorkResult.Success(index, new DriveDiscExport
        {
            Index = index, Slot = 1, Level = 15, MaxLevel = 15, Rarity = "S",
            Name = index == 1 ? "自由蓝调" : "啄木鸟电音",
            MainStat = new() { ["生命值"] = 2200 }, SubStats = [new() { ["暴击率"] = "2.4%" }]
        }, TargetVerificationKind.ChangedText, position: new(1, index)));

        if (scenario == "before-first")
        {
            Barrier("before-first");
            first.SetResult();
            producer.ThrowIfCancellationRequested();
        }
        counters.Visited = 2;
        counters.ReserveIndex(producer);
        counters.ReserveIndex(producer);
        Publish(2);
        await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (scenario == "worker-late") return;
        if (scenario == "worker-early")
        {
            first.SetException(new InvalidOperationException("OCR restart failed"));
            await Task.Delay(Timeout.Infinite, producer).WaitAsync(TimeSpan.FromSeconds(5));
        }
        if (scenario == "user-early")
        {
            Barrier("user-early");
            first.SetResult();
            producer.ThrowIfCancellationRequested();
        }
        Publish(1);
        first.SetResult();
        if (scenario is "nav" or "nav-stop")
            throw new ScannerFailureException("scan_navigation_failed", "navigation", "interrupted", "retry");
    }

    public static async Task<int> Main(string[] args)
    {
        if (args is not ["--end-copy"]) return 2;
        var root = Path.Combine(AppContext.BaseDirectory, "offline-results");
        foreach (var name in new[] { "normal", "worker-early", "worker-late", "user-early", "nav", "nav-stop",
            "before-first", "before-decision", "temp-open", "before-move", "after-move", "before-ws-check", "after-ws-check",
            "write-failed" })
        {
            foreach (var channel in new[] { "cli", "web" })
            {
                if (channel == "cli" && name.EndsWith("-ws-check", StringComparison.Ordinal)) continue;
                var folder = Path.Combine(root, name, channel);
                Environment.SetEnvironmentVariable("ZZZ_SCANNER_OUTPUT_ROOT", folder);
                scenario = name;
                second = new(TaskCreationOptions.RunContinuationsAsynchronously);
                accepted = null;
                triggered = false;
                WebResult? web = null;
                int? exit = null;
                if (channel == "cli")
                {
                    var stdout = Console.Out;
                    var stderr = Console.Error;
                    try
                    {
                        Console.SetOut(TextWriter.Null);
                        Console.SetError(TextWriter.Null);
                        exit = Program.RunCliFixture();
                    }
                    finally { Console.SetOut(stdout); Console.SetError(stderr); }
                }
                else web = await RunWeb();
                var dir = Directory.GetDirectories(folder).Single();
                // The CLI has returned or the socket has received its last message.
                // The scanner must already have flushed and released its files.
                foreach (var file in new[] { "scan.log", "resource.csv" })
                    using (File.Open(Path.Combine(dir, file), FileMode.Open, FileAccess.Read, FileShare.None)) { }
                var samples = File.ReadAllLines(Path.Combine(dir, "resource.csv"));
                if (samples.Length < 3) throw new InvalidDataException("Missing final resource sample");
                var final = samples[^1].Split(',');
                if (scenario == "normal" && (final[13] != "2" || final[14] != "2" || final[16] != "0"))
                    throw new InvalidDataException("Counters sampled before ordered completion");
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                Console.WriteLine($"POST_TERMINAL {scenario}/{channel} handles={process.HandleCount} working={process.WorkingSet64} private={process.PrivateMemorySize64}");
                if (scenario == "write-failed") ReportWriteFailure(dir, channel, web, exit);
                else Report(dir, channel, web, exit);
            }
        }
        Console.WriteLine($"END-01/02 differences={differences}");
        return differences == 0 ? 0 : 1;
    }

    private sealed record WebResult(string Code, DriveDiscExport[] Items);

    private static async Task<WebResult> RunWeb()
    {
        var type = typeof(WebSocketHost);
        var payload = JsonSerializer.Deserialize("""{"processName":"OfflineEndFixture","stopAtNonLevel15":false,"resultDelivery":"stream-items-v1"}""",
            type.GetNestedType("ScanRequestPayload", BindingFlags.NonPublic)!, JsonDefaults.Read)!;
        var decision = new WebSocketHost.ScanDecision();
        using var host = new WebSocketHost(ScanProfileFile.Load(), WikiData.Load(), 12345);
        using var socket = new EndSocket();
        using var gate = new SemaphoreSlim(1, 1);
        using var token = new CancellationTokenSource();
        Stop = () =>
        {
            if (!decision.TryStop()) return false;
            token.Cancel();
            return true;
        };
        var run = type.GetMethod("RunScanAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await ((Task)run.Invoke(host, [socket, gate, payload, decision, token.Token, CancellationToken.None])!)
            .WaitAsync(TimeSpan.FromSeconds(15));
        Stop = null;
        var message = socket.Terminals.Single();
        if (!socket.TerminalIsLast) throw new InvalidDataException("Messages after terminal");
        var stream = socket.Items.Select(item => item.Deserialize<DriveDiscExport>(JsonDefaults.Read)!).ToArray();
        var data = EndSocket.Data(message);
        if (EndSocket.Command(message) == "scan_error")
        {
            var code = data.GetProperty("code").GetString()!;
            if (data.GetProperty("phase").GetString() != "scan" || code == "full" ||
                (data.TryGetProperty("eligibleForRemoveMissing", out var eligible) && eligible.GetBoolean()))
                throw new InvalidDataException("Invalid failure terminal");
            return new(code, stream);
        }
        if (data.GetProperty("resultDelivery").GetString() != "stream-items-v1" ||
            data.GetProperty("status").GetString() != "completed" ||
            data.GetProperty("itemCount").GetInt32() != stream.Length ||
            data.GetProperty("completed").GetInt32() != stream.Length ||
            data.GetProperty("visited").GetInt32() != 2 || data.GetProperty("queued").GetInt32() != 2 ||
            data.GetProperty("failed").GetInt32() != 0 || data.GetProperty("partial").GetBoolean() ||
            !data.GetProperty("inventoryComplete").GetBoolean() || !data.GetProperty("taskComplete").GetBoolean() ||
            !data.GetProperty("traversalComplete").GetBoolean() || !data.GetProperty("eligibleForRemoveMissing").GetBoolean() ||
            Path.GetFileName(data.GetProperty("exportFile").GetString()) != "export.json")
            throw new InvalidDataException("Unexpected completion counts or coverage");
        return new("full", stream);
    }

    private static string VerifyCommit(string dir, DriveDiscExport[] records, WebResult? web)
    {
        var journal = Path.Combine(dir, ScanCheckpoint.JournalName);
        var committed = File.Exists(journal)
            ? File.ReadLines(journal).Select(line => JsonSerializer.Deserialize<DriveDiscExport>(line, JsonDefaults.Read)!).ToArray()
            : Array.Empty<DriveDiscExport>();
        string Normalize(DriveDiscExport[] discs) => JsonSerializer.Serialize(discs, JsonDefaults.Wire);
        var content = Normalize(records);
        if (Normalize(committed) != content || (web != null && Normalize(web.Items) != content))
            throw new InvalidDataException("Journal, export and streamed items disagree");
        foreach (var disc in records)
            if ((disc.Index, disc.Name) is not ((1, "自由蓝调") or (2, "啄木鸟电音")))
                throw new InvalidDataException("Unexpected disc identity");
        var index = string.Join(",", records.Select(item => item.Index));
        var log = File.ReadAllText(Path.Combine(dir, "scan.log"));
        var positions = Regex.Matches(log, @"ITEM_POSITION_VERIFIED: index=(\d+), logicalRow=1, column=\1,")
            .Select(m => m.Groups[1].Value);
        if (string.Join(",", positions) != index) throw new InvalidDataException("Position trace disagrees with export");
        return index;
    }

    private static void ReportWriteFailure(string dir, string channel, WebResult? web, int? exit)
    {
        if (!Directory.Exists(Path.Combine(dir, "export.json"))) throw new Exception("Missing rename blocker");
        var cli = exit.HasValue ? JsonSerializer.Deserialize<ScanRunResult>(
            File.ReadAllText(Path.Combine(dir, "scan-once-result.json")), JsonDefaults.Read) : null;
        var file = ScanCheckpoint.Recover(dir, out _);
        var recovered = JsonSerializer.Deserialize<DriveDiscExport[]>(File.ReadAllText(file), JsonDefaults.Read)!;
        var tempLeft = Directory.GetFiles(dir, "*.tmp").Length;
        var summaryPath = Path.Combine(dir, "scan-summary.json");
        var status = File.Exists(summaryPath)
            ? JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(summaryPath)).GetProperty("status").GetString()
            : "none";
        var items = VerifyCommit(dir, recovered, web);
        var matches = status != "completed" && tempLeft == 0 && items == "1,2" &&
            (cli is null ? web!.Code == "export_failed" : cli.Status == "failed" && !cli.Success &&
                cli.TerminationCode == "export_failed" && cli.ExportFile == "" && exit == 1);
        if (!matches) differences++;
        Console.WriteLine($"END-02 write-failed/{channel} expected=failure[1,2] actual={status} recovered=[{items}] temp={tempLeft} " +
            $"terminal={(cli is null ? web!.Code : $"{cli.Status}/{cli.TerminationCode}/{exit}")} match={matches}");
    }

    private static void Report(string dir, string channel, WebResult? web, int? exit)
    {
        JsonElement Read(string file) => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(dir, file)));
        var summary = Read("scan-summary.json");
        string Field(string key) => summary.GetProperty(key).ToString();
        var cli = exit.HasValue ? Read("scan-once-result.json").Deserialize<ScanRunResult>(JsonDefaults.Read) : null;
        var file = Field("exportFile");
        var records = Read(file).Deserialize<DriveDiscExport[]>(JsonDefaults.Read)!;
        var items = VerifyCommit(dir, records, web);
        if (Directory.GetFiles(dir, "*.tmp").Length != 0) throw new Exception("Unexpected staged file");
        if (items != "")
        {
            var recovered = ScanCheckpoint.Recover(dir, out _);
            if (File.ReadAllText(recovered) != File.ReadAllText(Path.Combine(dir, file))) throw new Exception("Recovery mismatch");
        }
        var worker = scenario.StartsWith("worker-");
        var stop = scenario is "user-early" or "nav-stop" or "before-decision" or "before-first";
        var injected = stop || scenario is "temp-open" or "before-move" or "after-move" or "before-ws-check" or "after-ws-check";
        if (injected != triggered) throw new Exception("Requested schedule did not run");
        var expected = worker ? "ocr_worker_failed" : scenario == "nav" ? "scan_navigation_failed" :
            stop ? "scan_cancelled" : "full";
        var expectedItems = worker ? "2" : scenario is "user-early" or "before-first" ? "" : "1,2";
        var expectedStatus = expected == "full" ? "completed" : stop ? "canceled" : "failed";
        var code = expected == "full" ? "" : expected;
        var matches = items == expectedItems && Field("status") == expectedStatus && Field("terminationCode") == code
            && FieldInt("items") == records.Length && FieldInt("Completed") == records.Length
            && FieldInt("Visited") == (scenario == "before-first" ? 0 : 2) && FieldInt("Queued") == FieldInt("Visited")
            && FieldInt("Failed") == 0
            && Field("Missing") == (worker ? "1" : "0") && Field("uncommitted") == (scenario == "user-early" ? "2" : "0")
            && Field("InventoryComplete") == (expected == "full").ToString()
            && Field("TaskComplete") == (expected == "full").ToString()
            && file == (expected == "full" ? "export.json" : "export.partial.json")
            && (cli is null ? web!.Code == expected : cli.TerminationCode == code && cli.Status == expectedStatus &&
                cli.Success == (expected == "full") && cli.TaskComplete == cli.Success && cli.Partial != cli.Success &&
                cli.Completed == records.Length && cli.Queued == FieldInt("Queued") && cli.Visited == FieldInt("Visited") &&
                Path.GetFileName(cli.ExportFile) == file && cli.Items == FieldInt("items") &&
                exit == (expected == "full" ? 0 : stop ? 130 : 1))
            && (cli is not null || !injected || accepted == stop);
        int FieldInt(string key) => summary.GetProperty(key).GetInt32();
        if (!matches) differences++;
        Console.WriteLine($"END-{(worker || scenario is "user-early" or "normal" ? "01" : "02")} {scenario}/{channel} " +
            $"expected={expected}[{expectedItems}] actual={Field("status")}/{Field("terminationCode")} file={file}[{items}] " +
            $"missing={Field("Missing")} uncommitted={Field("uncommitted")} coverage={Field("InventoryComplete")} accepted={accepted?.ToString() ?? "n/a"} " +
            $"terminal={(cli is null ? web!.Code : $"{cli.Status}/{cli.TerminationCode}/{exit}")} match={matches}");
    }
}
#endif
