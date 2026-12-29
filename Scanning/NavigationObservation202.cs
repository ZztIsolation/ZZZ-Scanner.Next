#if SCANNER_202_OBSERVE
using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using System.Text.Json.Serialization;
using static ZZZScannerNext.Scanning.NavigationVision202;

namespace ZZZScannerNext.Scanning;

// Only the overlap traversal supplies a scope. The observer has no input or capture interface.
internal sealed class NavigationObservation202Sink(bool compare = true, int maxScrolls = 512, int maxSamples = 384)
{
    internal const string BuildStamp = "2.0.2-c4-grid-observe";
    internal const string TraceEnvVarName = "ZZZ_SCANNER_C4_SHADOW";
    internal const string ObservationFileName = "navigation-202-shadow.json";
    internal static NavigationObservation202Sink? TryCreateFromEnvironment() =>
        Environment.GetEnvironmentVariable(TraceEnvVarName) switch
        {
            "legacy" => new(false),
            "1" => new(),
            _ => null
        };

    private readonly List<ObservedScroll202> scrolls = [];
    // Reserve room for one whole burst, including a baseline recheck, but
    // cap total BGRA storage independently of display size.
    private const int MaxPending = NavigationMotion202.MaxFrames + NavigationRecovery202.DefaultMaxSamples + 4;
    private const long MaxBytes = 160L * 1024 * 1024;
    internal long ByteLimit { get; init; } = MaxBytes;
    private readonly ConcurrentExclusiveSchedulerPair measurementQueue = new(TaskScheduler.Default, 2);
    private int droppedScrolls, pending, errors, droppedMeasurements;
    private long reservedBytes, peakBytes;
    private readonly List<Task> workers = [];
    private long copyTicks, workerTicks;
    internal bool CompareEnabled => compare;
    internal int SampleLimit { get; } = Math.Clamp(maxSamples, 1, 512);
    internal Action? FaultOnMeasure { get; init; }
    internal void Error() => Interlocked.Increment(ref errors);

    internal ObservedScroll202? Begin(int iteration, int top, CancellationToken token)
    {
        if (scrolls.Count >= Math.Clamp(maxScrolls, 1, 1024)) { droppedScrolls++; return null; }
        var action = new ObservedScroll202(this, scrolls.Count + 1, iteration, top, token);
        scrolls.Add(action);
        return action;
    }

    // Only own copies can leave the producer. BitmapCapturedFrame.ToBitmap transfers
    // ownership, so never use it on a borrowed bitmap. No waiting for a worker slot.
    internal Task<T?>? Submit<T>(CapturedFrame source, Func<Bitmap, T?> work) where T : class
    {
        long bytes = (long)source.Width * source.Height * 4;
        long total = Interlocked.Add(ref reservedBytes, bytes);
        if (Interlocked.Increment(ref pending) > MaxPending || total > ByteLimit)
        {
            Interlocked.Decrement(ref pending);
            Interlocked.Add(ref reservedBytes, -bytes);
            droppedMeasurements++;
            return null;
        }
        peakBytes = Math.Max(peakBytes, total);
        long start = Stopwatch.GetTimestamp();
        Bitmap? copy = null;
        try
        {
            copy = source is BitmapCapturedFrame b ? (Bitmap)b.BorrowBitmap.Clone() : source.ToBitmap();
            workers.RemoveAll(t => t.IsCompleted);
            var task = Task.Factory.StartNew(() =>
            {
                long begin = Stopwatch.GetTimestamp();
                try
                {
                    using (copy)
                    {
                        FaultOnMeasure?.Invoke();
                        return work(copy);
                    }
                }
                catch (Exception) { Error(); return null; }
                finally
                {
                    Interlocked.Add(ref workerTicks, Stopwatch.GetTimestamp() - begin);
                    Interlocked.Decrement(ref pending);
                    Interlocked.Add(ref reservedBytes, -bytes);
                }
            }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, measurementQueue.ConcurrentScheduler);
            workers.Add(task);
            return task;
        }
        catch (Exception)
        {
            copy?.Dispose();
            Interlocked.Add(ref reservedBytes, -bytes);
            Interlocked.Decrement(ref pending);
            Error();
            return null;
        }
        finally { copyTicks += Stopwatch.GetTimestamp() - start; }
    }

    // Collapse each bounded frame list to a small result as soon as sampling ends.
    // The continuation is queued even if all measurements already completed.
    internal Task<NavigationMotion202?> FinishTrack(Task<Frame?> origin, List<Task<Frame?>> samples)
    {
        var job = Task.Run(async () =>
        {
            try
            {
                var before = await origin.ConfigureAwait(false);
                var frames = await Task.WhenAll(samples).ConfigureAwait(false);
                if (before == null || frames.Any(f => f == null)) return null;
                long start = Stopwatch.GetTimestamp();
                var proof = NavigationMotion202.Assess(before, frames!);
                Interlocked.Add(ref workerTicks, Stopwatch.GetTimestamp() - start);
                return proof;
            }
            catch (Exception) { Error(); return null; }
        });
        workers.Add(job);
        return job;
    }

    // Only run after traversal. No shadow outcome can influence the legacy transaction.
    internal bool ExportToDirectory(string directory, string status, long elapsedMs)
    {
        try
        {
            string path = Path.Combine(directory, ObservationFileName);
            if (File.Exists(path)) return false;
            long start = Stopwatch.GetTimestamp();
            if (!Task.WaitAll(workers.ToArray(), TimeSpan.FromSeconds(5))) { Error(); return false; }
            int? fork = null;
            bool healthy = droppedMeasurements == 0 && errors == 0;
            foreach (var scroll in scrolls)
            {
                scroll.Resolve(fork.HasValue, healthy);
                if (fork is null && scroll.ForkReason != null) fork = scroll.Ordinal;
            }
            var droppedSamples = scrolls.Sum(s => s.DroppedSamples);
            var payload = new
            {
                buildStamp = BuildStamp, mode = compare ? "shadow" : "legacy",
                complete = scrolls.Count > 0 && healthy && droppedScrolls == 0 && droppedSamples == 0 &&
                    scrolls.All(s => s.Completed && s.Valid),
                errors, droppedScrolls, droppedSamples, droppedMeasurements, status, elapsedMs,
                peakBytes, byteLimit = ByteLimit, maxPending = MaxPending,
                firstFork = fork, sampleLimit = SampleLimit,
                copyMs = copyTicks * 1000d / Stopwatch.Frequency,
                workerMs = workerTicks * 1000d / Stopwatch.Frequency,
                resolveMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                comparisons = scrolls.GroupBy(s => s.Comparison).ToDictionary(g => g.Key, g => g.Count()),
                scrolls
            };
            using var file = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(file, payload, new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } });
            return true;
        }
        catch (Exception) { Error(); return false; }
    }
}

internal sealed record ObservedSample202(string Phase, int Tick, int Sample, long TimeMs, long FrameSequence,
    int Generation, bool Fresh, bool Stable, int? AnchorRow, int? AnchorColumn, int? ScrollbarDelta,
    RowAdvanceDecision LegacyDecision, string LegacyReason, int FrameDistance, int[] GridScores)
{
    internal Task<GridEvidence202?>? Pending { get; set; }
    public GridEvidence202? Vision { get; internal set; }
    public NavigationDecision202? Shadow { get; internal set; }
    public string? ObservationReason { get; internal set; }
}

internal sealed class ObservedScroll202(NavigationObservation202Sink owner, int ordinal, int iteration,
    int top, CancellationToken token) : IDisposable
{
    public int Ordinal { get; } = ordinal;
    public int Iteration { get; } = iteration;
    public int FromTop { get; } = top;
    private int requiredStableFrames = 2;
    public int RequestedRows { get; private set; }
    public bool AllowTwoRows { get; private set; }
    public int Generation { get; private set; }
    public long BaselineSequence { get; private set; }
    public int? BeforeRow { get; private set; }
    public int? BeforeColumn { get; private set; }
    public string? Backend { get; private set; }
    public List<ObservedSample202> Samples { get; } = [];
    public List<Dispatch> Inputs { get; } = [];
    public sealed record Dispatch(int Tick, int Detent, int Delta, long TimeMs, int AfterSamples, bool Sent);
    public int DroppedSamples { get; private set; }
    public bool Completed { get; private set; }
    public bool Valid { get; private set; } = true;
    public string LegacyOutcome { get; private set; } = "unfinished";
    public int? ActualTop { get; private set; }
    public int ActualRows { get; private set; }
    public string? Proof { get; private set; }
    public string Comparison { get; private set; } = "insufficient_evidence";
    public int? DecisionIndex { get; private set; }
    public string? ForkReason { get; private set; }
    private Task<Frame?>? baseline;
    private readonly List<Task<Frame?>> trajectory = [];
    private Task<NavigationMotion202?>? measurement;
    public NavigationMotion202? Motion { get; private set; }
    private bool invalidTrack;
    private string? frameSource;
    private Task<GridEvidence202?>? pending;
    private long pendingSequence, baselineId;
    private int releaseCount, baselineGeneration;
    public int? DecisionTick => DecisionIndex is int i ? Samples[i].Tick : null;
    public long? DecisionFrame => DecisionIndex is int i ? Samples[i].FrameSequence : null;
    public int? DecisionGeneration => DecisionIndex is int i ? Samples[i].Generation : null;
    public int? FirstPendingRow { get; private set; }

    internal void Start(int requested, bool allowTwo, int generation, long sequence,
        SelectionAnchorObservation? anchor, string backend)
    {
        RequestedRows = requested;
        AllowTwoRows = allowTwo;
        Generation = generation;
        BaselineSequence = sequence;
        Backend = backend;
        if (anchor is { Unique: true }) { BeforeRow = anchor.Row; BeforeColumn = anchor.Column; }
        if (sequence != baselineId || generation != baselineGeneration) baseline = null;
    }

    internal void Snapshot(CapturedFrame source, SelectionAnchorGeometry geometry, SelectionAnchorPolicy policy,
        int? selected, bool release, int generation, long timeMs, bool moving)
    {
        pending = null;
        if (!owner.CompareEnabled) return;
        requiredStableFrames = policy.RequiredStableFrames;
        if (!source.IsNewFrame || selected is not int column)
        {
            if (moving) invalidTrack = true;
            return;
        }
        long sequence = source.FrameSequence;
        // GDI has no presentation id. Preserve the native zero in the report and
        // use capture order only for comparing independently sampled endpoints.
        if (moving)
        {
            if (invalidTrack) return;
            if (trajectory.Count >= NavigationMotion202.MaxFrames || BeforeColumn != column ||
                generation != Generation || source.BackendName != frameSource ||
                (sequence == 0) != (BaselineSequence == 0) || sequence != 0 && sequence <= BaselineSequence)
            {
                invalidTrack = true;
                return;
            }
            long ordinal = sequence == 0 ? trajectory.Count + 2 : sequence;
            var frame = owner.Submit(source, bitmap => Measure(bitmap, geometry, column, policy,
                ordinal, generation, timeMs, motionOnly: true));
            if (frame == null) invalidTrack = true;
            else trajectory.Add(frame);
            return;
        }
        if (!release)
        {
            frameSource = source.BackendName;
            baselineId = sequence;
            baselineGeneration = generation;
            baseline = owner.Submit(source, bitmap => Measure(bitmap, geometry, column, policy,
                sequence == 0 ? 1 : sequence, generation, timeMs));
            return;
        }
        // A later backend change cannot invalidate an earlier prefix decision.
        if (frameSource != source.BackendName || (sequence == 0) != (BaselineSequence == 0))
            return;
        if (releaseCount >= NavigationRecovery202.DefaultMaxSamples || baseline is not { } first ||
            BeforeColumn != column || Generation != generation || sequence != 0 && sequence <= BaselineSequence) return;
        pendingSequence = sequence;
        var id = sequence == 0 ? releaseCount + 2 : sequence;
        pending = owner.Submit(source, bitmap =>
        {
            var after = Measure(bitmap, geometry, column, policy, id, generation, timeMs);
            return first.GetAwaiter().GetResult() is { } before && before.TimeMs < timeMs ? GridEvidence202.MeasurePair(before, after) : null;
        });
    }

    internal void Wheel(int tick, int detent, int delta, long ms, bool sent) =>
        Inputs.Add(new(tick, detent, delta, ms, Samples.Count, sent));

    internal void Record(string phase, int tick, int sample, long ms, long sequence, int generation,
        RowScrollObservation reading, SelectionAnchorObservation? anchor, int? delta, RowAdvanceEvidence grid)
    {
        if (Samples.Count >= owner.SampleLimit) { DroppedSamples++; return; }
        var point = new ObservedSample202(phase, tick, sample, ms, sequence, generation, reading.IsNewFrame,
            reading.Stable, anchor is { Unique: true } ? anchor.Row : null, anchor is { Unique: true } ? anchor.Column : null,
            delta, reading.Evidence.Decision, reading.Evidence.Reason ?? phase, reading.FrameDistance,
            [grid.NoMoveScore, grid.OneRowScore, grid.TwoRowScore]);
        if (phase == "Release" && reading.IsNewFrame)
        {
            releaseCount++;
            if (sequence == pendingSequence) point.Pending = pending;
            pending = null;
        }
        Samples.Add(point);
    }

    internal void RecordCoverage(IReadOnlySet<int> scanned)
    {
        for (int row = FromTop; row <= FromTop + 3; row++)
            if (!scanned.Contains(row)) { FirstPendingRow = row; break; }
    }

    internal void Complete(ScanController.ScrollRowsResult result, bool committed, int finalTop)
    {
        if (Completed) { Valid = false; return; }
        Completed = true;
        Proof = result.Proof.ToString();
        ActualTop = finalTop;
        ActualRows = committed ? result.RowsAdvanced : 0;
        LegacyOutcome = committed ? "committed" : result.Proof == RowShiftProof.Bottom ? "bottom" : "rejected";
        Valid &= committed == result.Success && finalTop == FromTop + ActualRows &&
            (!committed || ActualRows is 1 or 2 && Inputs.Any(i => i.Sent));
    }

    public void Dispose()
    {
        if (baseline != null && trajectory.Count > 0 && !invalidTrack)
            measurement = owner.FinishTrack(baseline, new(trajectory));
        trajectory.Clear();
        baseline = null;
        pending = null;
        if (Completed) return;
        LegacyOutcome = token.IsCancellationRequested ? "cancelled" : "aborted";
        Completed = true;
    }

    internal void Resolve(bool afterFork, bool healthy = true)
    {
        Motion = invalidTrack ? new("interrupted", 0, null) : measurement?.GetAwaiter().GetResult();
        measurement = null;
        foreach (var s in Samples)
        {
            s.Vision = s.Pending?.GetAwaiter().GetResult();
            s.Pending = null;
        }
        if (!owner.CompareEnabled) { Comparison = "legacy_only"; return; }
        if (!healthy) { ForkReason = "incomplete_observer"; return; }
        if (afterFork) { Comparison = "after_fork"; return; }
        if (!Valid || !Completed || DroppedSamples > 0 || LegacyOutcome is "cancelled" or "aborted" or "bottom"
            || BeforeRow is not (2 or 3) || BeforeColumn is null || !Inputs.Any(i => i.Sent))
        {
            ForkReason = "not_comparable";
            return;
        }
        var recovery = new NavigationRecovery202(requiredStableFrames: requiredStableFrames);
        long last = BaselineSequence;
        int maxStableShift = 0;
        bool reversed = false;
        bool moved = false;
        long? lastMotionConfirmation = null;
        for (int i = 0; i < Samples.Count; i++)
        {
            var s = Samples[i];
            if (s.Tick != 1 || Inputs.Any(d => d.Tick > 1 && d.AfterSamples <= i))
            {
                ForkReason = "legacy_retry_unpaired";
                DecisionIndex = i;
                return;
            }
            if (s.Generation != Generation || s.Phase == "Reset" ||
                (i > 0 && s.TimeMs < Samples[i-1].TimeMs) ||
                s.Fresh && s.FrameSequence != 0 && s.FrameSequence <= last)
            {
                ForkReason = "frame_identity_changed";
                DecisionIndex = i;
                return;
            }
            if (s.Fresh) last = s.FrameSequence;
            if (s.Phase != "Release")
            {
                if (s.Fresh && s.AnchorColumn == BeforeColumn && s.AnchorRow is int row)
                {
                    int shift = BeforeRow.Value - row;
                    moved |= shift > 0;
                    if (s.Stable)
                    {
                        reversed |= shift < maxStableShift;
                        maxStableShift = Math.Max(maxStableShift, shift);
                    }
                }
                continue;
            }

            var input = GridEvidence202.Observe(s.FrameSequence == 0 ? i + 1 : s.FrameSequence, s.Generation,
                s.TimeMs, s.Fresh, s.Stable, s.Vision, BeforeRow.Value, BeforeColumn.Value, s.AnchorRow,
                s.AnchorColumn, AllowTwoRows, FirstPendingRow - FromTop, moved, Motion, lastMotionConfirmation);
            if (reversed || input.Candidate is NavigationCandidate202.OneRow or NavigationCandidate202.TwoRows
                && maxStableShift > BeforeRow - s.AnchorRow)
                input = input with { Candidate = NavigationCandidate202.Conflict, Reason = "pre_release_shift_conflict" };
            moved |= BeforeRow > s.AnchorRow;
            s.ObservationReason = input.Reason;
            lastMotionConfirmation = input.Reason == "motion_cross_check" ? s.TimeMs : null;
            var decision = recovery.Observe(input);
            s.Shadow = decision;
            if (!decision.Terminal) continue;
            DecisionIndex = i;
            // If C3 ends while legacy still waits, compare only the action at that
            // sample. Never treat a later legacy result as simultaneous agreement.
            Comparison = i + 1 == Samples.Count ? Classify(ActualRows, decision)
                : decision.Action == NavigationAction202.Commit ? "shadow_only" : "insufficient_evidence";
            if (i + 1 != Samples.Count || Comparison != "both_accepted")
                ForkReason = i + 1 != Samples.Count ? "shadow_ended_first" : Comparison;
            return;
        }
        ForkReason = "more_observations_required";
        if (Samples.Count > 0) DecisionIndex = Samples.Count - 1;
    }

    internal static string Classify(int legacyRows, NavigationDecision202 decision) => decision.Action switch
    {
        NavigationAction202.Commit when legacyRows == 0 => "shadow_only",
        NavigationAction202.Commit when legacyRows == decision.Rows => "both_accepted",
        NavigationAction202.Commit => "different_rows",
        NavigationAction202.Stop => legacyRows > 0 ? "old_only" : "both_stopped",
        NavigationAction202.Freeze when decision.Candidate is NavigationCandidate202.Conflict or NavigationCandidate202.Rebound =>
            legacyRows > 0 ? "old_only" : "both_stopped",
        _ => "insufficient_evidence"
    };
}
#endif
