using System.Buffers;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DXGI.DXGI;

namespace ZZZScannerNext.Scanning;

internal interface IWindowCaptureSource : IDisposable
{
    string Name { get; }
    string FrameBackendName { get; }
    string LastFrameDiagnostic => "na";
    int Generation => 0;
    long DxgiCachedFrameCount => 0;
    long DxgiStallCount => 0;
    CapturedFrame CaptureFrame(Rectangle screenRect);
    Bitmap Capture(Rectangle screenRect);
    Color GetPixel(Point point);
}

internal static class FrameFreshness
{
    public static bool IsDistinctNewFrame(bool isNewFrame, long frameSequence, long previousSequence)
    {
        if (!isNewFrame)
        {
            return false;
        }

        return frameSequence == 0 || frameSequence != previousSequence;
    }

    public static bool IsDistinctNewFrame(CapturedFrame frame, long previousSequence) =>
        IsDistinctNewFrame(frame.IsNewFrame, frame.FrameSequence, previousSequence);
}

internal sealed class DxgiStallException(string message, double stalledMilliseconds, long cachedFrameCount, long stallCount, Exception? inner = null)
    : TimeoutException(message, inner)
{
    public double StalledMilliseconds { get; } = stalledMilliseconds;
    public long CachedFrameCount { get; } = cachedFrameCount;
    public long StallCount { get; } = stallCount;
}

internal sealed class DxgiTimeoutCacheState(int stallTimeoutMs = DxgiTimeoutCacheState.DefaultStallTimeoutMs)
{
    public const int DefaultStallTimeoutMs = 1000;
    public const int MinStallTimeoutMs = 100;
    public const int MaxStallTimeoutMs = 10000;

    private readonly int _stallTimeoutMs = Math.Clamp(stallTimeoutMs, MinStallTimeoutMs, MaxStallTimeoutMs);
    private double? _consecutiveTimeoutStartMs;

    public int StallTimeoutMs => _stallTimeoutMs;
    public long FrameSequence { get; private set; }
    public bool HasCachedFrame { get; private set; }
    public int Generation { get; private set; }
    public long PointerOnlyCount { get; private set; }

    public void Invalidate()
    {
        Generation++;
        HasCachedFrame = false;
        // Preserve both the sequence and the stall deadline across rebuilds.
    }

    public bool ObserveDesktop(long presentTime, long accumulatedFrames)
    {
        if (presentTime <= 0 || accumulatedFrames <= 0)
        {
            PointerOnlyCount++;
            return false;
        }
        RecordNewFrame();
        return true;
    }
    public long CachedFrameCount { get; private set; }
    public long StallCount { get; private set; }

    public static int ResolveConfiguredStallTimeoutMs(string? envValue) =>
        int.TryParse(envValue, out var parsed)
            ? Math.Clamp(parsed, MinStallTimeoutMs, MaxStallTimeoutMs)
            : DefaultStallTimeoutMs;

    public long RecordNewFrame()
    {
        _consecutiveTimeoutStartMs = null;
        HasCachedFrame = true;
        return ++FrameSequence;
    }

    public bool TryUseCachedFrameOnTimeout(double attemptStartMs, double nowMs, out double stalledMs)
    {
        _consecutiveTimeoutStartMs ??= attemptStartMs;
        stalledMs = Math.Max(0, nowMs - _consecutiveTimeoutStartMs.Value);
        if (stalledMs >= _stallTimeoutMs)
        {
            StallCount++;
            return false;
        }

        if (!HasCachedFrame)
        {
            return false;
        }

        CachedFrameCount++;
        return true;
    }

    public bool IsStalled(double attemptStartMs, double nowMs, out double stalledMs)
    {
        _consecutiveTimeoutStartMs ??= attemptStartMs;
        stalledMs = Math.Max(0, nowMs - _consecutiveTimeoutStartMs.Value);
        if (stalledMs >= _stallTimeoutMs)
        {
            StallCount++;
            return true;
        }

        return false;
    }
}

internal readonly record struct DxgiFrameBackendPolicy(bool UseRawFrames, string Name)
{
    public static DxgiFrameBackendPolicy Resolve(string? configuredValue)
    {
        if (string.Equals(configuredValue, "0", StringComparison.OrdinalIgnoreCase))
        {
            return new DxgiFrameBackendPolicy(false, "forced-bitmap");
        }

        if (string.Equals(configuredValue, "1", StringComparison.OrdinalIgnoreCase))
        {
            return new DxgiFrameBackendPolicy(true, "forced-raw");
        }

        return new DxgiFrameBackendPolicy(true, "default-raw");
    }

    public static DxgiFrameBackendPolicy Current =>
        Resolve(Environment.GetEnvironmentVariable("ZZZ_SCANNER_DXGI_RAW"));
}

internal sealed class CaptureSourceCoordinator : IDisposable
{
    private readonly object _sync = new();
    private readonly Func<IWindowCaptureSource> _fallbackFactory;
    private IWindowCaptureSource _source;
    private Action<string>? _log;
    private int _foregroundWaiters;
    private int _priorGenerations;
    public int Generation { get { lock (_sync) return _priorGenerations + _source.Generation; } }
    private long _archivedDxgiCachedFrameCount;
    private long _archivedDxgiStallCount;
    private bool _disposed;

    public CaptureSourceCoordinator(
        IWindowCaptureSource source,
        Func<IWindowCaptureSource>? fallbackFactory = null)
    {
        _source = source;
        _fallbackFactory = fallbackFactory ?? (static () => new GdiCaptureSource());
    }

    public long DxgiCachedFrameCount
    {
        get
        {
            lock (_sync)
            {
                return _archivedDxgiCachedFrameCount + _source.DxgiCachedFrameCount;
            }
        }
    }

    public long DxgiStallCount
    {
        get
        {
            lock (_sync)
            {
                return _archivedDxgiStallCount + _source.DxgiStallCount;
            }
        }
    }

    public string Name
    {
        get
        {
            lock (_sync)
            {
                return _source.Name;
            }
        }
    }

    public string FrameBackendName
    {
        get
        {
            lock (_sync)
            {
                return _source.FrameBackendName;
            }
        }
    }

    public string LastFrameDiagnostic
    {
        get
        {
            lock (_sync)
            {
                return _source.LastFrameDiagnostic;
            }
        }
    }

    public void ConfigureLog(Action<string>? log)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            _log = log;
        }
    }

    public void Replace(IWindowCaptureSource source)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            ReplaceCore(source);
        }
    }

    public Bitmap Capture(Rectangle screenRect) =>
        Execute("Capture", source => source.Capture(screenRect));

    public CapturedFrame CaptureFrame(Rectangle screenRect) =>
        Execute("CaptureFrame", source => source.CaptureFrame(screenRect));

    public double AcquireMilliseconds
    {
        get { lock (_sync) return (_source as DxgiDesktopCaptureSource)?.AcquireMilliseconds ?? 0; }
    }

    // A secondary crop belongs to an already verified desktop frame. Never acquire
    // a second frame here or present it as another independent observation.
    public CapturedFrame? CropCurrent(Rectangle bounds, long sequence, int generation)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            if (Generation != generation || _source is not DxgiDesktopCaptureSource dxgi) return null;
            return dxgi.CropCurrent(bounds, sequence);
        }
    }

    public Color GetPixel(Point point) =>
        Execute("GetPixel", source => source.GetPixel(point));

    public bool TryCapture(Rectangle screenRect, out Bitmap? image)
    {
        image = null;
        if (Volatile.Read(ref _foregroundWaiters) != 0)
        {
            return false;
        }

        if (!Monitor.TryEnter(_sync))
        {
            return false;
        }

        try
        {
            if (Volatile.Read(ref _foregroundWaiters) != 0)
            {
                return false;
            }

            image = ExecuteCore("Capture", source => source.Capture(screenRect));
            return true;
        }
        finally
        {
            Monitor.Exit(_sync);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _source.Dispose();
        }
    }

    private T Execute<T>(string operation, Func<IWindowCaptureSource, T> action)
    {
        Interlocked.Increment(ref _foregroundWaiters);
        Monitor.Enter(_sync);
        Interlocked.Decrement(ref _foregroundWaiters);
        try
        {
            return ExecuteCore(operation, action);
        }
        finally
        {
            Monitor.Exit(_sync);
        }
    }

    private T ExecuteCore<T>(string operation, Func<IWindowCaptureSource, T> action)
    {
        ThrowIfDisposed();
        try
        {
            return action(_source);
        }
        catch (Exception ex) when (_source is not GdiCaptureSource)
        {
            var activeName = _source.Name;
            if (ex is DxgiStallException stall)
            {
                _log?.Invoke($"CAPTURE_DXGI_STALL: operation={operation}, active={activeName}, stalledMs={stall.StalledMilliseconds:F0}, cachedFrames={stall.CachedFrameCount}, stallCount={stall.StallCount}, reason={stall.Message}");
            }
            else if (string.Equals(activeName, "dxgi", StringComparison.OrdinalIgnoreCase))
            {
                _archivedDxgiStallCount++;
                _log?.Invoke($"CAPTURE_DXGI_STALL: operation={operation}, active={activeName}, cachedFrames={_source.DxgiCachedFrameCount}, stallCount={_archivedDxgiStallCount + _source.DxgiStallCount}, reason={ex.GetType().Name}: {ex.Message}");
            }

            ReplaceCore(_fallbackFactory());
            var frameDetail = operation == "CaptureFrame"
                ? $", captureFrameBackend={_source.FrameBackendName}"
                : string.Empty;
            _log?.Invoke($"Capture backend fallback during {operation}: active={activeName}, fallback={_source.Name}{frameDetail}, reason={ex.GetType().Name}: {ex.Message}");
            return action(_source);
        }
    }

    private void ReplaceCore(IWindowCaptureSource source)
    {
        _priorGenerations += _source.Generation + 1;
        var previous = _source;
        _archivedDxgiCachedFrameCount += previous.DxgiCachedFrameCount;
        _archivedDxgiStallCount += previous.DxgiStallCount;
        _source = source;
        previous.Dispose();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}

internal abstract class CapturedFrame : IDisposable
{
    public abstract int Width { get; }
    public abstract int Height { get; }
    public abstract string BackendName { get; }
    public virtual bool IsNewFrame => true;
    public virtual long FrameSequence => 0;
    public Size Size => new(Width, Height);
    public abstract Color GetPixel(int x, int y);
    public abstract Bitmap ToBitmap();
    public abstract void Dispose();
}

internal sealed class GdiCaptureSource : IWindowCaptureSource
{
    public string Name => "gdi";
    public string FrameBackendName => "bitmap-fallback";

    public CapturedFrame CaptureFrame(Rectangle screenRect)
    {
        return new BitmapCapturedFrame(Capture(screenRect), FrameBackendName);
    }

    public Bitmap Capture(Rectangle screenRect)
    {
        var image = new Bitmap(screenRect.Width, screenRect.Height);
        try
        {
            using var graphics = Graphics.FromImage(image);
            graphics.CopyFromScreen(screenRect.Location, Point.Empty, screenRect.Size);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    public Color GetPixel(Point point)
    {
        using var image = new Bitmap(1, 1);
        using var graphics = Graphics.FromImage(image);
        graphics.CopyFromScreen(point, Point.Empty, image.Size);
        return image.GetPixel(0, 0);
    }

    public void Dispose()
    {
    }
}

internal sealed class DxgiDesktopCaptureSource : IWindowCaptureSource
{
    private const int AcquireTimeoutMs = 80;
    private const int MaxCachedStagingTextures = 16;

    private readonly IDXGIFactory1 _factory;
    private readonly IDXGIAdapter1 _adapter;
    private readonly IDXGIOutput _output;
    private readonly IDXGIOutput1 _output1;
    private IDXGIOutputDuplication _duplication;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly Rectangle _desktopBounds;
    private readonly DxgiTimeoutCacheState _timeoutState;
    public int Generation => _timeoutState.Generation;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<Size, ID3D11Texture2D> _stagingTextures = new();
    private ID3D11Texture2D? _desktopCacheTexture;
    private uint _desktopCacheWidth;
    private uint _desktopCacheHeight;
    private Format _desktopCacheFormat;
    private long _lastPresentTime;
    private bool _needsDuplicationReset;
    private bool _disposed;
    private string _lastFrameDiagnostic = "na";

    private DxgiDesktopCaptureSource(
        IDXGIFactory1 factory,
        IDXGIAdapter1 adapter,
        IDXGIOutput output,
        IDXGIOutput1 output1,
        IDXGIOutputDuplication duplication,
        ID3D11Device device,
        ID3D11DeviceContext context,
        Rectangle desktopBounds,
        int stallTimeoutMs)
    {
        _factory = factory;
        _adapter = adapter;
        _output = output;
        _output1 = output1;
        _duplication = duplication;
        _device = device;
        _context = context;
        _desktopBounds = desktopBounds;
        _timeoutState = new DxgiTimeoutCacheState(stallTimeoutMs);
    }

    public string Name => "dxgi";
    public string FrameBackendName => FramePolicy.UseRawFrames ? "dxgi-raw" : "bitmap-fallback";
    public string LastFrameDiagnostic => _lastFrameDiagnostic;
    public long DxgiCachedFrameCount => _timeoutState.CachedFrameCount;
    public long DxgiStallCount => _timeoutState.StallCount;

    private static DxgiFrameBackendPolicy FramePolicy => DxgiFrameBackendPolicy.Current;

    public static DxgiDesktopCaptureSource Create(Rectangle clientScreenRect, int? stallTimeoutMs = null)
    {
        var resolvedStallTimeoutMs = stallTimeoutMs is int configured
            ? Math.Clamp(configured, DxgiTimeoutCacheState.MinStallTimeoutMs, DxgiTimeoutCacheState.MaxStallTimeoutMs)
            : DxgiTimeoutCacheState.ResolveConfiguredStallTimeoutMs(Environment.GetEnvironmentVariable("ZZZ_SCANNER_DXGI_STALL_TIMEOUT_MS"));
        var factory = CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? selectedAdapter = null;
        IDXGIOutput? selectedOutput = null;
        Rectangle selectedBounds = Rectangle.Empty;
        var selectedArea = 0;

        for (var adapterIndex = 0u; factory.EnumAdapters1(adapterIndex, out var adapter).Success; adapterIndex++)
        {
            try
            {
                for (var outputIndex = 0u; adapter.EnumOutputs(outputIndex, out var output).Success; outputIndex++)
                {
                    var desc = output.Description;
                    var bounds = Rectangle.FromLTRB(
                        desc.DesktopCoordinates.Left,
                        desc.DesktopCoordinates.Top,
                        desc.DesktopCoordinates.Right,
                        desc.DesktopCoordinates.Bottom);
                    var area = IntersectionArea(bounds, clientScreenRect);
                    if (area <= selectedArea)
                    {
                        output.Dispose();
                        continue;
                    }

                    selectedOutput?.Dispose();
                    if (selectedAdapter is not null && !ReferenceEquals(selectedAdapter, adapter))
                    {
                        selectedAdapter.Dispose();
                    }

                    selectedAdapter = adapter;
                    selectedOutput = output;
                    selectedBounds = bounds;
                    selectedArea = area;
                }
            }
            finally
            {
                if (!ReferenceEquals(adapter, selectedAdapter))
                {
                    adapter?.Dispose();
                }
            }
        }

        if (selectedAdapter is null || selectedOutput is null || selectedArea <= 0)
        {
            selectedAdapter?.Dispose();
            selectedOutput?.Dispose();
            factory.Dispose();
            throw new InvalidOperationException($"DXGI 初始化失败：找不到覆盖游戏客户区 {clientScreenRect} 的显示器。");
        }

        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        IDXGIOutput1? output1 = null;
        IDXGIOutputDuplication? duplication = null;
        try
        {
            var result = D3D11CreateDevice(
                selectedAdapter,
                DriverType.Unknown,
                DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0],
                out device,
                out _,
                out context);
            result.CheckError();
            output1 = selectedOutput.QueryInterface<IDXGIOutput1>();
            duplication = output1.DuplicateOutput(device);
            return new DxgiDesktopCaptureSource(factory, selectedAdapter, selectedOutput, output1, duplication, device, context, selectedBounds, resolvedStallTimeoutMs);
        }
        catch
        {
            duplication?.Dispose();
            output1?.Dispose();
            context?.Dispose();
            device?.Dispose();
            selectedOutput.Dispose();
            selectedAdapter.Dispose();
            factory.Dispose();
            throw;
        }
    }

    public Bitmap Capture(Rectangle screenRect)
    {
        return CaptureBitmap(screenRect);
    }

    public CapturedFrame CaptureFrame(Rectangle screenRect)
    {
        return FramePolicy.UseRawFrames
            ? CaptureRawFrame(screenRect)
            : CaptureFromDesktop(screenRect, (texture, size, isNewFrame, frameSequence) =>
                new BitmapCapturedFrame(CopyTextureToBitmap(texture, size, isNewFrame, frameSequence), FrameBackendName, isNewFrame, frameSequence));
    }

    private Bitmap CaptureBitmap(Rectangle screenRect)
    {
        return CaptureFromDesktop(screenRect, CopyTextureToBitmap);
    }

    private CapturedFrame CaptureRawFrame(Rectangle screenRect)
    {
        return CaptureFromDesktop(screenRect, CopyTextureToFrame);
    }

    internal double AcquireMilliseconds { get; private set; }

    internal CapturedFrame? CropCurrent(Rectangle bounds, long sequence)
    {
        if (sequence <= 0 || sequence != _timeoutState.FrameSequence || !_timeoutState.HasCachedFrame
            || _desktopCacheTexture is null || !_desktopBounds.Contains(bounds) || _needsDuplicationReset)
            return null;
        bounds.Offset(-_desktopBounds.Left, -_desktopBounds.Top);
        var box = new Vortice.Mathematics.Box(bounds.Left, bounds.Top, 0, bounds.Right, bounds.Bottom, 1);
        try
        {
            var staging = EnsureStagingTexture(bounds.Size);
            _context.CopySubresourceRegion(staging, 0, 0, 0, 0, _desktopCacheTexture, 0, box);
            return CopyTextureToFrame(staging, bounds.Size, false, sequence);
        }
        catch (SharpGenException)
        {
            _needsDuplicationReset = true;
            return null;
        }
    }

    private T CaptureFromDesktop<T>(Rectangle screenRect, Func<ID3D11Texture2D, Size, bool, long, T> copy)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(DxgiDesktopCaptureSource));
        }

        var localRect = Rectangle.FromLTRB(
            screenRect.Left - _desktopBounds.Left,
            screenRect.Top - _desktopBounds.Top,
            screenRect.Right - _desktopBounds.Left,
            screenRect.Bottom - _desktopBounds.Top);
        if (localRect.Left < 0 || localRect.Top < 0 || localRect.Right > _desktopBounds.Width || localRect.Bottom > _desktopBounds.Height)
        {
            throw new InvalidOperationException($"DXGI 截图范围 {screenRect} 超出当前显示器范围 {_desktopBounds}。");
        }

        var sourceBox = new Vortice.Mathematics.Box(localRect.Left, localRect.Top, 0, localRect.Right, localRect.Bottom, 1);
        DxgiStallException Stall(double ms, Exception? inner = null) =>
            new($"DXGI 连续 {ms:F0}ms 没有更新桌面画面。", ms,
                _timeoutState.CachedFrameCount, _timeoutState.StallCount, inner);

        T Cached(string reason, double ms)
        {
            var staging = EnsureStagingTexture(screenRect.Size);
            _context.CopySubresourceRegion(staging, 0, 0, 0, 0, _desktopCacheTexture!, 0, sourceBox);
            _lastFrameDiagnostic = $"dxgiPresent=0;dxgiSeq={_timeoutState.FrameSequence};dxgiNew=False;source={reason};dxgiStallMs={ms:F0};pointerOnly={_timeoutState.PointerOnlyCount}";
            return copy(staging, screenRect.Size, false, _timeoutState.FrameSequence);
        }

        var rebuilt = false;
        while (true)
        {
            IDXGIResource? resource = null;
            var frameAcquired = false;
            var attemptStartMs = _clock.Elapsed.TotalMilliseconds;
            try
            {
                if (_needsDuplicationReset)
                {
                    rebuilt = true;
                    ResetDuplication();
                }

                var acquire = Stopwatch.GetTimestamp();
                var result = _duplication.AcquireNextFrame(AcquireTimeoutMs, out var frameInfo, out resource);
                AcquireMilliseconds += Stopwatch.GetElapsedTime(acquire).TotalMilliseconds;
                result.CheckError();
                frameAcquired = true;
                if (resource is null)
                    throw new InvalidOperationException("DXGI 未返回桌面资源。");

                _lastPresentTime = frameInfo.LastPresentTime;
                if (!_timeoutState.ObserveDesktop(_lastPresentTime, frameInfo.AccumulatedFrames))
                {
                    // AcquireNextFrame can succeed on a pointer-only update. Always release
                    // that acquisition, even if we do not have a usable texture yet.
                    if (_timeoutState.IsStalled(attemptStartMs, _clock.Elapsed.TotalMilliseconds, out var stalled))
                        throw Stall(stalled);
                    if (!_timeoutState.HasCachedFrame || _desktopCacheTexture is null) continue;
                    return Cached("pointer", stalled);
                }

                var frameSequence = _timeoutState.FrameSequence;
                using var texture = resource.QueryInterface<ID3D11Texture2D>();
                var cacheTexture = EnsureDesktopCacheTexture(texture.Description);
                _context.CopyResource(cacheTexture, texture);
                var staging = EnsureStagingTexture(screenRect.Size);
                _context.CopySubresourceRegion(staging, 0, 0, 0, 0, texture, 0, sourceBox);
                _lastFrameDiagnostic = $"dxgiPresent={_lastPresentTime};dxgiAccumulated={frameInfo.AccumulatedFrames};dxgiSeq={frameSequence};dxgiNew=True;generation={Generation}";
                return copy(staging, screenRect.Size, true, frameSequence);
            }
            catch (SharpGenException ex) when (!frameAcquired && ex.ResultCode == Vortice.DXGI.ResultCode.WaitTimeout)
            {
                if (_timeoutState.TryUseCachedFrameOnTimeout(attemptStartMs, _clock.Elapsed.TotalMilliseconds, out var stalled)
                    && _desktopCacheTexture is not null)
                    return Cached("timeout", stalled);
                if (stalled >= _timeoutState.StallTimeoutMs) throw Stall(stalled, ex);
            }
            catch (SharpGenException ex) when (!frameAcquired && !rebuilt &&
                (ex.ResultCode == Vortice.DXGI.ResultCode.InvalidCall || ex.ResultCode == Vortice.DXGI.ResultCode.AccessLost))
            {
                _needsDuplicationReset = true;
            }
            finally
            {
                if (frameAcquired)
                {
                    try
                    {
                        _duplication.ReleaseFrame().CheckError();
                    }
                    catch
                    {
                        // A release failure should not invalidate an already copied frame.
                        // The next capture rebuilds the duplication session before acquiring.
                        _needsDuplicationReset = true;
                    }
                }

                resource?.Dispose();
            }
        }
    }

    public Color GetPixel(Point point)
    {
        using var image = new Bitmap(1, 1);
        using var graphics = Graphics.FromImage(image);
        graphics.CopyFromScreen(point, Point.Empty, image.Size);
        return image.GetPixel(0, 0);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var staging in _stagingTextures.Values)
        {
            SafeDispose(staging);
        }

        _stagingTextures.Clear();
        SafeDispose(_desktopCacheTexture);
        _desktopCacheTexture = null;
        SafeDispose(_duplication);
        SafeDispose(_output1);
        SafeDispose(_output);
        SafeDispose(_context);
        SafeDispose(_device);
        SafeDispose(_adapter);
        SafeDispose(_factory);
    }

    private static void SafeDispose(IDisposable? disposable)
    {
        try
        {
            disposable?.Dispose();
        }
        catch
        {
        }
    }

    private void ResetDuplication()
    {
        _timeoutState.Invalidate();
        SafeDispose(_desktopCacheTexture);
        _desktopCacheTexture = null;
        SafeDispose(_duplication);

        _duplication = _output1.DuplicateOutput(_device);
        _needsDuplicationReset = false;
    }

    private ID3D11Texture2D EnsureDesktopCacheTexture(Texture2DDescription sourceDesc)
    {
        if (_desktopCacheTexture is not null
            && _desktopCacheWidth == sourceDesc.Width
            && _desktopCacheHeight == sourceDesc.Height
            && _desktopCacheFormat == sourceDesc.Format)
        {
            return _desktopCacheTexture;
        }

        SafeDispose(_desktopCacheTexture);
        _desktopCacheWidth = sourceDesc.Width;
        _desktopCacheHeight = sourceDesc.Height;
        _desktopCacheFormat = sourceDesc.Format;
        _desktopCacheTexture = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = sourceDesc.Width,
            Height = sourceDesc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = sourceDesc.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        });
        return _desktopCacheTexture;
    }

    private ID3D11Texture2D EnsureStagingTexture(Size size)
    {
        if (_stagingTextures.TryGetValue(size, out var cached))
        {
            return cached;
        }

        if (_stagingTextures.Count >= MaxCachedStagingTextures)
        {
            foreach (var existing in _stagingTextures.Values)
            {
                SafeDispose(existing);
            }

            _stagingTextures.Clear();
        }

        var created = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)size.Width,
            Height = (uint)size.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        });
        _stagingTextures[size] = created;
        return created;
    }

    private CapturedFrame CopyTextureToFrame(ID3D11Texture2D texture, Size size, bool isNewFrame, long frameSequence)
    {
        var mapped = _context.Map(texture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var rowBytes = checked(size.Width * 4);
            var byteLength = checked(rowBytes * size.Height);
            var buffer = ArrayPool<byte>.Shared.Rent(byteLength);
            try
            {
                for (var y = 0; y < size.Height; y++)
                    Marshal.Copy(IntPtr.Add(mapped.DataPointer, checked((int)(y * mapped.RowPitch))), buffer, y * rowBytes, rowBytes);
                return new BgraCapturedFrame(size.Width, size.Height, rowBytes, buffer, byteLength, FrameBackendName, isNewFrame, frameSequence);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(buffer);
                throw;
            }
        }
        finally
        {
            try
            {
                _context.Unmap(texture, 0);
            }
            catch
            {
                // Cleanup failures are handled by the next capture attempt or GDI fallback.
            }
        }
    }

    private Bitmap CopyTextureToBitmap(ID3D11Texture2D texture, Size size, bool isNewFrame, long frameSequence)
    {
        _ = isNewFrame;
        _ = frameSequence;
        var mapped = _context.Map(texture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
            try
            {
                var bounds = new Rectangle(0, 0, size.Width, size.Height);
                var data = bitmap.LockBits(bounds, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    var rowBytes = size.Width * 4;
                    var buffer = new byte[rowBytes];
                    for (var y = 0; y < size.Height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(mapped.DataPointer, checked((int)(y * mapped.RowPitch))), buffer, 0, rowBytes);
                        Marshal.Copy(buffer, 0, IntPtr.Add(data.Scan0, y * data.Stride), rowBytes);
                    }
                }
                finally
                {
                    bitmap.UnlockBits(data);
                }

                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }
        finally
        {
            try
            {
                _context.Unmap(texture, 0);
            }
            catch
            {
                // Cleanup failures are handled by the next capture attempt or GDI fallback.
            }
        }
    }

    private static int IntersectionArea(Rectangle a, Rectangle b)
    {
        var left = Math.Max(a.Left, b.Left);
        var top = Math.Max(a.Top, b.Top);
        var right = Math.Min(a.Right, b.Right);
        var bottom = Math.Min(a.Bottom, b.Bottom);
        return Math.Max(0, right - left) * Math.Max(0, bottom - top);
    }

}

internal sealed class BitmapCapturedFrame : CapturedFrame
{
    internal Bitmap BorrowBitmap => _bitmap ?? throw new ObjectDisposedException(nameof(BitmapCapturedFrame));
    private readonly string _backendName;
    private readonly bool _isNewFrame;
    private readonly long _frameSequence;
    private Bitmap? _bitmap;
    private bool _bitmapTaken;

    public BitmapCapturedFrame(Bitmap bitmap, string backendName, bool isNewFrame = true, long frameSequence = 0)
    {
        _bitmap = bitmap;
        _backendName = backendName;
        _isNewFrame = isNewFrame;
        _frameSequence = frameSequence;
    }

    public override int Width => _bitmap?.Width ?? 0;
    public override int Height => _bitmap?.Height ?? 0;
    public override string BackendName => _backendName;
    public override bool IsNewFrame => _isNewFrame;
    public override long FrameSequence => _frameSequence;

    public override Color GetPixel(int x, int y)
    {
        var bitmap = _bitmap ?? throw new ObjectDisposedException(nameof(BitmapCapturedFrame));
        return bitmap.GetPixel(x, y);
    }

    public override Bitmap ToBitmap()
    {
        var bitmap = _bitmap ?? throw new ObjectDisposedException(nameof(BitmapCapturedFrame));
        _bitmapTaken = true;
        return bitmap;
    }

    public override void Dispose()
    {
        if (!_bitmapTaken)
        {
            _bitmap?.Dispose();
        }

        _bitmap = null;
    }
}

internal sealed class BgraCapturedFrame : CapturedFrame
{
    private byte[]? _buffer;
    private readonly int _length;
    private readonly string _backendName;
    private readonly bool _isNewFrame;
    private readonly long _frameSequence;

    public BgraCapturedFrame(
        int width,
        int height,
        int stride,
        byte[] buffer,
        int length,
        string backendName,
        bool isNewFrame = true,
        long frameSequence = 0)
    {
        Width = width;
        Height = height;
        Stride = stride;
        _buffer = buffer;
        _length = length;
        _backendName = backendName;
        _isNewFrame = isNewFrame;
        _frameSequence = frameSequence;
    }

    public override int Width { get; }
    public override int Height { get; }
    public int Stride { get; }
    public override string BackendName => _backendName;
    public override bool IsNewFrame => _isNewFrame;
    public override long FrameSequence => _frameSequence;

    internal ReadOnlySpan<byte> RawBytes
    {
        get
        {
            var buffer = _buffer ?? throw new ObjectDisposedException(nameof(BgraCapturedFrame));
            return buffer.AsSpan(0, _length);
        }
    }

    public override Color GetPixel(int x, int y)
    {
        var buffer = _buffer ?? throw new ObjectDisposedException(nameof(BgraCapturedFrame));
        x = Math.Clamp(x, 0, Width - 1);
        y = Math.Clamp(y, 0, Height - 1);
        var offset = (y * Stride) + (x * 4);
        return Color.FromArgb(buffer[offset + 3], buffer[offset + 2], buffer[offset + 1], buffer[offset]);
    }

    public override Bitmap ToBitmap()
    {
        var buffer = _buffer ?? throw new ObjectDisposedException(nameof(BgraCapturedFrame));
        var bitmap = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
        try
        {
            var bounds = new Rectangle(0, 0, Width, Height);
            var data = bitmap.LockBits(bounds, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                var rowBytes = Width * 4;
                for (var y = 0; y < Height; y++)
                {
                    Marshal.Copy(buffer, y * Stride, IntPtr.Add(data.Scan0, y * data.Stride), rowBytes);
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    public override void Dispose()
    {
        var buffer = Interlocked.Exchange(ref _buffer, null);
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
