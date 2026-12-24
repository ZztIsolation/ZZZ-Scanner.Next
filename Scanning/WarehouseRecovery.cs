using System.Drawing;
using System.Text.RegularExpressions;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Ocr;

namespace ZZZScannerNext.Scanning;

// The same fallback must be available before the first input and during the scan.
internal sealed class WarehouseRecovery(WikiData wiki, Rectangle[] detailFields)
{
    internal static bool WrongCategory(string? text) =>
        text?.Contains("音擎", StringComparison.Ordinal) == true
        || text?.Contains("邦布", StringComparison.Ordinal) == true
        || text?.Contains("材料仓库", StringComparison.Ordinal) == true;

    internal static bool MatchesDisc(WikiData wiki, IReadOnlyList<OcrResult> fields)
    {
        if (fields.Count != 3 || fields[0].Score < 0.8f || fields[1].Score < 0.85f || fields[2].Score < 0.85f
            || fields.Any(x => string.IsNullOrWhiteSpace(x.Text))) return false;
        var name = StringMatcher.SimplifyChinese(fields[0].Text, keepChineseAndDigits: true);
        // Observed OCR spelling on the 1080p warehouse fixture. Page identity only.
        if (name.StartsWith("纤羽之誓", StringComparison.Ordinal) || name.StartsWith("纖羽之誓", StringComparison.Ordinal))
            name = "谶羽之誓" + name[4..];
        if (name.Length < 3 || name[^1] is < '1' or > '6'
            || !wiki.DiscCatalog.Sets.Any(x => name[..^1] == x.Name)) return false;
        if (DriveDiscLevel.Parse(fields[1].Text) is null) return false;
        return wiki.StatRules.SlotMainStats.TryGetValue(name[^1].ToString(), out var allowed)
            && allowed.Contains(StringMatcher.SimplifyChinese(fields[2].Text, keepChineseAndDigits: true));
    }

    public bool CheckPage(Bitmap image, Rectangle headerRect, ref WarehouseHeaderProbeResult header,
        WarehouseStructureProbeResult structure, WarehousePreflightPolicy policy, PaddleOcrRecognizer recognizer,
        Action<string> log)
    {
        if (WrongCategory(header.NormalizedText) || (structure.GridStructureScore < policy.GridMinimumScore
            && structure.LayoutScore < policy.LayoutMinimumScore)) return false;
        try
        {
            header = Refine(image, headerRect, header, recognizer, policy);
            if (WrongCategory(header.NormalizedText)) return false;
            return header.HeaderDetected || ConfirmDetail(image, header, structure, policy, recognizer);
        }
        catch (Exception ex) when (ex is Microsoft.ML.OnnxRuntime.OnnxRuntimeException
            or System.Runtime.InteropServices.ExternalException or ArgumentException)
        {
            // Keep the existing observation budget. Let cancellation and fatal errors propagate.
            log($"Warehouse alternate OCR unavailable for this frame: {ex.GetType().Name}");
            return header.HeaderDetected;
        }
    }

    public bool ConfirmDetail(Bitmap frame, WarehouseHeaderProbeResult header, WarehouseStructureProbeResult structure,
        WarehousePreflightPolicy policy, PaddleOcrRecognizer recognizer)
    {
        if (WrongCategory(header.NormalizedText) || structure.GridStructureScore < policy.GridMinimumScore
            || structure.LayoutScore < policy.LayoutMinimumScore || structure.RecognizedGridCells < 2
            || detailFields.Any(r => !new Rectangle(Point.Empty, frame.Size).Contains(r))) return false;
        return MatchesDisc(wiki, recognizer.Recognize(frame, detailFields));
    }

    internal static WarehouseHeaderProbeResult MergeReadings(
        WarehouseHeaderProbeResult best, WarehouseHeaderProbeResult candidate)
    {
        if (WrongCategory(best.NormalizedText)) return best;
        if (WrongCategory(candidate.NormalizedText)) return candidate;
        if (candidate.HeaderDetected && candidate.InventoryCountDetected) return candidate;
        if (best.HeaderDetected && best.InventoryCountDetected) return best;

        var title = WarehousePreflightEvaluator.ChooseHeaderResult(best, candidate);
        var number = candidate.InventoryCountDetected && (!best.InventoryCountDetected || candidate.Confidence > best.Confidence)
            ? candidate : best;
        if (!number.InventoryCountDetected || number.Confidence < .85f) return title;
        if (!title.HeaderDetected) return number;
        return title with { InventoryCount = number.InventoryCount, InventoryCapacity = number.InventoryCapacity,
            Confidence = Math.Min(number.Confidence, title.Confidence), SeparateCount = true };
    }

    // Search only near the expected header. Different crops of one screenshot
    // can refine the reading, but never cast separate votes.
    public static WarehouseHeaderProbeResult Refine(Bitmap source, Rectangle rect,
        WarehouseHeaderProbeResult original, PaddleOcrRecognizer recognizer, WarehousePreflightPolicy policy)
    {
        if (WrongCategory(original.NormalizedText) || (original.HeaderDetected && original.InventoryCountDetected))
            return original;
        var best = original;
        foreach (var dy in new[] { 0, -1, 1 })
        {
            var area = Rectangle.Intersect(new Rectangle(Point.Empty, source.Size),
                new Rectangle(rect.X - rect.Width / 20, rect.Y + dy * rect.Height / 4,
                    rect.Width + rect.Width / 10, rect.Height));
            if (area.Width <= 0 || area.Height <= 0) continue;
            using var crop = source.Clone(area, source.PixelFormat);
            using var scaled = new Bitmap(crop, area.Width * 2, area.Height * 2);
            var ocr = recognizer.Recognize(scaled, [new Rectangle(Point.Empty, scaled.Size)]).FirstOrDefault();
            var candidate = WarehousePreflightEvaluator.EvaluateHeader(ocr.Text, ocr.Score, policy);
            best = MergeReadings(best, candidate);
            if (WrongCategory(best.NormalizedText) || (best.HeaderDetected && best.InventoryCountDetected))
                return best;
        }
        if (!best.InventoryCountDetected)
        {
            // The number follows the four-character title. Keep the opening bracket
            // to avoid cutting off a leading digit and accepting a shorter count.
            var start = rect.Left + rect.Width / 3;
            var digits = new Rectangle(start, rect.Top, rect.Right - start, rect.Height);
            var ocr = recognizer.Recognize(source, [digits]).FirstOrDefault();
            var number = WarehousePreflightEvaluator.EvaluateHeader(ocr.Text, ocr.Score, policy);
            if (number.Confidence >= 0.85f && number.InventoryCountDetected
                && Regex.IsMatch(number.NormalizedText, @"\[[0-9]{1,4}/[0-9]{4}\]"))
                return best with { InventoryCount = number.InventoryCount, InventoryCapacity = number.InventoryCapacity,
                    Confidence = Math.Min(number.Confidence, best.HeaderDetected ? best.Confidence : 1f), SeparateCount = true };
        }
        return best;
    }
}

internal sealed class InventoryVotes(int required)
{
    private readonly Dictionary<(int, int), int> _votes = new();
    public int Best { get; private set; }
    private bool _extraCheck;
    public bool Add(int count, int capacity, bool alternate)
    {
        var key = (count, capacity);
        var votes = _votes[key] = _votes.GetValueOrDefault(key) + 1;
        Best = Math.Max(Best, votes);
        _extraCheck |= alternate || count > capacity || capacity != 3000 || _votes.Count > 1;
        return votes >= (_extraCheck ? Math.Max(3, required) : required)
            && votes * 2 > _votes.Values.Sum();
    }
}
