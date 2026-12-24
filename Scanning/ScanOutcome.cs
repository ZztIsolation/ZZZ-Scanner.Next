namespace ZZZScannerNext.Scanning;

// A requested boundary (max items or first non-15) may complete a task without covering the warehouse.
internal readonly record struct ScanOutcome(string Code, bool TraversalComplete, bool TaskComplete, bool CoverageVerified = false)
{
    // A CLI limit still writes the requested export. The web client must never
    // interpret that file's success as permission to remove unseen discs.
    public bool InventoryComplete => TaskComplete && TraversalComplete && CoverageVerified && Code == "";
    public bool Partial => !TaskComplete || Code == "non_level_15_stop";
    public int ExitCode => Code == "scan_cancelled" ? 130 : TaskComplete ? 0 : 1;
    public string Status => TaskComplete ? "completed" : Code switch
    {
        "scan_cancelled" => "canceled",
        "ocr_item_failed" => "completed_with_errors",
        _ => "failed"
    };

    public string Message(int items, int failed) => Code switch
    {
        "scan_cancelled" => $"已停止，已保存 {items} 件。",
        "traversal_incomplete" => $"未能确认仓库已扫完，已保存 {items} 件。",
        "duplicate_guard" => $"无法确认是否重复读取，已保存 {items} 件。",
        "ocr_incomplete" => $"部分识别任务未完成，已保存 {items} 件。",
        "non_level_15_stop" when TaskComplete => $"已遇到非满级驱动盘，已保存 {items} 件。",
        "item_limit_reached" => $"已达到读取上限，已保存 {items} 件。",
        _ when failed > 0 => $"已保存 {items} 件，另有 {failed} 件未能识别。",
        _ when !TaskComplete => $"扫描中断，已保存 {items} 件。",
        _ => $"扫描完成，共导出 {items} 件。"
    };

    internal static ScanOutcome Decide(string? reason, bool cancelled, bool captureCompleted,
        bool traversalComplete, int queued, int completed, int failed, int maxItems,
        int stopIndex = 0, bool stopAtNon15 = false, bool coverageVerified = false)
    {
        if (cancelled) return new("scan_cancelled", traversalComplete, false);
        if (reason == "non_level_15_stop")
        {
            if (!stopAtNon15 || stopIndex != completed + failed + 1 || stopIndex > queued)
                return new("ocr_incomplete", traversalComplete, false);
            return new(reason, traversalComplete, failed == 0);
        }
        if (!string.IsNullOrEmpty(reason)) return new(reason, traversalComplete, false);
        if (!captureCompleted || completed + failed != queued || maxItems > 0 && queued > maxItems)
            return new("ocr_incomplete", traversalComplete, false);
        if (failed > 0) return new("ocr_item_failed", traversalComplete, false);
        if (maxItems > 0 && queued == maxItems) return new("item_limit_reached", traversalComplete, true);
        return traversalComplete ? new("", true, true, coverageVerified) : new("traversal_incomplete", false, false);
    }
}
