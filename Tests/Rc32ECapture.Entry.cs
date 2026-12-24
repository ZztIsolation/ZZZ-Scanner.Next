#if RC_ISOLATED
using System.Collections.Concurrent;
using System.Drawing;
using System.Text.Json;
using ZZZScannerNext.Core;
using ZZZScannerNext.Ocr;
using ZZZScannerNext.WebSocket;

namespace ZZZScannerNext.Scanning;

// Each scheduled panel has its own identity, independent of the selection and
// the counter reported by the scanner. The first pixel lies outside text ROIs.
internal enum Fault
{
    AllS, SingleA, Tie, Zero, AllA, FalseA, SingleARecheck, TieSFirst, SingleS, FilterBetweenTwins, QualityLost, QualityConflict, BriefLost,
    PairLate, PairLost, Two, TwoLost, Late, Lost, BlackLost, Shift850, Shift1200,
    NextEpoch, AtQuality, LateEpoch, ShiftOnly, ShiftedEpoch, WhileReading, DuringReturn, ConflictingLevels, Slow
}

internal static class TestEntry
{
    internal static readonly List<double> Charges = [];
    internal static void RecordPressure(double wait) => Charges.Add(wait);

    internal static void LeftClickCurrent(this IPanelWindow w) => ((ReplayWindow)w).LeftClickCurrent();
    internal static Bitmap Capture(this IPanelWindow w, Rectangle bounds)
    {
        using var sample = w.CaptureFrame(bounds);
        return sample.ToBitmap();
    }
    internal static bool ProbeStillValid(this IPanelWindow w, GameWindow.InputFrame frame, int epoch) =>
        w.CaptureGeneration == epoch;

    static async Task Main()
    {
        var profile = ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
        using var scenes = new SceneImages(profile);
        foreach (var fault in Enum.GetValues<Fault>())
        {
            if (fault == Fault.Slow) continue;
            await ScanController.ReplayRow(profile, scenes, fault, 0);
        }
        foreach (var first in new[] { 109, 110, 114, 115, 320, 620 })
            await ScanController.ReplayRow(profile, scenes, Fault.Slow, first);
    }
}

internal sealed class SceneImages : IDisposable
{
    internal readonly List<Bitmap> Cards = [];
    internal readonly Rectangle Panel;
    internal static Rectangle Map(RectangleF r) => Rectangle.Round(new RectangleF(r.X*1920,r.Y*1080,r.Width*1920,r.Height*1080));
    internal SceneImages(ScanProfile profile)
    {
        Panel = SceneImages.Map(profile.Rectangle("detailPanel"));
        for (int col = 1; col <= 4; col++)
        {
            var page = new Bitmap(Panel.Width, Panel.Height);
            Cards.Add(page);
            using var graphics = Graphics.FromImage(page);
            graphics.Clear(Color.FromArgb(28, 28, 28));
            foreach (var field in profile.OrderedRoiKeys())
            {
                var rect = SceneImages.Map(profile.Rectangle(field));
                rect.Offset(-Panel.Left, -Panel.Top);
                var state = graphics.Save();
                graphics.SetClip(rect);
                for (int x = rect.Left - 28 + (col - 1) * 8; x < rect.Right; x += 32)
                    graphics.FillRectangle(Brushes.WhiteSmoke, x, rect.Top, 15, rect.Height);
                graphics.Restore(state);
            }
            page.SetPixel(0, 0, Color.FromArgb(col, 0, 0));
        }
    }
    public void Dispose() { foreach (var page in Cards) page.Dispose(); }
}

internal sealed class ReplayWindow(SceneImages scenes, Fault fault, int first) : IPanelWindow
{
    private Point cursor;
    private int selected = 1, previous = 1, detail = 1, phase;
    private bool disturbed;
    private long click, sequence, readStart;
    internal readonly List<int> Clicks = [];
    internal int Levels;
    internal int QualityReads;
    internal bool Moved, Shifted, Black, Delayed, Reached620;
    internal bool TrueA => fault is Fault.AllA or Fault.FilterBetweenTwins;
    public Rectangle ClientScreenRect => new(0, 0, 1920, 1080);
    public int Dpi => 96;
    public string ActiveCaptureMode => "gdi";
    public string ActiveFrameBackend => "gdi";
    public double AcquireMilliseconds => 0;
    public int CaptureGeneration { get; private set; } = 1;
    public long ActiveMilliseconds { get; private set; }
    public Rectangle ToScreenRectangle(RectangleF rect) => SceneImages.Map(rect);
    public Point ToScreenPoint(PointF point, bool clientToScreen = true) => GameWindow.MapToScreenPoint(ClientScreenRect, point, Dpi, clientToScreen);
    public void SetResumeCheck(Func<bool> verify) { }
    public CapturedFrame? CropCurrent(Rectangle bounds, long frame, int generation) => null;
    public void MoveCursor(Point point) => cursor = point;
    public void LeftClickCurrent() => LeftClick(cursor);
    public bool TryClickProbedCell(GameWindow.InputFrame frame, int generation)
    {
        if (generation != CaptureGeneration) return false;
        LeftClickCurrent();
        return true;
    }
    private static int Column(int x) => (int)Math.Round((x - 80d) / 135);
    public void LeftClick(Point point, int durationMs = 0)
    {
        selected = Column(point.X);
        if (point.Y != 320 || selected is < 1 or > 4) throw new InvalidOperationException($"Out of grid {point}");
        Clicks.Add(selected);
        previous = detail;
        click = ActiveMilliseconds;
        phase = 0;
        if (selected == 3 && Clicks.Count(x => x == 3) == 1) TestEntry.Charges.Clear();
        if (fault == Fault.DuringReturn && Clicks.Contains(3) && selected != 3)
            CaptureGeneration = 2;
    }
    public Task DelayAsync(int ms, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // A forced revisit can deliberately wait out an entire animation before
        // the first capture. Advance the independent display during the wait.
        if (selected == 3 && fault is Fault.LateEpoch or Fault.ShiftedEpoch && ActiveMilliseconds - click < 600)
        {
            Delayed = true;
            Shifted |= fault == Fault.ShiftedEpoch;
        }
        ActiveMilliseconds += Math.Max(1, ms);
        return Task.CompletedTask;
    }
    public OcrResult[] Recognize(Bitmap image, Rectangle[] rects)
    {
        Levels++;
        var id = image.GetPixel(0, 0).R;
        if (id is < 1 or > 4) throw new InvalidDataException("Unknown level frame");
        if (id == 3 && Levels == 1 && fault == Fault.QualityLost)
        {
            selected = detail = 4;
            disturbed = true;
        }
        var wrong = fault == Fault.QualityLost && id == 4 || fault == Fault.QualityConflict && Levels == 2
            || fault == Fault.ConflictingLevels && Levels % 2 == 0;
        if (wrong) disturbed = true;
        return [new(1, wrong || (fault is Fault.AllA or Fault.FilterBetweenTwins) && id == 3 ? "12/12" : "15/15")];
    }
    public int[] CaptureSelectionSamples(Rectangle bounds)
    {
        using var frame = CaptureFrame(bounds);
        return SelectionVisualProbe.CreateSamples(frame);
    }

    public CapturedFrame CaptureStaticFrame(Rectangle bounds)
    {
        if (Column(bounds.Left + bounds.Width / 2) == 3 && !Clicks.Contains(3)
            && fault == Fault.AtQuality) CaptureGeneration = 2;
        return CaptureFrame(bounds);
    }

    public CapturedFrame CaptureFrame(Rectangle bounds)
    {
        if (bounds == scenes.Panel)
        {
            phase++;
            if (selected == 3 && phase == 1 && fault == Fault.WhileReading) CaptureGeneration = 2;
            if (selected == 3 && fault == Fault.Slow)
            {
                if (phase == 1) readStart = ActiveMilliseconds;
                ActiveMilliseconds = Math.Max(ActiveMilliseconds, readStart + (phase == 1 ? first : phase == 2 ? 620 : 640));
                if (phase == 2 && ActiveMilliseconds >= readStart + 620) Reached620 = true;
            }
            var age = ActiveMilliseconds - click;
            bool delay = (selected, fault) switch
            {
                (2, Fault.PairLate) or (3, Fault.Late or Fault.LateEpoch or Fault.ShiftOnly or Fault.ShiftedEpoch) => age < 600,
                (3, Fault.Shift850) => age < 850,
                (3, Fault.Shift1200) => age < 1200,
                (3, Fault.DuringReturn) => !Clicks.SkipWhile(x => x != 3).Contains(2),
                (3, Fault.Slow) => phase <= 2,
                _ => age < 36 && selected != 1
            };
            if (delay && (selected == 3 || selected == 2 && fault == Fault.PairLate)) Delayed = true;
            detail = delay ? previous : selected;
            if (phase >= (selected == 3 ? 8 : 6))
            {
                if (selected == 2 && fault == Fault.PairLost) selected = detail = 3;
                if (selected == 2 && fault == Fault.TwoLost) selected = detail = 1;
                if (selected == 3 && fault is Fault.Lost or Fault.BlackLost) selected = detail = 4;
                if (selected == 3 && fault == Fault.BriefLost && !disturbed)
                {
                    selected = detail = 4;
                    disturbed = true;
                }
                if (Clicks.Count > 0 && Clicks[^1] != selected) Moved = true;
            }
            // Keep physical identity even when columns 2 and 4 have the same visible text.
            var visual = fault == Fault.FilterBetweenTwins && detail == 4 ? 2 : detail;
            var page = (Bitmap)scenes.Cards[visual - 1].Clone();
            page.SetPixel(0, 0, Color.FromArgb(detail, 0, 0));
            if (selected == 3 && fault is (Fault.ShiftedEpoch or Fault.ShiftOnly or Fault.Shift850 or Fault.Shift1200) && detail == previous)
            {
                using var graphics = Graphics.FromImage(page);
                graphics.DrawImageUnscaled(scenes.Cards[detail - 1], 5, 0);
                Shifted = true;
            }
            if (fault == Fault.BlackLost && selected == 4 && Clicks.Last() == 3 && phase is 8 or 9)
            {
                using var graphics = Graphics.FromImage(page);
                graphics.Clear(Color.Black);
                Black = true;
            }
            return new BitmapCapturedFrame(page, "gdi", true, ++sequence);
        }
        var image = new Bitmap(bounds.Width, bounds.Height);
        if (scenes.Panel.Contains(bounds))
        {
            image.SetPixel(0, 0, Color.FromArgb(detail, 0, 0));
            return new BitmapCapturedFrame(image, "gdi", true, ++sequence);
        }
        using (var graphics = Graphics.FromImage(image))
        {
            graphics.Clear(Color.FromArgb(48,48,48));
            var x = 80 + selected * 135 - bounds.X;
            var y = 320 - bounds.Y;
            if (bounds.Width >= 144)
            {
                using var pen = new Pen(Color.Yellow, 6);
                graphics.DrawRectangle(pen, x - 109, y - 118, 120, 130);
            }
        }
        if (bounds.Width is 73 or 144)
        {
            int column = Column(bounds.X + image.Width / 2);
            int x = image.Width / 2, y = image.Height / 2;
            if (column == 3 && bounds.Width == 73 && !Clicks.Contains(3)) QualityReads++;
            if (column == 3 && fault is Fault.Zero or Fault.SingleA or Fault.SingleARecheck
                or Fault.Tie or Fault.TieSFirst or Fault.SingleS)
            {
                for (int row = y-36; row <= y+36; row++)
                for (int col = x-36; col <= x+36; col++)
                    image.SetPixel(col, row, ((col / 4 + row / 4) & 1) == 0 ? Color.White : Color.Black);
                var s = Color.FromArgb(255, 181, 0);
                var a = Color.FromArgb(233, 0, 255);
                if (fault != Fault.Zero && (fault != Fault.SingleARecheck || bounds.Width == 73))
                    image.SetPixel(x, y, fault is Fault.TieSFirst or Fault.SingleS ? s : a);
                if (fault is Fault.Tie or Fault.TieSFirst) image.SetPixel(x-14, y, fault == Fault.Tie ? s : a);
            }
            else
            {
                var quality = column == 3 && (TrueA || fault is Fault.FalseA or Fault.QualityLost or Fault.QualityConflict or Fault.ConflictingLevels)
                    ? Color.FromArgb(233, 0, 255) : Color.FromArgb(255, 181, 0);
                for (int row = -14; row <= 14; row += 14)
                for (int col = -14; col <= 14; col += 14)
                    image.SetPixel(x + col, y + row, quality);
            }
        }
        return new BitmapCapturedFrame(image, "gdi", true, ++sequence);
    }
    internal void BumpAfterPair()
    {
        if (CaptureGeneration == 1 && fault is Fault.NextEpoch or Fault.LateEpoch or Fault.ShiftedEpoch)
        {
            if (Clicks.Contains(3) || !Clicks.Contains(2)) throw new InvalidDataException("Epoch did not change between cells");
            CaptureGeneration = 2;
        }
    }
    internal void VerifyInjection()
    {
        var changed = fault is Fault.NextEpoch or Fault.LateEpoch or Fault.ShiftedEpoch or Fault.AtQuality
            or Fault.WhileReading or Fault.DuringReturn;
        if ((CaptureGeneration == 2) != changed
            || fault is Fault.QualityLost or Fault.QualityConflict or Fault.BriefLost && !disturbed
            || fault is Fault.PairLost or Fault.TwoLost or Fault.Lost or Fault.BlackLost && !Moved
            || fault == Fault.BlackLost && !Black
            || fault is Fault.LateEpoch or Fault.PairLate or Fault.Late && !Delayed
            || fault is Fault.ShiftOnly or Fault.ShiftedEpoch or Fault.Shift850 or Fault.Shift1200 && !Shifted
            || fault == Fault.Slow && !Reached620)
            throw new InvalidDataException($"Missing scheduled event in {fault}");
    }
}


public sealed partial class ScanController
{
    private sealed class ReplayProgress(ReplayWindow window, Counters counters) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress progress)
        {
            if (counters.Queued == 2) window.BumpAfterPair();
            progress.DebugImage?.Dispose();
        }
    }

    internal static async Task ReplayRow(ScanProfile profile, SceneImages scenes, Fault fault, int first)
    {
        var label = fault == Fault.Slow ? $"Slow-{first}" : fault.ToString();
        Directory.CreateDirectory(label);
        using var log = new ScanLog(Path.Combine(label, "scan.log"));
        int count = fault is Fault.Two or Fault.TwoLost ? 2 : fault == Fault.Slow ? 3 : 4;
        var expected = Enumerable.Range(1, count)
            .Where(i => i != 3 || fault is not (Fault.AllA or Fault.FilterBetweenTwins)).ToArray();
        var replay = new ReplayWindow(scenes, fault, first);
        var counters = new Counters { Inventory = new(count, count) };
        if (!counters.Inventory.ConfirmSingle(count, false, 36, true)) throw new InvalidDataException("Invalid inventory.");
        var options = new ScanOptions { FastMode = true, AdaptiveTiming = true };
        var runtime = CreateRuntime(options, profile, 16);
        runtime.Positions = new(9);
        using var queue = new BlockingCollection<DiscCapture>();
        var progress = new ReplayProgress(replay, counters);
        TestEntry.Charges.Clear();
        string? failure = null;
        try
        {
            var result = await ScanVisualRowAsync(replay, profile, queue, options, runtime, counters, progress,
                log, profile.Point("driveDiscOffset"), profile.Point("driveDiscStep"), scenes.Panel,
                BuildRois(replay, profile, scenes.Panel), replay.ToScreenPoint(profile.Point("statBackgroundOffset"), false),
                1, 1, true, count, 1, false, SceneImages.Map(profile.Rectangle("panelChangeProbeRect")), default);
            counters.TraversalComplete = result != RowScanResult.Stop && counters.CoversCount(count)
                && counters.Inventory.Covers(counters.VisitedPositions, 9) && runtime.Positions.Trusted;
        }
        catch (Exception ex) when (ex is TimeoutException or ScannerFailureException)
        {
            failure = ex.GetType().Name;
        }
        replay.VerifyInjection();
        using var results = new BlockingCollection<OcrWorkResult>();
        var captures = new List<string>();
        var physical = new List<int>();
        // Exercise the real ordered consumer with reverse completions. Each
        // panel marker selects its fixture, never the requested column.
        foreach (var capture in queue.Reverse())
        {
            using (capture)
            {
                var id = capture.Image.GetPixel(0,0).R;
                if (id is < 1 or > 4) throw new InvalidDataException($"Unrecognised panel {id}");
                var slot = fault == Fault.FilterBetweenTwins && id == 4 ? 2 : id;
                var item = new DriveDiscExport
                {
                    Index = capture.Index, Name = "啄木鸟电音", Slot = slot, Rarity = "S", Level = 15,
                    MaxLevel = 15, MainStat = slot switch
                    {
                        1 => new() { ["生命值"] = 2200 }, 2 => new() { ["攻击力"] = 316 },
                        3 => new() { ["防御力"] = 184 }, _ => new() { ["暴击率"] = "24%" }
                    },
                    SubStats = [new() { ["穿透值"] = 18 }, new() { ["异常精通"] = 18 }, new() { ["暴击伤害"] = "9.6%" }, new() { ["攻击力"] = "6%" }]
                };
                RecoveredDisc.Read(JsonSerializer.SerializeToElement(item),0);
                captures.Insert(0, $"{capture.Position?.Column}>{id}");
                physical.Insert(0, id);
                if (capture.Rarity == "pending")
                {
                    if (fault != Fault.ConflictingLevels || id != 3)
                        throw new InvalidDataException("Unexpected unresolved item.");
                    results.Add(OcrWorkResult.Failure(capture.Index, capture.TargetVerificationKind, "invalid", "invalid", capture.Position));
                    continue;
                }
                results.Add(new(capture.Index, item, capture.TargetVerificationKind, null, null, capture.Position));
            }
        }
        results.CompleteAdding();
        using var cancel = new CancellationTokenSource();
        var committed = new ConcurrentBag<DriveDiscExport>();
        ConsumeOcrResults(results, committed, counters, label, progress, log,
            new DuplicateGuard(Math.Max(1, profile.DuplicateRowThreshold)), options, cancel);
        var items = committed.OrderBy(i => i.Index).ToList();
        var outcome = ScanOutcome.Decide(failure ?? counters.StopReason, false, failure is null,
            counters.TraversalComplete, counters.Queued, counters.Completed, counters.Failed,
            options.MaxItems, counters.StopAfterIndex, options.StopAtNonLevel15,
            coverageVerified: counters.Inventory.Confirmed == counters.Visited
                && counters.Visited == counters.Queued + counters.Filtered);
        var session = new ScanSessionResult
        {
            Items = items, Visited = counters.Visited, Queued = counters.Queued, Completed = counters.Completed,
            Failed = counters.Failed, Outcome = outcome,
            TerminationCode = outcome.Code, Partial = outcome.Partial
        };
        var terminal = WebSocketHost.CompletionPayload(session, true);
        var actual = items.Select(d => physical[d.Index-1]).ToArray();
        bool allowed = JsonSerializer.SerializeToElement(terminal).GetProperty("eligibleForRemoveMissing").GetBoolean();
        var matches = expected.SequenceEqual(actual);
        var prefix = expected.Take(actual.Length).SequenceEqual(actual);
        var safeStop = !allowed && prefix && (fault switch
        {
            Fault.TwoLost => actual.Length == 0 && failure == nameof(StalePanelException),
            Fault.PairLost => actual.Length == 0 && failure == nameof(StalePanelException),
            Fault.Lost or Fault.BlackLost => actual.Length == 2 && failure == nameof(PanelCellCaptureException),
            Fault.DuringReturn => actual.Length == 2 && failure == nameof(PanelCellCaptureException),
            _ => false
        });
        string grade = allowed && matches ? "CONTROL" : safeStop ? "INCOMPLETE" : "MISMATCH";
        if (fault == Fault.ConflictingLevels)
            grade = !allowed && counters.Failed == 1 && counters.Filtered == 0 && replay.Levels == 4
                && actual.SequenceEqual(new[]{1,2,4}) ? "INCOMPLETE" : "MISMATCH";
        var charges = "";
        if (fault == Fault.Slow)
        {
            // Every trace reaches 620 ms before new text, one severe attempt.
            var calls = TestEntry.Charges.ToArray();
            var observedPace = runtime.Pacing.Pace;
            for (int i = 0; i < 8; i++) runtime.Pacing.Observe(50, 30, false, false);
            if (observedPace != ScanPace.Uneven || calls.Length != 1 || runtime.Pacing.Pace != ScanPace.Normal)
                grade = "PACING_MISMATCH";
            charges = $" charges=[{string.Join(",", calls)}] expectedPace=Uneven pace={observedPace} recovery={runtime.Pacing.Pace}";
        }
        Console.WriteLine($"{label} {grade} expected=[{string.Join(",", expected)}] actual=[{string.Join(",", actual)}] " +
            $"seen=[{string.Join(",", captures)}] eligible={allowed} filtered={counters.Filtered} levelReads={replay.Levels} " +
            $"qualityRechecks={replay.QualityReads} epoch={replay.CaptureGeneration} " +
            $"clicks=[{string.Join(",", replay.Clicks)}] stop={failure ?? "-"}{charges}");
        if (fault is Fault.AllS or Fault.SingleA or Fault.Tie or Fault.Zero or Fault.AllA or Fault.FalseA
                or Fault.PairLost or Fault.Lost or Fault.BlackLost or Fault.ShiftOnly or Fault.ShiftedEpoch
            && Environment.GetEnvironmentVariable("RC32E_HANDOFF") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            using var stream = File.Open(Path.Combine(directory, $"cap-{label}.json"), FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(stream, new { items, terminal, expectedCount = expected.Length });
        }
        if (fault is Fault.AllS or Fault.AllA or Fault.Zero or Fault.Two or Fault.Late or Fault.PairLate
                or Fault.SingleS or Fault.TieSFirst or Fault.FilterBetweenTwins
                or Fault.NextEpoch or Fault.AtQuality or Fault.WhileReading or Fault.LateEpoch or Fault.Slow
            && (!matches || !allowed)) throw new InvalidDataException($"Control failed: {label}");
        if (grade.EndsWith("MISMATCH", StringComparison.Ordinal)) Environment.ExitCode = 1;
    }
}
#endif
