using System.Reflection;
using System.Text.Json;
using ZZZScannerNext.Core;
using ZZZScannerNext.Scanning;
using Helper = ZZZScannerHelper.Program;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    // END-01/02 need the instrumented scanner copy built by Probe-RcEnd.ps1.
    private static void ProbeEnd()
    {
        WithRc21Dir(dir =>
        {
            const string dataKey = "ZZZ_SCANNER_DATA_ROOT";
            const string captureKey = "ZZZ_CAPTURE_DATA_ROOT";
            var previousData = Environment.GetEnvironmentVariable(dataKey);
            var previousCapture = Environment.GetEnvironmentVariable(captureKey);
            try
            {
                Environment.SetEnvironmentVariable(dataKey, Path.Combine(dir, "helper-data"));
                Environment.SetEnvironmentVariable(captureKey, Path.Combine(dir, "capture-data"));
                foreach (var terminal in new[] { "scan_complete", "scan_error" })
                foreach (var timing in new[] { "delivered", "blocked-exit", "closed" })
                    ProbeHelperDelivery(terminal, timing).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                ProbeHelperDelivery("none", "before-terminal").WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            }
            finally
            {
                Environment.SetEnvironmentVariable(dataKey, previousData);
                Environment.SetEnvironmentVariable(captureKey, previousCapture);
            }
        }).GetAwaiter().GetResult();

        foreach (var (scenario, expected) in new (string, string)[]
        {
            ("journal-only", "journal"), ("snapshot-only", "snapshot"),
            ("torn-tail", "journal"), ("bad-line", "snapshot"), ("bad-snapshot", "journal"),
            ("conflict", "reject"), ("conflict-torn-tail", "reject"),
            ("conflict-bad-line", "reject"), ("conflict-bad-snapshot", "reject"),
            ("truncated", "journal"), ("conflict-truncated", "reject"),
            ("both-bad", "reject")
        })
            WithRc21Dir(dir => ProbeRecoveryConflict(dir, scenario, expected)).GetAwaiter().GetResult();
    }

    private static async Task ProbeHelperDelivery(string terminal, string timing)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(Helper).GetNestedType("BrowserSession", BindingFlags.NonPublic)!;
        using var server = new Helper.HelperServer(null);
        using var browser = new EndSocket();
        await using var session = (IAsyncDisposable)Activator.CreateInstance(type, [server, browser])!;
        var gate = (SemaphoreSlim)type.GetField("_browserSendGate", flags)!.GetValue(session)!;
        var activity = (Helper.ScanActivityGate)type.GetField("_scanActivity", flags)!.GetValue(session)!;
        Task Invoke(string method, object arg, CancellationToken ct) =>
            (Task)type.GetMethod(method, flags)!.Invoke(session, [arg, ct])!;
        type.GetMethod("StartOcrScan", flags)!.Invoke(session, null);
        AssertTrue(server.IsOcrScanActive);
        if (timing == "closed") browser.Abort();
        if (timing == "blocked-exit") await gate.WaitAsync();
        var exit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? forward = null;
        async Task Pump(CancellationToken ct)
        {
            if (timing != "before-terminal")
            {
                forward = Invoke("ForwardScannerMessageAsync", JsonSerializer.Serialize(new { Cmd = terminal }), ct);
                reached.SetResult();
                await forward;
            }
            else reached.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }

        bool stopped = false;
        var supervisor = Helper.RunScannerSupervisorAsync(Pump, _ => exit.Task,
            _ => throw new InvalidOperationException("Unexpected pump-first exit"),
            () => false, () => stopped = true,
            (code, ct) => Invoke("ScannerExitedAsync", code, ct),
            (_, _) => throw new InvalidOperationException("Unexpected pump error"),
            ex => throw new InvalidOperationException("Unexpected fault", ex), CancellationToken.None);
        await reached.Task;
        var activeAtExit = activity.IsActive;
        if (timing == "blocked-exit" && forward!.IsCompleted) throw new InvalidOperationException("Send was not blocked");
        if (timing == "delivered") await forward!;
        exit.SetResult(11);
        // Normally the supervisor cancels the in-flight send. A future implementation
        // may instead drain it before exiting, so never wait indefinitely while holding the gate.
        if (timing == "blocked-exit")
        {
            try { await forward!.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) { }
            catch (TimeoutException) when (!forward!.IsCompleted) { }
            finally { gate.Release(); }
        }
        await supervisor;
        AssertTrue(stopped);
        AssertTrue(!server.IsOcrScanActive);
        var observed = browser.Terminals.Select(EndSocket.Command).ToArray();
        var expected = timing switch
        {
            "closed" => "disconnected",
            "before-terminal" => "scan_error",
            "blocked-exit" => "one-terminal-or-disconnect",
            _ => terminal
        };
        var disconnected = browser.State is System.Net.WebSockets.WebSocketState.Aborted
            or System.Net.WebSockets.WebSocketState.Closed or System.Net.WebSockets.WebSocketState.CloseSent;
        var matches = timing switch
        {
            "closed" => disconnected && observed.Length == 0,
            "blocked-exit" => observed.Length == 0 ? disconnected :
                observed.Length == 1 && (observed[0] == terminal || observed[0] == "scan_error"),
            _ => observed.Length == 1 && observed.Single() == expected
        };
        // Frozen Helper 1.4.0 clears OCR scan activity before awaiting _browserSendGate,
        // so blocked-exit reproduces END-03 honestly rather than faking a pass.
        var knownFrozenHelperDefect = Helper.HelperVersion == "1.4.0"
            && timing == "blocked-exit"
            && !matches
            && observed.Length == 0
            && browser.State == System.Net.WebSockets.WebSocketState.Open
            && !activeAtExit;
        if (!matches) Environment.ExitCode = 1;
        Console.WriteLine($"END-03 {terminal}/{timing} expected={expected} actual=[{string.Join(",", observed)}] " +
            $"activeAtExit={activeAtExit} serverActiveAfter={server.IsOcrScanActive} helperVersion={Helper.HelperVersion} " +
            $"knownFrozenHelperDefect={knownFrozenHelperDefect} socket={browser.State} match={matches}");
    }

    private static void ProbeRecoveryConflict(string dir, string scenario, string expected)
    {
        var journal = Path.Combine(dir, ScanCheckpoint.JournalName);
        var snapshot = Path.Combine(dir, ScanCheckpoint.SnapshotName);
        var record = SampleDisc(1);
        var alternate = SampleDisc(1);
        var conflict = scenario.StartsWith("conflict", StringComparison.Ordinal);
        if (conflict) alternate.Name = "自由蓝调";
        var tail = scenario switch
        {
            "torn-tail" or "conflict-torn-tail" => "{",
            "bad-line" or "conflict-bad-line" or "both-bad" => "{\n",
            _ => ""
        };
        if (scenario != "snapshot-only")
            File.WriteAllText(journal, JsonSerializer.Serialize(record, JsonDefaults.Wire) + "\n" + tail);
        if (scenario is "bad-snapshot" or "conflict-bad-snapshot" or "both-bad")
            File.WriteAllText(snapshot, $"[{JsonSerializer.Serialize(alternate, JsonDefaults.Wire)},{{}}]");
        else if (scenario != "journal-only") ScanCheckpoint.SaveAtomic(snapshot, [alternate]);

        if (conflict)
        {
            var a = RecoveredDisc.Read(JsonSerializer.Deserialize<JsonElement>(File.ReadLines(journal).First()), 0);
            var b = RecoveredDisc.Read(JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(snapshot))[0], 0);
            AssertTrue(a.Index == 1 && b.Index == a.Index && a.Name != b.Name, "Missing same-index conflict");
        }
        if (scenario.EndsWith("truncated", StringComparison.Ordinal))
            File.WriteAllText(snapshot, $"[{JsonSerializer.Serialize(alternate, JsonDefaults.Wire)},{{");
        var original = Directory.GetFiles(dir).ToDictionary(file => file, File.ReadAllBytes);
        string observed;
        try
        {
            var export = ScanCheckpoint.Recover(dir, out var source);
            observed = source switch
            {
                ScanCheckpoint.JournalName => "journal",
                ScanCheckpoint.SnapshotName => "snapshot",
                _ => throw new InvalidDataException("Unknown recovery source")
            };
            var item = observed == "journal" ? record : alternate;
            AssertEqual(JsonSerializer.Serialize(new[] { item }, JsonDefaults.Write), File.ReadAllText(export));
        }
        catch (InvalidDataException) when (!File.Exists(Path.Combine(dir, "export.recovered.partial.json")))
        {
            observed = "reject";
        }
        foreach (var (file, bytes) in original) AssertTrue(File.ReadAllBytes(file).SequenceEqual(bytes));
        if (observed != expected) Environment.ExitCode = 1;
        Console.WriteLine($"END-05 {scenario} proposed={expected} actual={observed} match={observed == expected}");
    }
}
