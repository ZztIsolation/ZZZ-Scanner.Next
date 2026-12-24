using System.Drawing;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;
using ZZZScannerNext.Ocr;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    // The selected tile moves immediately. A new click supersedes any pending detail update.
    private enum Scene { Normal, Identical, SlowEveryVisit, SlowFirst, Alternating, KnownFrozen, MatchingLast, SessionChange, LateWithWitness, Rebound }
    private sealed class PanelReplay(Bitmap first, Bitmap second, bool pair, int delay, Scene scene = Scene.Normal) : IPanelWindow
    {
        public Rectangle ClientScreenRect => new(0, 0, 1920, 1080);
        public int Dpi => 96;
        public string ActiveCaptureMode => "gdi";
        public string ActiveFrameBackend => "bitmap-fallback";
        public int CaptureGeneration { get; private set; } = 1;
        public double AcquireMilliseconds => 0;
        public long ActiveMilliseconds { get; private set; }
        private long lastClick;
        private readonly List<int> clickedColumns = [];
        private Point cursor;
        private bool right;
        private Point Left => new(pair ? 215 : 485, 320);
        private Point Right => new(Left.X + 135, Left.Y);
        private bool RightVisible => scene switch
        {
            Scene.Identical => false,
            Scene.KnownFrozen => clickedColumns.Count == 1,
            Scene.LateWithWitness => !right || clickedColumns.Count >= 4,
            Scene.SlowEveryVisit => right && ActiveMilliseconds - lastClick >= delay,
            Scene.SlowFirst => right && (clickedColumns.Count != 2 || ActiveMilliseconds - lastClick >= delay),
            Scene.Alternating => right && clickedColumns.Count % 4 == 0,
            _ => right && ((pair && clickedColumns.Count != 4) || ActiveMilliseconds - lastClick >= delay)
        };

        public void MoveCursor(Point point)
        {
            if (scene == Scene.SessionChange && clickedColumns.Count == 2) CaptureGeneration++;
            cursor = point;
        }

        public void LeftClick(Point point, int durationMs = 0)
        {
            AssertTrue(point == Left || point == Right, "Unexpected click outside replay tiles.");
            cursor = point;
            right = point == Right;
            lastClick = ActiveMilliseconds;
            clickedColumns.Add((pair ? 1 : 3) + (right ? 1 : 0));
        }

        public bool TryClickProbedCell(GameWindow.InputFrame frame, int sampledGeneration)
        {
            if (sampledGeneration != CaptureGeneration) return false;
            LeftClick(cursor);
            return true;
        }

        public Task DelayAsync(int milliseconds, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ActiveMilliseconds += Math.Max(1, milliseconds);
            return Task.CompletedTask;
        }

        public Point ToScreenPoint(PointF normalized, bool clientToScreen = true) =>
            GameWindow.MapToScreenPoint(ClientScreenRect, normalized, Dpi, clientToScreen);
        public void SetResumeCheck(Func<bool> verify) => resume = verify;
        private Func<bool>? resume;
        public Rectangle ToScreenRectangle(RectangleF rect) => MapRectangle(rect);
        private static Rectangle MapRectangle(RectangleF rect) => new(
            (int)Math.Round(rect.X * 1920), (int)Math.Round(rect.Y * 1080),
            (int)Math.Round(rect.Width * 1920), (int)Math.Round(rect.Height * 1080));

        private bool displaced;
        private int acceptedPanelChecks;
        private CapturedFrame Track(Rectangle bounds, int shift)
        {
            var bmp = new Bitmap(bounds.Width, bounds.Height);
            using var g = Graphics.FromImage(bmp);
            g.FillRectangle(Brushes.Gray, 0, 30 + shift, 5, 21);
            return new BitmapCapturedFrame(bmp, ActiveFrameBackend, true, ActiveMilliseconds + 1);
        }
        public CapturedFrame? CropCurrent(Rectangle bounds, long sequence, int generation)
        {
            if (scene != Scene.Rebound || bounds.Width != 5 || sequence <= 0) return null;
            bool shift = right && !displaced;
            if (shift) displaced = true;
            acceptedPanelChecks++;
            return Track(bounds, shift ? 6 : 0);
        }
        public CapturedFrame CaptureStaticFrame(Rectangle bounds) =>
            scene == Scene.Rebound && bounds.Width == 5 ? Track(bounds, 0) : CaptureFrame(bounds);
        public int[] CaptureSelectionSamples(Rectangle bounds)
        {
            using var frame = CaptureFrame(bounds);
            return SelectionVisualProbe.CreateSamples(frame);
        }

        public CapturedFrame CaptureFrame(Rectangle bounds)
        {
            var image = new Bitmap(bounds.Width, bounds.Height);
            using var g = Graphics.FromImage(image);
            if (bounds.Left >= 1400)
                g.DrawImageUnscaled(RightVisible && (scene != Scene.Rebound || displaced) ? second : first,
                    -bounds.Left, -bounds.Top);
            else
            {
                g.Clear(Color.Black);
                var target = right ? Right : Left;
                using var pen = new Pen(Color.Yellow, 6);
                g.DrawRectangle(pen, target.X - 109 - bounds.Left, target.Y - 118 - bounds.Top, 120, 130);
            }
            return new BitmapCapturedFrame(image, ActiveFrameBackend, true, scene == Scene.Rebound ? ActiveMilliseconds + 1 : 0);
        }

        internal static async Task CheckClock()
        {
            using var a = new Bitmap(1, 1);
            using var b = new Bitmap(1, 1);
            var replay = new PanelReplay(a, b, false, 450);
            replay.LeftClick(replay.Right);
            await replay.DelayAsync(449, default);
            AssertTrue(replay.right && !replay.RightVisible);
            replay.LeftClick(replay.Left);
            replay.LeftClick(replay.Right);
            await replay.DelayAsync(1, default);
            AssertTrue(!replay.RightVisible);
            await replay.DelayAsync(449, default);
            AssertTrue(replay.RightVisible);
        }

        internal static async Task Run(string root, bool includeDelays)
        {
            using var a = new Bitmap(Path.Combine(root, "click-test-before.png"));
            using var b = new Bitmap(Path.Combine(root, "click-test-after.png"));
            using var ocr = new PaddleOcrRecognizer(AppPaths.ModelFile, AppPaths.CharacterDictFile, 1);
            var cleaner = new DriveDiscCleaner(WikiData.Load());
            await RunCases(a, b, includeDelays, (image, fields, index) =>
                cleaner.Clean(index, "S", ocr.Recognize(image, fields)));
        }

        // Exercise the same capture and duplicate checks without distributing private screenshots.
        // Encode each field independently so stale, blank and mixed captures fail at the reader.
        internal static async Task RunSynthetic()
        {
            var profile = ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
            using var a = new Bitmap(1920, 1080);
            using var b = new Bitmap(1920, 1080);
            Paint(a, 0);
            Paint(b, 8);
            await RunCases(a, b, true, Read);

            void Paint(Bitmap target, int phase)
            {
                using var graphics = Graphics.FromImage(target);
                graphics.Clear(Color.Black);
                foreach (var key in profile.OrderedRoiKeys())
                {
                    var field = MapRectangle(profile.Rectangle(key));
                    for (int x = field.Left + 16 + phase; x + 8 <= field.Right; x += 16)
                        graphics.FillRectangle(Brushes.White, x, field.Top + 4, 8, field.Height - 8);
                }
            }

            static DriveDiscExport Read(Bitmap image, Rectangle[] fields, int index)
            {
                AssertEqual(12, fields.Length);
                var disc = SampleDisc(index);
                foreach (var field in fields)
                {
                    int y = field.Top + field.Height / 2;
                    var slot = (image.GetPixel(field.Left + 20, y).R, image.GetPixel(field.Left + 28, y).R) switch
                    {
                        (255, 0) => 4,
                        (0, 255) => 5,
                        _ => throw new InvalidDataException("Invalid synthetic panel field.")
                    };
                    if (field == fields[0]) disc.Slot = slot;
                    AssertEqual(disc.Slot, slot);
                }
                disc.RawOcr = $"synthetic-{disc.Slot}";
                return disc;
            }
        }

        private delegate DriveDiscExport ReadPanel(Bitmap image, Rectangle[] fields, int index);

        private static async Task RunCases(Bitmap a, Bitmap b, bool includeDelays, ReadPanel read)
        {
            var dir = Directory.CreateTempSubdirectory("panel-replay-");
            try
            {
                using var log = new ScanController.ScanLog(Path.Combine(dir.FullName, "scan.log"));
                int errors = 0;
                int completed = 0;
                foreach (bool pair in new[] { false, true })
                foreach (int delay in pair ? new[] { 0, 600 } : new[] { 0, 450, 600 })
                {
                    if (delay != 0 && !includeDelays) continue;
                    var replay = new PanelReplay(a, b, pair, delay);
                    bool correct = await replay.CheckCapture(read, log);
                    Console.WriteLine($"panel_replay pair={pair} delay={delay} acceptedAfter={replay.ActiveMilliseconds - replay.lastClick} correct={correct}");
                    if (!correct) errors++;
                    completed++;
                }
                AssertEqual(0, errors);
                if (!includeDelays) return;
                foreach (var (scenario, isPair, ms, rejected) in new[]
                {
                    (Scene.Identical, false, 0, false), (Scene.Identical, true, 0, false),
                    (Scene.SlowEveryVisit, false, 1300, false), (Scene.SlowEveryVisit, true, 1500, false),
                    (Scene.SlowFirst, true, 1500, false), (Scene.Alternating, true, 0, true),
                    (Scene.KnownFrozen, false, 0, true), (Scene.MatchingLast, false, 0, false),
                    (Scene.SessionChange, false, 1500, true), (Scene.LateWithWitness, false, 0, false),
                    (Scene.Rebound, true, 0, false)
                })
                {
                    var check = new PanelReplay(a, b, isPair, ms, scenario);
                    Console.WriteLine($"extended replay scenario={scenario} pair={isPair} delay={ms}");
                    try
                    {
                        var correct = await check.CheckCapture(read, log);
                        AssertTrue(!rejected && correct, $"unexpected acceptance or content in {scenario}");
                        AssertTrue(check.clickedColumns.Count >= (scenario is Scene.SlowFirst || isPair && scenario == Scene.SlowEveryVisit ? 6 : 4));
                    }
                    catch (TimeoutException ex) when (rejected)
                    {
                        Console.WriteLine($"rejected {scenario}: {ex.GetType().Name}, clicks={string.Join(",", check.clickedColumns)}");
                        AssertEqual(scenario switch { Scene.KnownFrozen => 3, Scene.SessionChange => 2, _ => 6 },
                            check.clickedColumns.Count);
                        if (scenario == Scene.SessionChange) AssertTrue(check.CaptureGeneration > 1);
                    }
                    completed++;
                }
                AssertEqual(16, completed);
                Console.WriteLine($"panel_replay.passed={completed}");
            }
            finally { dir.Delete(true); }
        }

        private async Task<bool> CheckCapture(ReadPanel read, ScanController.ScanLog log)
        {
            var profile = ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
            var panel = ToScreenRectangle(profile.Rectangle("detailPanel"));
            var change = ToScreenRectangle(profile.Rectangle("panelChangeProbeRect"));
            var fields = ScanController.BuildRois(this, profile, panel);
            var offset = GameWindow.MapToScreenPoint(ClientScreenRect, profile.Point("statBackgroundOffset"), Dpi, false);
            var options = new ScanOptions { FastMode = true };
            ScanModeDefaults.ApplyFastSafety(options);
            var runtime = ScanController.CreateRuntime(options, profile, options.OcrQueueCapacity);
            runtime.Positions = new VerifiedInventoryTraversal(9);
            DriveDiscExport Read(Bitmap image, int count, int index) =>
                read(image, fields.Take(count).ToArray(), index);
            using var leftImage = first.Clone(panel, first.PixelFormat);
            using var rightImage = second.Clone(panel, second.PixelFormat);
            int index = pair ? 1 : 3;
            var a = Read(leftImage, 12, index);
            var b = Read(rightImage, 12, index + 1);
            AssertTrue(a.Slot == 4 && b.Slot == 5);
            if (scene == Scene.Rebound)
            {
                runtime.Continuity = new ScanController.ViewportContinuity(this, profile, log, 999);
                var rects = ScanController.BuildVisualRowSignatureRects(ToScreenRectangle(profile.Rectangle("listGridRect")), 4);
                int start = ToScreenPoint(profile.Point("scrollBarTop")).Y + 30;
                runtime.Continuity.Remember(1, ScanController.CaptureRowSignatures(this, rects),
                    new(true, start, start + 20, 0, start + 10));
                AssertTrue(resume!());
            }
            var guard = new DuplicateGuard(9);
            bool Verify(DriveDiscExport x, TargetVerificationKind k, ScanController.PanelCapture capture)
            {
                if (scene == Scene.Rebound)
                    AssertTrue(displaced && acceptedPanelChecks >= 5 && clickedColumns.Count == 4);
                var y = Read(capture.Image, capture.VisibleRoiCount, index + 1);
                bool accepted = guard.Observe(x, k, out _, new VerifiedInventoryPosition(1, index))
                    && guard.Observe(y, capture.TargetVerificationKind, out _, new VerifiedInventoryPosition(1, index + 1));
                Console.WriteLine($"  clicks={string.Join(",", clickedColumns)} slots={x.Slot},{y.Slot} "
                    + $"verification={k},{capture.TargetVerificationKind} guardAccepted={accepted} oldPanel={y.RawOcr == a.RawOcr}");
                var expected = scene == Scene.Identical ? a : b;
                if (scene == Scene.MatchingLast) AssertEqual(TargetVerificationKind.IdenticalNeighborRoundTrip, capture.TargetVerificationKind);
                if (scene == Scene.LateWithWitness) AssertEqual(6, clickedColumns.Count);
                var prior = scene == Scene.MatchingLast ? b : a;
                return accepted && x.RawOcr == prior.RawOcr && y.RawOcr == expected.RawOcr;
            }

            if (pair)
            {
                using var captured = await ScanController.CaptureConfirmedPairAsync(this, profile, panel, fields,
                    offset, change, runtime, log, Left, Right, default);
                return Verify(Read(captured.First.Image, captured.First.VisibleRoiCount, 1),
                    captured.First.TargetVerificationKind, captured.Second);
            }

            LeftClick(Left);
            var box = ScanController.SelectionProbeRect(this, Right);
            var border = ScanController.CaptureSelectionSignature(this, box);
            var context = new ScanController.PanelContext(this, profile, panel, fields, offset, change, runtime, log);
            var previous = ScanController.CaptureCurrentPanelSignatures(this, panel, change, fields);
            if (scene is Scene.KnownFrozen or Scene.LateWithWitness)
            {
                var witness = new ScanController.PanelLocation(Left, new(1,3));
                using var observed = await ScanController.VisitPanelAsync(context, witness, CaptureGeneration, default,
                    alreadySelected: true);
                context.Remember(witness, observed);
                previous = null;
            }
            LeftClick(Right);
            if (scene == Scene.MatchingLast)
                runtime.LastQueuedPanel = ScanController.CaptureCurrentPanelSignatures(this, panel, change, fields);
            using var result = await ScanController.CaptureStablePanelWithRetryAsync(
                context,
                new(Right, new ScanController.PanelLocation(Left, new(1,3)), 1, 1, 4, 9, 1), new(previous, box, border),
                default, false, true, scene is Scene.KnownFrozen or Scene.LateWithWitness, false);
            return Verify(scene == Scene.MatchingLast ? Read(rightImage, 12, index) : a,
                TargetVerificationKind.ChangedText, result);
        }
    }
}
