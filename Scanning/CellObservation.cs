using System.Drawing;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Ocr;

namespace ZZZScannerNext.Scanning;

// Used only after a normal quality probe fails. A textured but unclassified
// slot cannot end a row. Empty requires three independent, flat observations.
internal sealed class CellObservation
{
    private int _empty;
    private int _matching;
    private string? _previous;
    public bool Empty => _empty >= 3;
    public bool Occupied => _textured >= 2;
    private int _textured;

    // Quality is encoded by the upgrade cap. Require two independent readings
    // of the entire level, never infer from the current level or a bare digit.
    // Unknown quality needs ordered handling, even when a filter is active.
    internal static bool ShouldCapture(string rarity, IReadOnlySet<string> selected) =>
        rarity == "pending" || selected.Contains(rarity);

    internal struct QualityReadings
    {
        private DriveDiscLevel? _first;

        // True means two valid readings. Null rarity then denotes a conflict.
        public bool Observe(OcrResult reading, out string? rarity)
        {
            rarity = null;
            if (reading.Score < .90f || DriveDiscLevel.Parse(reading.Text) is not { } level) return false;
            if (_first is null)
            {
                _first = level;
                return false;
            }
            if (_first == level) rarity = level.Rarity;
            return true;
        }
    }
    public string? Rarity => _matching >= 2 ? _previous : null;

    public void Observe(string? quality, bool textured)
    {
        _textured = textured ? _textured + 1 : 0;
        _empty = quality is null && !textured ? _empty + 1 : 0;
        _matching = quality is null ? 0 : quality == _previous ? _matching + 1 : 1;
        _previous = quality;
    }

    // Minimized/occluded GDI captures can be all black and nevertheless appear
    // stable. Reject the frame before it contributes any change or ROI votes.
    internal static bool HasPanelSignal(CapturedFrame frame)
    {
        for (int y = 1; y <= 5; y++)
        for (int x = 1; x <= 5; x++)
        {
            var pixel = frame.GetPixel(frame.Width * x / 6, frame.Height * y / 6);
            if (pixel.R > 8 || pixel.G > 8 || pixel.B > 8) return true;
        }
        return false;
    }

    public static bool HasCardFeatures(Bitmap patch)
    {
        var edges = 0;
        var samples = 0;
        var step = Math.Max(1, patch.Width / 24);
        for (var y = step; y < patch.Height; y += step)
        for (var x = step; x < patch.Width; x += step)
        {
            var center = patch.GetPixel(x, y).GetBrightness();
            if (Math.Abs(center - patch.GetPixel(x - step, y).GetBrightness()) > 0.08f
                || Math.Abs(center - patch.GetPixel(x, y - step).GetBrightness()) > 0.08f) edges++;
            samples++;
        }
        return samples == 0 || edges * 100 >= samples * 2;
    }
}
