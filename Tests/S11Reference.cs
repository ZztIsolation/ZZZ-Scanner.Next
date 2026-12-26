#if S11_FROZEN_REFERENCE
using System.Drawing;
using System.Text.Json;
using ZZZScannerNext.Core;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

// Only Test-S11Reference.ps1 builds this runner, against the frozen .54 assembly.
// The archive contains no selected border. Replay the actual detail pixels and
// supply a synthetic selection. No viewport or target claim follows from this.
internal sealed class S11Reference : IPanelWindow
{
    private sealed record Frame(int FrameIndex, double ElapsedMs, bool IsNewFrame, long FrameSequence);
    private sealed record Click(int Index, int LogicalRow, int VisualRow, int Column, bool PostScrollFirstCell, Frame[] Frames);
    private sealed record Manifest(Click[] Items);
    private sealed class OutOfEvidence(string reason) : Exception(reason);
    private readonly Click item;
    private readonly string folder;
    private readonly Rectangle panel;
    private readonly bool frozenBorder;
    private readonly Point target;
    private readonly Point neighbor;
    private readonly int extraDelay;
    private readonly List<int> sampled = [];
    private int next;
    private bool clicked;
    private bool settled;

    private S11Reference(ScanProfile profile, string root, Click click, int start, bool freeze)
    {
        item = click;
        folder = Path.Combine(root, $"item-{click.Index:D4}");
        panel = ToScreenRectangle(profile.Rectangle("detailPanel"));
        frozenBorder = freeze;
        extraDelay = start - profile.PanelSettleDelayMs;
        if (extraDelay < 0) throw new InvalidDataException("Start precedes the profile delay.");
        target = new(80 + 135 * item.Column, 145 + 175 * item.VisualRow);
        neighbor = target with { X = target.X + (item.Column == 1 ? 135 : -135) };
    }

    public long ActiveMilliseconds { get; private set; }
    public Rectangle ClientScreenRect => new(0, 0, 1920, 1080);
    public string ActiveCaptureMode => "dxgi";
    public string ActiveFrameBackend => "dxgi-raw";
    public int Dpi => 96;
    public int CaptureGeneration => 1;
    public double AcquireMilliseconds => 0;
    public void SetResumeCheck(Func<bool> verify) { }
    // The next actual mouse action would require another trace, never synthesize it.
    public void MoveCursor(Point point) => throw new OutOfEvidence("needs_revisit");
    public void LeftClick(Point point, int durationMs = 0) => throw new OutOfEvidence("needs_revisit");
    public bool TryClickProbedCell(GameWindow.InputFrame frame, int sampledGeneration) => throw new OutOfEvidence("needs_revisit");

    public Point ToScreenPoint(PointF point, bool clientToScreen = true) =>
        GameWindow.MapToScreenPoint(ClientScreenRect, point, Dpi, clientToScreen);

    public Rectangle ToScreenRectangle(RectangleF r) => new(
        (int)Math.Round(1920 * r.X), (int)Math.Round(1080 * r.Y),
        (int)Math.Round(1920 * r.Width), (int)Math.Round(1080 * r.Height));

    public Task DelayAsync(int milliseconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ActiveMilliseconds += milliseconds + (settled ? 0 : extraDelay);
        settled = true;
        return Task.CompletedTask;
    }

    public CapturedFrame? CropCurrent(Rectangle bounds, long sequence, int generation) => null;
    public CapturedFrame CaptureStaticFrame(Rectangle bounds) => CaptureFrame(bounds);
    public int[] CaptureSelectionSamples(Rectangle bounds)
    {
        using var frame = CaptureFrame(bounds);
        return SelectionVisualProbe.CreateSamples(frame);
    }

    public CapturedFrame CaptureFrame(Rectangle bounds)
    {
        if (panel.Contains(bounds))
        {
            Frame? sample = null;
            if (clicked)
            {
                // First newly available picture at or after the requested poll.
                // The scanner clock is integral. Compare absolute timestamps first.
                while (next < item.Frames.Length && item.Frames[next].ElapsedMs < ActiveMilliseconds) next++;
                if (next == item.Frames.Length) throw new OutOfEvidence("trace_ended");
                sample = item.Frames[next++];
                ActiveMilliseconds = (long)Math.Floor(sample.ElapsedMs);
                sampled.Add(sample.FrameIndex);
            }
            string file = sample == null ? "before.png" : $"frame-{sample.FrameIndex:D3}.png";
            using var source = new Bitmap(Path.Combine(folder, file));
            if (source.Size != panel.Size) throw new InvalidDataException("Unexpected panel dimensions.");
            bounds.Offset(-panel.X, -panel.Y);
            return new BitmapCapturedFrame(source.Clone(bounds, source.PixelFormat), ActiveFrameBackend,
                sample?.IsNewFrame ?? true, sample?.FrameSequence ?? 0);
        }

        if (bounds.Right > panel.Left) throw new InvalidDataException("Unexpected sampling area.");
        var image = new Bitmap(bounds.Width, bounds.Height);
        using var g = Graphics.FromImage(image);
        g.Clear(Color.Black);
        using var pen = new Pen(Color.Yellow, 6);
        var center = clicked && !frozenBorder ? target : neighbor;
        g.DrawRectangle(pen, center.X - 109 - bounds.Left, center.Y - 118 - bounds.Top, 120, 130);
        return new BitmapCapturedFrame(image, ActiveFrameBackend);
    }

    private async Task<object> Run(ScanProfile profile, ScanController.ScanLog log, int start)
    {
        var options = new ScanOptions { FastMode = true, CaptureMode = CaptureMode.Dxgi };
        ScanModeDefaults.ApplyFastSafety(options);
        var runtime = ScanController.CreateRuntime(options, profile, options.OcrQueueCapacity);
        runtime.Positions = new VerifiedInventoryTraversal(9);
        var change = ToScreenRectangle(profile.Rectangle("panelChangeProbeRect"));
        var fields = ScanController.BuildRois(this, profile, panel);
        var offset = ToScreenPoint(profile.Point("statBackgroundOffset"), false);
        var border = ScanController.SelectionProbeRect(this, target);
        var evidence = new ScanController.ClickEvidence(
            ScanController.CaptureCurrentPanelSignatures(this, panel, change, fields),
            border, ScanController.CaptureSelectionSignature(this, border));
        var context = new ScanController.PanelContext(this, profile, panel, fields, offset, change, runtime, log);
        clicked = true;
        string outcome;
        int? accepted = null;
        double? at = null;
        try
        {
            using var capture = await ScanController.CaptureStablePanelWithRetryAsync(context,
                new(target, new ScanController.PanelLocation(neighbor, new(item.VisualRow, item.Column == 1 ? 2 : item.Column - 1)),
                    1, item.VisualRow, item.Column, 9, item.LogicalRow),
                evidence, default, item.PostScrollFirstCell, item.LogicalRow <= 3 && item.Column > 1, false, false);
            if (frozenBorder || capture.VisibleRoiCount != 12 || capture.MinimumAcceptMilliseconds != 120 ||
                capture.FrameCount != sampled.Count || capture.WaitMilliseconds < 120 ||
                capture.WaitMilliseconds + start != ActiveMilliseconds || capture.TargetSelectionStableFrames < 2)
                throw new InvalidDataException("Unexpected synthetic target, layout or clock.");
            accepted = sampled[^1];
            at = item.Frames[accepted.Value - 1].ElapsedMs;
            outcome = capture.AcceptReason;
        }
        catch (OutOfEvidence e) { outcome = e.Message; }
        return new { item.Index, start, frozenBorder, sampled, accepted, at, outcome };
    }

    internal static async Task Main(string[] args)
    {
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(args[0]))!;
        var root = Path.GetDirectoryName(args[0])!;
        var profile = ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
        using var log = new ScanController.ScanLog(Path.Combine(args[1], "reference.log"));
        var rows = new List<object>();
        foreach (var click in manifest.Items)
        {
            // The first pair, column 1 and the first post-scroll cell have separate controls.
            if (click.Index < 3 || click.Column == 1 || click.PostScrollFirstCell) continue;
            foreach (var start in new[] { 30, 38, 47, 114 })
                rows.Add(await new S11Reference(profile, root, click, start, false).Run(profile, log, start));
            rows.Add(await new S11Reference(profile, root, click, 30, true).Run(profile, log, 30));
        }
        if (rows.Count != 34 * 5) throw new InvalidDataException("Unexpected sample partition.");
        using var output = new FileStream(Path.Combine(args[1], "reference.json"), FileMode.CreateNew);
        JsonSerializer.Serialize(output, new { mode = "conditional_p0_synthetic_selection", rows });
    }
}
#endif
