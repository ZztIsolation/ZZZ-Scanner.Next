using System.Drawing;

namespace ZZZScannerNext.Scanning;

internal readonly record struct LeftClickRecord(
    Point Screen,
    long WheelEpoch,
    long Sequence,
    long Timestamp);

internal readonly record struct SelectionGridCell(int Row, int Column)
{
    public override string ToString() => $"{Row}:{Column}";
}

internal static class SelectionClickMapper
{
    public static bool IsEpochCurrent(LeftClickRecord click, long wheelEpoch) =>
        click.WheelEpoch == wheelEpoch;

    public static SelectionGridCell? Map(
        Rectangle clientScreenRect,
        PointF offset,
        PointF step,
        int rows,
        int columns,
        Point screen,
        double tolerance = 0.3)
    {
        if (clientScreenRect.Width <= 0 || clientScreenRect.Height <= 0
            || step.X <= 0 || step.Y <= 0 || rows <= 0 || columns <= 0)
        {
            return null;
        }

        var normalizedX = (screen.X - clientScreenRect.X) / (double)clientScreenRect.Width;
        var normalizedY = (screen.Y - clientScreenRect.Y) / (double)clientScreenRect.Height;
        var column = (normalizedX - offset.X) / step.X;
        var row = (normalizedY - offset.Y) / step.Y;
        var roundedColumn = (int)Math.Round(column);
        var roundedRow = (int)Math.Round(row);
        if (Math.Abs(column - roundedColumn) > tolerance
            || Math.Abs(row - roundedRow) > tolerance)
        {
            return null;
        }

        if (roundedRow < 1 || roundedRow > rows || roundedColumn < 1 || roundedColumn > columns)
        {
            return null;
        }

        return new SelectionGridCell(roundedRow, roundedColumn);
    }
}

internal sealed class SelectionAnchorBaselineGate(SelectionGridCell expected, int requiredFrames = 2)
{
    private readonly int _requiredFrames = Math.Max(1, requiredFrames);

    public SelectionGridCell Expected { get; } = expected;
    public int MatchingFrames { get; private set; }
    public int Observations { get; private set; }
    public SelectionGridCell? LastObserved { get; private set; }
    public bool Confirmed => MatchingFrames >= _requiredFrames;

    public bool Observe(SelectionAnchorObservation? anchor, bool stableWithPrevious, bool isNewFrame = true)
    {
        if (!isNewFrame)
        {
            return Confirmed;
        }

        Observations++;
        LastObserved = anchor is { Unique: true, Row: int row, Column: int column }
            ? new SelectionGridCell(row, column)
            : null;
        var matches = LastObserved == Expected;
        MatchingFrames = !matches
            ? 0
            : MatchingFrames == 0
                ? 1
                : stableWithPrevious ? MatchingFrames + 1 : 1;
        return Confirmed;
    }
}
