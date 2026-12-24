using System.Drawing;

namespace ZZZScannerNext.Scanning;

// Only examine text inside an attribute field. Background fading can brighten
// every pixel in one direction. A changed glyph should both gain and lose ink.
internal static class PanelChangeEvidence
{
    private const int Columns = 48, Rows = 12;

    internal static byte[] Read(CapturedFrame frame, Rectangle rect)
    {
        var values = new byte[Rows * Columns];
        Sample(frame, rect, values);
        return values;
    }

    private static void Sample(CapturedFrame frame, Rectangle rect, Span<byte> values, int dx = 0, int dy = 0, ReadOnlySpan<byte> baseline = default)
    {
        for (int y = 0; y < Rows; y++)
        {
            var py = rect.Y + rect.Height * (y + 2) / (Rows + 4);
            for (int x = 0; x < Columns; x++)
            {
                var px = rect.X + rect.Width * (2 * x + 1) / (2 * Columns);
                // Translation can clip the last stroke. Pixels outside the shared
                // rectangle carry no information about whether the glyph changed.
                if (!rect.Contains(px + dx, py + dy))
                {
                    values[y * Columns + x] = baseline[y * Columns + x];
                    continue;
                }
                var pixel = frame.GetPixel(px + dx, py + dy);
                values[y * Columns + x] = (byte)((pixel.R * 299 + pixel.G * 587 + pixel.B * 114) / 1000);
            }
        }
    }

    // A stable one-pixel translation can produce both light and dark edges.
    // Only for ambiguous fields, try to explain the apparent edit by a rigid shift.
    internal static bool ConfirmedChange(ReadOnlySpan<byte> baseline, ReadOnlySpan<byte> first,
        ReadOnlySpan<byte> second, CapturedFrame current, Rectangle rect)
    {
        if (!Changed(baseline, first, second)) return false;
        Span<byte> aligned = stackalloc byte[Rows * Columns];
        for (int dy = -2; dy <= 2; dy++)
        for (int dx = -2; dx <= 2; dx++)
        {
            if (dx == 0 && dy == 0) continue;
            Sample(current, rect, aligned, dx, dy, baseline);
            int differences = 0;
            for (int i = 0; i < aligned.Length && differences < 8; i++)
                if (Math.Abs(aligned[i] - baseline[i]) > 60) differences++;
            if (differences < 8) return false;
        }
        return true;
    }

    internal static bool NeedsReview(bool pending, bool ordinaryWitnessRequired) =>
        pending || ordinaryWitnessRequired;

    // If stability or layout changed mid-review, do not turn the next ready
    // frame into an unrelated first sample. Use the existing neighbour fallback.
    internal static bool CanContinue(bool pending, int? priorVisible, int currentVisible) =>
        !pending || priorVisible == currentVisible;

    internal static bool MayAccept(int fields, int distance, int changedFields, bool verifiedSelection,
        bool sameGeneration, ScanPace pace) =>
        fields is 10 or 12 && distance > 0 && changedFields > 0 && verifiedSelection &&
        sameGeneration && pace == ScanPace.Normal;

    internal static bool Changed(ReadOnlySpan<byte> baseline, ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        if (baseline.Length != Rows * Columns || first.Length != baseline.Length || second.Length != baseline.Length)
            return false;
        int gained = 0, lost = 0, unstable = 0;
        for (int i = 0; i < baseline.Length; i++)
        {
            if (Math.Abs(first[i] - second[i]) > 24)
            {
                if (++unstable > 2) return false;
                continue;
            }
            if (baseline[i] < 90 && Math.Min(first[i], second[i]) >= 165) gained++;
            if (baseline[i] >= 165 && Math.Max(first[i], second[i]) < 90) lost++;
        }
        return gained >= 5 && lost >= 5 && gained + lost >= 16;
    }
}
