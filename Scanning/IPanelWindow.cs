using System.Drawing;

namespace ZZZScannerNext.Scanning;

// Only the window operations needed to observe a selection and its details.
// Replays supply their own frames, clock and clicks, with no desktop handle.
internal interface IPanelWindow
{
    Rectangle ClientScreenRect { get; }
    int Dpi { get; }
    string ActiveCaptureMode { get; }
    string ActiveFrameBackend { get; }
    long ActiveMilliseconds { get; }
    double AcquireMilliseconds { get; }
    int CaptureGeneration { get; }
    Rectangle ToScreenRectangle(RectangleF normalized);
    Point ToScreenPoint(PointF normalized, bool clientToScreen = true);
    void SetResumeCheck(Func<bool> verify);
    CapturedFrame CaptureFrame(Rectangle bounds);
    CapturedFrame CaptureStaticFrame(Rectangle bounds);
    CapturedFrame? CropCurrent(Rectangle bounds, long sequence, int generation);
    int[] CaptureSelectionSamples(Rectangle bounds);
    void MoveCursor(Point point);
    void LeftClick(Point point, int durationMs = 0);
    bool TryClickProbedCell(GameWindow.InputFrame frame, int sampledGeneration);
    Task DelayAsync(int milliseconds, CancellationToken token) => Task.Delay(milliseconds, token);
}
