using System.Collections.Concurrent;
using System.Diagnostics;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    // Hold the first result back. The other lane emits a distinct, realistically sized
    // diagnostic for every failure. A bounded result queue alone cannot bound the sorter.
    private static async Task ProbeResources()
    {
        for (int cycle = 0; cycle < 12; cycle++)
        {
            using (var engine = new ScanController.OcrWorkerEngine(1))
                AssertTrue(!ReferenceEquals(engine.Recognizer, engine.Rebuild()));
            await WithRc21Dir(dir => ExerciseBacklog(dir, cycle).GetAwaiter().GetResult());
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"cycle={cycle} handles={process.HandleCount} working={process.WorkingSet64} private={process.PrivateMemorySize64}");
        }
    }

    private static async Task ExerciseBacklog(string dir, int cycle)
    {
        const int capacity = 48, total = 240, bytes = 102400;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var output = new BlockingCollection<ScanController.OcrWorkResult>(capacity);
        using var log = new ScanController.ScanLog(Path.Combine(dir, "scan.log"));
        using var outstanding = new SemaphoreSlim(capacity, capacity);
        var counters = new ScanController.Counters { UserCancellation = stop.Token, Outstanding = outstanding };
        var items = new ConcurrentBag<DriveDiscExport>();
        var consumer = Task.Run(() => ScanController.ConsumeOcrResults(output, items, counters, dir,
            new Progress<ScanProgress>(), log, new DuplicateGuard(9), new ScanOptions { StopAtNonLevel15 = false }, stop));
        var images = new List<WeakReference<byte[]>>();
        int Reserve() => counters.ReserveIndex(stop.Token);
        int first = Reserve();
        void PublishFailure()
        {
            int index = Reserve();
            var data = new byte[bytes];
            images.Add(new(data));
            output.Add(ScanController.OcrWorkResult.Failure(index, TargetVerificationKind.ChangedText,
                "example", "example", new((index-1)/9+1,(index-1)%9+1)) with { FailureImage = data }, timeout.Token);
        }

        bool cancel = cycle % 4 != 0;
        while (counters.Queued < capacity) PublishFailure();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var producer = Task.Run(() =>
        {
            started.SetResult();
            while (counters.Queued < total) PublishFailure();
        }, stop.Token);
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            AssertTrue(SpinWait.SpinUntil(() => output.Count == 0, 3000));
            AssertTrue(!producer.IsCompleted && outstanding.CurrentCount == 0);
            GC.Collect();
            int retained = images.Count(x => x.TryGetTarget(out _));
            Console.WriteLine($"blocked cycle={cycle} retained={retained} bytes={retained * bytes} queued={counters.Queued}");
            AssertEqual(capacity - 1, retained);
            AssertEqual(capacity, counters.Queued);
            AssertEqual(0, counters.Failed);
            if (cancel) stop.Cancel();
            else output.Add(ScanController.OcrWorkResult.Success(first, SampleDisc(first),
                TargetVerificationKind.ChangedText, position: new(1,1)), timeout.Token);
        }
        finally
        {
            try { await producer.WaitAsync(timeout.Token); }
            catch (OperationCanceledException) when (cancel && !timeout.IsCancellationRequested) { }
            finally
            {
                output.CompleteAdding();
                await consumer.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        timeout.Token.ThrowIfCancellationRequested();
        if (cancel)
        {
            AssertTrue(producer.IsCanceled && items.IsEmpty && counters.Failed == 0 && counters.Queued == capacity);
        }
        else
        {
            AssertEqual(total - 1, counters.Failed);
            AssertEqual(first, items.Single().Index);
            AssertEqual(capacity, outstanding.CurrentCount);
            AssertEqual(0, counters.Missing);
            AssertEqual(total - 1, Directory.GetFiles(Path.Combine(dir,"failed-items"), "*.png").Length);
        }
    }
}
