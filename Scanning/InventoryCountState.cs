namespace ZZZScannerNext.Scanning;

// The header estimates progress. Only verified grid observations can close the last row.
internal sealed class InventoryCountState(int? initial, int? estimate)
{
    public int? Initial { get; } = initial;
    public int? Estimate { get; private set; } = estimate;
    public int? Confirmed { get; private set; }
    public bool Corrected => Confirmed.HasValue && Estimate.HasValue && Estimate != Confirmed;

    public void ConfirmEmpty() => Confirmed = 0;
    public void UpdateEstimate(int count) => Estimate = count;

    public bool ConfirmSingle(int? visible, bool thumbFound, int capacity, bool verifiedTop, bool verifiedBottom = false)
    {
        if (thumbFound || visible is not > 0 || visible > capacity || !verifiedTop) return false;
        // A completely filled viewport alone is ambiguous.
        if (visible == capacity && !verifiedBottom) return false;
        Confirmed = visible;
        return true;
    }

    public static bool IsSingleTarget(int? confirmed, int? row, int column, int maxColumns) =>
        confirmed == 1 && row == 1 && column == 1 && maxColumns == 1;

    public bool ConfirmTail(IReadOnlySet<int> scanned, int top, int columns, int visited, int? lastColumns)
    {
        if (lastColumns is not > 0 || lastColumns > columns || !ObservedInventory.HasPrefix(scanned, top, columns, visited))
            return false;
        Confirmed = checked(visited + lastColumns.Value);
        return true;
    }

    public bool Covers(IReadOnlySet<(int Row, int Column)> cells, int columns) =>
        Confirmed is int total && total == cells.Count && columns > 0
        && cells.All(c => c.Row > 0 && c.Column >= 1 && c.Column <= columns
            && (long)(c.Row - 1) * columns + c.Column <= total);
}
