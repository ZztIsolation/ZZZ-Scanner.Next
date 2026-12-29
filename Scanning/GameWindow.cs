using System.Diagnostics;
using System.Drawing;
using ZZZScannerNext.Interop;

namespace ZZZScannerNext.Scanning;

public sealed class GameWindow : IDisposable, INavigationWindow
{
    private readonly IntPtr _handle;
    private readonly CaptureSourceCoordinator _captureSource = new(new GdiCaptureSource());
    internal readonly record struct InputFrame(long Sequence, int Generation, long Started)
    {
        internal bool CanUse(int current, double ageMs) =>
            Sequence > 0 && current == Generation && ageMs is >= 0 and <= 32;
    }

    private Action<InputFrame>? _inputGuard;
    private Action? _invalidateGuard;
    internal Action<string>? FocusStatus { get; set; }
    private const int FocusWaitMilliseconds = 12000;

    internal static bool NeedsCaptureRebuild(Rectangle previous, Rectangle current, string backend) =>
        backend == "dxgi" && previous != current;

    private CancellationToken _token;
    private Action<string>? _log;
    private int _focusGeneration;
    private readonly ActiveScanClock _activeClock = new(() => Environment.TickCount64);
    internal double AcquireMilliseconds => _captureSource.AcquireMilliseconds;
    internal CapturedFrame? CropCurrent(Rectangle bounds, long sequence, int generation)
    {
        _token.ThrowIfCancellationRequested();
        if (sequence <= 0 || generation != CaptureGeneration || !IsForeground) return null;
        return _captureSource.CropCurrent(bounds, sequence, generation - _focusGeneration);
    }

    internal long ActiveMilliseconds => _activeClock.Now;
    private Func<bool>? _verifyResume;
    private bool _verifyingResume;
    public void SetResumeCheck(Func<bool> verify) => _verifyResume = verify;
    internal ScrollRecovery ScrollRecovery { get; } = new();
    internal int CaptureGeneration => _captureSource.Generation + _focusGeneration;
    internal bool IsForeground => NativeMethods.GetForegroundWindow() == _handle && !NativeMethods.IsIconic(_handle);
    internal bool GeometryMatches => GetClientMetrics(_handle).ScreenRect == _clientScreenRect
        && Dpi == NativeMethods.TryGetDpiForWindow(_handle);
    private Rectangle _clientScreenRect;
    private float _coordinateScale = 1f;
    private Point _cursor;
    private long _wheelEpoch;
    private long _clickSequence;
    private bool _disposed;

    private GameWindow(IntPtr handle, ClientMetrics metrics)
    {
        _handle = handle;
        _clientScreenRect = metrics.ScreenRect;
        _coordinateScale = metrics.Scale;
        Dpi = NativeMethods.TryGetDpiForWindow(handle);
    }

    public Rectangle ClientScreenRect => _clientScreenRect;
    public int Dpi { get; private set; }
    public float CoordinateScale => _coordinateScale;
    public string ActiveCaptureMode => _captureSource.Name;
    public string ActiveFrameBackend => _captureSource.FrameBackendName;
    internal long WheelEpoch => _wheelEpoch;
    internal LeftClickRecord? LastLeftClick { get; private set; }
    internal string LastCaptureDiagnostic => _captureSource.LastFrameDiagnostic;
    internal long DxgiCachedFrameCount => _captureSource.DxgiCachedFrameCount;
    internal long DxgiStallCount => _captureSource.DxgiStallCount;

    public static GameWindow Find(string processName)
    {
        NativeMethods.TryEnablePerMonitorDpiAwareness();

        var processes = Process.GetProcessesByName(processName);
        try
        {
            var process = processes.FirstOrDefault(p =>
            {
                try
                {
                    return string.Equals(p.ProcessName, processName, StringComparison.OrdinalIgnoreCase)
                        && p.MainWindowHandle != IntPtr.Zero;
                }
                catch
                {
                    return false;
                }
            });

            if (process is null)
                throw new ScannerFailureException("game_not_found", "未找到绝区零窗口",
                    $"未找到游戏窗口进程：{processName}", "请启动游戏并进入驱动盘仓库后重试。");

            if (NativeMethods.RequiresElevationForProcess(process.Id))
            {
                throw new ScannerElevationRequiredException(
                    $"游戏进程 {processName} 的权限高于当前扫描器，普通权限无法可靠截图或发送输入。");
            }

            return new GameWindow(process.MainWindowHandle, GetClientMetrics(process.MainWindowHandle));
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    public void BringToFront()
    {
        if (NativeMethods.IsIconic(_handle)) NativeMethods.ShowWindow(_handle, NativeMethods.SwRestore);
        NativeMethods.SetForegroundWindow(_handle);
    }

    internal async Task CalibrateAsync(CancellationToken token)
    {
        _token = token;
        var watch = Stopwatch.StartNew();
        var matches = 0;
        while (watch.ElapsedMilliseconds < FocusWaitMilliseconds)
        {
            token.ThrowIfCancellationRequested();
            if (IsForeground)
            {
                var metrics = GetClientMetrics(_handle);
                var dpi = NativeMethods.TryGetDpiForWindow(_handle);
                matches = metrics.ScreenRect == _clientScreenRect && dpi == Dpi ? matches + 1 : 0;
                _clientScreenRect = metrics.ScreenRect;
                _coordinateScale = metrics.Scale;
                Dpi = dpi;
                if (matches >= 2 && _clientScreenRect.Width > 0 && _clientScreenRect.Height > 0) return;
            }
            else matches = 0;
            await Task.Delay(60, token);
        }
        throw WindowLost("请切回游戏，等待窗口稳定后重试。");
    }

    private static ScannerFailureException WindowLost(string reason) =>
        new("warehouse_context_lost", "游戏窗口发生变化", reason, "请保持游戏窗口可见，重新开始扫描。");

    private void CheckWindow(bool allowPause = true)
    {
        _token.ThrowIfCancellationRequested();
        if (!IsForeground)
        {
            if (!allowPause || _verifyingResume) throw WindowLost("游戏已离开前台。");
            _log?.Invoke($"WINDOW_PAUSE reason=focus_lost, timeoutMs={FocusWaitMilliseconds}");
            FocusStatus?.Invoke("扫描已暂停，请切回游戏中的驱动盘仓库。");
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < FocusWaitMilliseconds)
            {
                if (IsForeground)
                {
                    Wait(100);
                    if (IsForeground) break;
                }
                Wait(60);
            }
            if (!IsForeground) throw WindowLost("请切回游戏。");
            _verifyingResume = true;
            try
            {
                if (!GeometryMatches || (_verifyResume is not null && !_verifyResume()))
                    throw WindowLost("切回游戏后无法确认原来的列表位置，已保留识别结果。");
            }
            finally { _verifyingResume = false; }
            _activeClock.Exclude(watch.ElapsedMilliseconds);
            _focusGeneration++;
            _invalidateGuard?.Invoke();
            _log?.Invoke($"WINDOW_RESUME elapsedMs={watch.ElapsedMilliseconds}");
            FocusStatus?.Invoke("已切回游戏，正在核对仓库位置。");
        }
        if (!GeometryMatches) throw WindowLost("扫描期间窗口位置或尺寸发生了变化。");
    }

    private void Wait(int ms)
    {
        if (_token.WaitHandle.WaitOne(ms)) _token.ThrowIfCancellationRequested();
    }

    internal static bool IsTargetValid(Rectangle bounds, Point expected, Point actual) =>
        bounds.Contains(expected) && bounds.Contains(actual)
        && Math.Abs(expected.X - actual.X) <= 2 && Math.Abs(expected.Y - actual.Y) <= 2;

    private enum InputTarget { Ready, Unavailable, Displaced, Obscured }

    private InputTarget ReadTarget()
    {
        CheckWindow(allowPause: false);
        if (!NativeMethods.GetCursorPos(out var point)) return InputTarget.Unavailable;
        if (!IsTargetValid(_clientScreenRect, _cursor, new Point(point.X, point.Y))) return InputTarget.Displaced;
        return NativeMethods.GetAncestor(NativeMethods.WindowFromPoint(point), 2) == _handle
            ? InputTarget.Ready : InputTarget.Obscured;
    }

    internal static bool AwaitOriginalTarget(Func<bool> sample, Action<int> wait)
    {
        int matches = 0;
        for (int i = 0; i < 8; i++)
        {
            wait(25);
            matches = sample() ? matches + 1 : 0;
            if (matches == 2) return true;
        }
        return false;
    }

    private bool VerifyTarget(bool allowRecheck = false)
    {
        var target = ReadTarget();
        if (target == InputTarget.Ready) return true;
        // Never pull the cursor back. Only an unissued cell click may wait.
        // Wheel gestures and drags continue to fail immediately.
        if (allowRecheck && _verifyResume is { } verify && _inputGuard is not null)
        {
            var generation = CaptureGeneration;
            _log?.Invoke($"INPUT_TARGET_WAIT reason={target}");
            if (AwaitOriginalTarget(() => ReadTarget() == InputTarget.Ready, Wait))
            {
                _invalidateGuard?.Invoke();
                EnsureInputAllowed();
                if (generation == CaptureGeneration && verify() && generation == CaptureGeneration
                    && ReadTarget() == InputTarget.Ready)
                {
                    _log?.Invoke("INPUT_TARGET_RESTORED");
                    if (ReadTarget() == InputTarget.Ready) return false;
                }
            }
        }
        throw WindowLost("鼠标位置已改变或游戏被遮挡。");
    }

    public void ConfigureCaptureMode(CaptureMode mode, Action<string>? log = null)
    {
        _log = log;
        _captureSource.ConfigureLog(log);
        if (mode == CaptureMode.Gdi)
        {
            SwitchCaptureSource(new GdiCaptureSource());
            log?.Invoke($"Capture backend active: gdi. captureFrameBackend={_captureSource.FrameBackendName}");
            return;
        }

        try
        {
            var framePolicy = DxgiFrameBackendPolicy.Current;
            // Release the old duplication session before creating one for the new bounds.
            if (ActiveCaptureMode == "dxgi") SwitchCaptureSource(new GdiCaptureSource());
            SwitchCaptureSource(DxgiDesktopCaptureSource.Create(_clientScreenRect));
            log?.Invoke($"Capture backend active: dxgi. client={_clientScreenRect}, dxgiFramePolicy={framePolicy.Name}, captureFrameBackend={_captureSource.FrameBackendName}");
        }
        catch (Exception ex)
        {
            var framePolicy = DxgiFrameBackendPolicy.Current;
            SwitchCaptureSource(new GdiCaptureSource());
            log?.Invoke($"Capture backend fallback: requested=dxgi, active=gdi, dxgiFramePolicy={framePolicy.Name}, captureFrameBackend={_captureSource.FrameBackendName}, reason={ex.GetType().Name}: {ex.Message}");
        }
    }

    public void LeftClick(Point point, int durationMs = 0)
    {
        MoveCursor(point);
        EnsureInputAllowed();
        SendLeftClick(durationMs);
    }

    public void LeftClickCurrent(int durationMs = 0)
    {
        EnsureInputAllowed();
        SendLeftClick(durationMs);
    }

    // False always means zero input was dispatched. Even successful pointer
    // recovery invalidates colour, border and panel samples taken beforehand.
    internal bool ProbeStillValid(InputFrame frame, int sampledGeneration)
    {
        EnsureInputAllowed(frame);
        return sampledGeneration == CaptureGeneration && VerifyTarget(allowRecheck: true);
    }

    internal bool TryClickProbedCell(InputFrame frame, int sampledGeneration)
    {
        if (!ProbeStillValid(frame, sampledGeneration)) return false;
        DispatchLeftClick(0);
        return true;
    }

    private void SendLeftClick(int durationMs)
    {
        VerifyTarget();
        DispatchLeftClick(durationMs);
    }

    private void DispatchLeftClick(int durationMs)
    {
        NativeMethods.mouse_event(NativeMethods.MouseEventLeftDown, 0, 0, 0, UIntPtr.Zero);
        try
        {
            if (durationMs > 0) Wait(durationMs);
        }
        finally
        {
            NativeMethods.mouse_event(NativeMethods.MouseEventLeftUp, 0, 0, 0, UIntPtr.Zero);
        }
        LastLeftClick = new LeftClickRecord(_cursor, _wheelEpoch, ++_clickSequence, Stopwatch.GetTimestamp());
    }

    public void MouseWheel(int delta) => TryMouseWheel(delta, null);

    internal bool TryMouseWheel(int delta, Func<bool>? validate)
    {
        EnsureInputAllowed();
        VerifyTarget();
        // Focus may have been restored inside the guard. A delayed first tick
        // can land there, invalidating the permission to send a second one.
        if (validate is not null)
        {
            var generation = CaptureGeneration;
            if (!validate()) return false;
            VerifyTarget();
            if (generation != CaptureGeneration) return false;
        }
        _wheelEpoch++;
        NativeMethods.mouse_event(NativeMethods.MouseEventWheel, 0, 0, delta, UIntPtr.Zero);
        return true;
    }

    public void LeftDrag(Point start, Point end, int durationMs = 120, int pickupMs = 0)
    {
        MoveCursor(start);
        if (pickupMs > 0) Wait(pickupMs);
        EnsureInputAllowed();
        VerifyTarget();
        _wheelEpoch++;
        NativeMethods.mouse_event(NativeMethods.MouseEventLeftDown, 0, 0, 0, UIntPtr.Zero);
        try
        {
            if (pickupMs > 0) Wait(pickupMs);
            var steps = Math.Max(4, durationMs / 16);
            for (var i = 1; i <= steps; i++)
            {
                VerifyTarget();
                PlaceCursor(new Point(start.X + (end.X - start.X) * i / steps,
                    start.Y + (end.Y - start.Y) * i / steps));
                Wait(Math.Max(1, durationMs / steps));
            }
        }
        finally
        {
            NativeMethods.mouse_event(NativeMethods.MouseEventLeftUp, 0, 0, 0, UIntPtr.Zero);
        }
    }

    public void MoveCursor(Point point)
    {
        CheckWindow();
        PlaceCursor(point);
    }

    private void PlaceCursor(Point point)
    {
        if (!_clientScreenRect.Contains(point) || !NativeMethods.SetCursorPos(point.X, point.Y))
            throw WindowLost("无法定位游戏内的目标位置。");
        _cursor = point;
    }

    LeftClickRecord? INavigationWindow.LastLeftClick => LastLeftClick;
    long INavigationWindow.WheelEpoch => WheelEpoch;
    string INavigationWindow.LastCaptureDiagnostic => LastCaptureDiagnostic;
    ScrollRecovery INavigationWindow.ScrollRecovery => ScrollRecovery;
    bool INavigationWindow.TryMouseWheel(int delta, Func<bool>? validate) => TryMouseWheel(delta, validate);
    long IPanelWindow.ActiveMilliseconds => ActiveMilliseconds;
    double IPanelWindow.AcquireMilliseconds => AcquireMilliseconds;
    int IPanelWindow.CaptureGeneration => CaptureGeneration;
    CapturedFrame IPanelWindow.CaptureFrame(Rectangle bounds) => CaptureFrame(bounds);
    CapturedFrame IPanelWindow.CaptureStaticFrame(Rectangle bounds) => CaptureStaticFrame(bounds);
    CapturedFrame? IPanelWindow.CropCurrent(Rectangle bounds, long sequence, int generation)
        => CropCurrent(bounds, sequence, generation);
    bool IPanelWindow.TryClickProbedCell(InputFrame frame, int generation) => TryClickProbedCell(frame, generation);
    int[] IPanelWindow.CaptureSelectionSamples(Rectangle bounds)
    {
        using var image = new Bitmap(bounds.Width, bounds.Height);
        using (var graphics = Graphics.FromImage(image))
            graphics.CopyFromScreen(bounds.Location, Point.Empty, image.Size);
        return SelectionVisualProbe.CreateSamples(image);
    }

    internal CapturedFrame CaptureStaticFrame(Rectangle bounds)
    {
        var frame = CaptureFrame(bounds);
        if (frame.IsNewFrame) return frame;
        frame.Dispose();
        using var gdi = new GdiCaptureSource();
        return gdi.CaptureFrame(bounds);
    }

    public Bitmap Capture(Rectangle screenRect)
    {
        using var frame = CaptureStaticFrame(screenRect);
        return frame.ToBitmap();
    }

    internal CapturedFrame CaptureFrame(Rectangle screenRect)
    {
        _token.ThrowIfCancellationRequested();
        if (_inputGuard is not null && !IsForeground) CheckWindow();
        var frame = _captureSource.CaptureFrame(screenRect);
        if (_inputGuard is null || IsForeground) return frame;
        frame.Dispose();
        CheckWindow();
        return _captureSource.CaptureFrame(screenRect);
    }

    internal bool TryCapture(Rectangle screenRect, out Bitmap? image)
    {
        return _captureSource.TryCapture(screenRect, out image);
    }

    public Color GetPixel(Point point)
    {
        return _captureSource.GetPixel(point);
    }

    public Point ToScreenPoint(PointF normalized, bool clientToScreen = true)
    {
        return MapToScreenPoint(_clientScreenRect, normalized, Dpi, clientToScreen);
    }

    internal void ConfigureInputGuard(Action<InputFrame>? inputGuard, Action? invalidate = null)
    {
        _inputGuard = inputGuard;
        _invalidateGuard = invalidate;
    }

    private void EnsureInputAllowed(InputFrame frame = default)
    {
        // A pause during the guard itself invalidates its cached decision.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            CheckWindow();
            var generation = _focusGeneration;
            _inputGuard?.Invoke(frame);
            if (generation == _focusGeneration) return;
        }
        throw WindowLost("游戏前台状态反复变化，已停止输入。");
    }

    internal static Point MapToScreenPoint(
        Rectangle clientScreenRect,
        PointF normalized,
        int dpi,
        bool clientToScreen = true)
    {
        _ = dpi;
        var x = (int)Math.Round(normalized.X * clientScreenRect.Width);
        var y = (int)Math.Round(normalized.Y * clientScreenRect.Height);
        return clientToScreen ? new Point(clientScreenRect.X + x, clientScreenRect.Y + y) : new Point(x, y);
    }

    public Rectangle ToScreenRectangle(RectangleF normalized)
    {
        var x = (int)Math.Round(normalized.X * _clientScreenRect.Width);
        var y = (int)Math.Round(normalized.Y * _clientScreenRect.Height);
        var width = Math.Max(1, (int)Math.Round(normalized.Width * _clientScreenRect.Width));
        var height = Math.Max(1, (int)Math.Round(normalized.Height * _clientScreenRect.Height));
        return new Rectangle(_clientScreenRect.X + x, _clientScreenRect.Y + y, width, height);
    }

    public Size ToClientSize(SizeF normalized)
    {
        return new Size(
            Math.Max(1, (int)Math.Round(normalized.Width * _clientScreenRect.Width)),
            Math.Max(1, (int)Math.Round(normalized.Height * _clientScreenRect.Height)));
    }

    private static ClientMetrics GetClientMetrics(IntPtr handle)
    {
        if (!NativeMethods.GetClientRect(handle, out var nativeRect))
        {
            throw new InvalidOperationException("无法读取游戏客户区。");
        }

        Rectangle client = nativeRect;
        var point = new NativePoint { X = client.X, Y = client.Y };
        if (!NativeMethods.ClientToScreen(handle, ref point))
        {
            throw new InvalidOperationException("无法换算游戏窗口坐标。");
        }

        var logicalClientScreen = new Rectangle(point.X, point.Y, client.Width, client.Height);
        // CopyFromScreen and SetCursorPos operate in the same coordinate space that
        // ClientToScreen returns for this process. Converting it again by DPI makes
        // high-DPI secondary monitors overshoot the lower rows.
        return new ClientMetrics(logicalClientScreen, 1f);
    }

    private void SwitchCaptureSource(IWindowCaptureSource captureSource)
    {
        _captureSource.Replace(captureSource);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _captureSource.Dispose();
    }

    private readonly record struct ClientMetrics(Rectangle ScreenRect, float Scale);
}

public sealed class ScannerElevationRequiredException : InvalidOperationException, IScannerFailureException
{
    public ScannerElevationRequiredException(string message)
        : base(message)
    {
    }

    public string Code => "elevation_required";
    public string Title => "需要管理员权限";
    public string Remedy => "请以管理员权限重启扫描器；只有这一次启动会请求 UAC。";
    public bool Retryable => true;
    public IReadOnlyDictionary<string, object?> DiagnosticDetails { get; } =
        new Dictionary<string, object?>();
}
