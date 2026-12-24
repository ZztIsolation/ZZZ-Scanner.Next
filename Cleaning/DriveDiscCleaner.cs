using ZZZScannerNext.Ocr;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.Cleaning;

public sealed class DriveDiscCleaner
{
    private readonly WikiData _wikiData;
    public DriveDiscCleaner(WikiData wikiData) => _wikiData = wikiData;

    public DriveDiscExport Clean(int index, string rarity, IReadOnlyList<OcrResult> result)
    {
        if (result.Count is < 4 or > 12 || result.Count % 2 != 0)
        {
            throw new InvalidDataException($"识别字段数量异常：{result.Count}。");
        }

        // Only visible rows are submitted to OCR. Empty fields in these
        // rows are failed reads, not evidence that the stat is absent.
        if (DriveDiscLevel.Parse(result[1].Text) is not { } level || !level.Matches(rarity))
            throw new InvalidDataException($"等级与品质无法核对：{result[1].Text} ({rarity})。");
        if (string.IsNullOrWhiteSpace(result[2].Text) || string.IsNullOrWhiteSpace(result[3].Text))
            throw new InvalidDataException("主属性识别结果不完整。");

        var (name, slot) = CleanName(result[0].Text);
        var export = new DriveDiscExport
        {
            Index = index, Rarity = rarity, Name = name, Slot = slot,
            Level = level.Current, MaxLevel = level.Maximum,
            RawOcr = string.Join(" | ", result.Select(r => r.Text))
        };
        var main = CleanMainStat(result[2].Text, slot);
        export.MainStat[main] = CleanStatValue(result[3].Text, main, rarity, slot, level.Current);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 4; i < result.Count; i += 2)
        {
            var label = result[i].Text;
            var value = result[i + 1].Text;
            if (IsSetEffectText(label))
            {
                if (value.Any(char.IsDigit))
                    throw new InvalidDataException("套装效果标题旁有数值，无法排除副属性。");
                // A heading cannot silently hide later readable stat rows.
                for (int next = i + 2; next < result.Count; next += 2)
                {
                    var later = CleanSubStat(result[next].Text);
                    if (_wikiData.StatRules.SubStats.Contains(later)
                        && result[next + 1].Text.Any(char.IsDigit))
                        throw new InvalidDataException("套装效果下方仍有可见副属性，需重新识别。");
                }
                break;
            }
            if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(value) || IsSetEffectText(value))
                throw new InvalidDataException($"第 {(i - 2) / 2} 条可见副属性未完整识别。");

            var stat = CleanSubStat(label);
            var statValue = CleanStatValue(value, stat, rarity);
            // Flat and percentage stats of the same name can coexist.
            if (!seen.Add(statValue is string ? stat + "%" : stat))
                throw new InvalidDataException($"副属性重复：{stat}。");
            export.SubStats.Add(new Dictionary<string, object> { [stat] = statValue });
        }

        return ValidateSlotSafety(export);
    }

    private DriveDiscExport ValidateSlotSafety(DriveDiscExport export)
    {
        var issues = DriveDiscSlotSafety.ValidateAndRepair(export, _wikiData.StatRules);
        if (issues.Count > 0)
        {
            throw new InvalidDataException($"槽位安全校验失败：{DriveDiscSlotSafety.FormatIssues(issues)} OCR={export.RawOcr}");
        }

        return export;
    }

    private static char? TrailingSlot(string name) =>
        name is [.., '[' or '【', >= '1' and <= '6', ']' or '】' or '〕' or '」'] ? name[^2] : null;

    private (string Name, int Slot) CleanName(string name)
    {
        name = name.Normalize(System.Text.NormalizationForm.FormKC).Trim();
        // A complete trailing slot tag outranks digits picked up inside the name.
        var digits = TrailingSlot(name)?.ToString() ?? string.Concat(name.Where(char.IsDigit));
        if (digits.Length > 1) throw new InvalidDataException("驱动盘槽号包含多个数字。");
        var slot = digits.FirstOrDefault(c => c is >= '1' and <= '6');
        var simplified = StringMatcher.SimplifyChinese(name, keepChineseAndDigits: true);
        var textOnly = string.Concat(simplified.Where(c => !char.IsDigit(c)));
        var match = StringMatcher.BestMatch(_wikiData.NameCandidates(), textOnly);
        if (!PlausibleName(match.Text)) throw new InvalidDataException("未识别套装名称。");
        return (match.Text, slot == default ? 0 : slot - '0');
    }

    internal static bool PlausibleName(string? name) => !string.IsNullOrWhiteSpace(name)
        && (name.Length < 4 || name.Any(c => c != name[0]));

    // A stop item does not need readable substats or a readable name. Only
    // veto the stop for a known main stat with a legible, contradictory value.
    internal static bool ConflictsWithLevel(IReadOnlyList<OcrResult> text, string rarity,
        DriveDiscLevel level, StatRules rules)
    {
        if (text.Count < 4 || !rules.MainStatValues.TryGetValue(rarity, out var values)) return false;
        var main = NormalizeStatName(text[2].Text, rules.MainStatAliases);
        if (NormalizedValue(text[3].Text) is not { Length: > 0 } shown) return false;
        var key = shown.EndsWith('%') ? main + "%" : main;
        var name = text[0].Text.Normalize(System.Text.NormalizationForm.FormKC).TrimEnd();
        if (!shown.EndsWith('%') && TrailingSlot(name) is char slot && slot >= '4'
            && rules.SlotMainStats.TryGetValue(slot.ToString(), out var allowed) && allowed.Contains(main)
            && values.TryGetValue(main + "%", out var variable) && variable.All.Contains(shown + "%"))
        {
            key = main + "%";
            shown += "%";
        }
        if (!values.TryGetValue(key, out var range) || level.Current >= range.All.Length) return false;
        if (int.TryParse(shown, out var number) && number == Math.Floor(range.Start + level.Current * range.Step))
            return false;
        return range.All.Contains(shown) && range.All[level.Current] != shown;
    }

    private string CleanMainStat(string stat, int slot)
    {
        stat = NormalizeStatName(stat, _wikiData.StatRules.MainStatAliases);
        var candidates = _wikiData.StatRules.SlotMainStats.TryGetValue(slot.ToString(), out var slotStats)
            ? slotStats
            : _wikiData.StatRules.SlotMainStats.Values.SelectMany(x => x).Distinct().ToList();

        if (stat is "伤害加成" or "属性伤害加成")
            throw new InvalidDataException("未能识别伤害加成类型。");
        var match = StringMatcher.BestMatch(candidates, stat, requireUnique: true);
        return match.Text;
    }

    private string CleanSubStat(string stat)
    {
        stat = NormalizeStatName(stat, _wikiData.StatRules.SubStatAliases);
        return StringMatcher.BestMatch(_wikiData.StatRules.SubStats, stat, requireUnique: true).Text;
    }

    private object CleanStatValue(string value, string stat, string rarity, int? slot = null, int level = 0)
    {
        var source = slot.HasValue
            ? _wikiData.StatRules.MainStatValues[rarity]
            : _wikiData.StatRules.SubStatValues[rarity];

        if (NormalizedValue(value) is not { Length: > 0 } token)
            throw new InvalidDataException($"没有读到{stat}的有效数值。");

        // An OCR miss can remove a percent sign. Never repair it by changing digits
        // or by treating an explicitly percent-valued field as a flat stat.
        bool explicitPercent = token.EndsWith('%');
        if (!explicitPercent && source.TryGetValue(stat, out var flat))
        {
            if (flat.All.Contains(token)) return flat.ToExportValue(token);
            // Fixed slots sometimes display the truncated value (e.g. 82.8 as 82).
            // Both the slot and the verified level must support this correction.
            if (slot is 1 or 2 or 3 && level < flat.All.Length
                && int.TryParse(token, out var shown) && shown == Math.Floor(flat.Start + level * flat.Step))
                return flat.ToExportValue(flat.All[level]);
        }
        if (slot is not (1 or 2 or 3) && source.TryGetValue(stat + "%", out var ratio))
        {
            var percent = explicitPercent ? token : token + "%";
            if (ratio.All.Contains(percent)) return ratio.ToExportValue(percent);
        }
        throw new InvalidDataException($"{rarity} 级{stat}数值无法确认：{value}。");
    }

    private static string? NormalizedValue(string value)
    {
        var raw = value.Normalize(System.Text.NormalizationForm.FormKC).Replace(',', '.').Trim();
        // OCR can include one field separator before a stat value. Keep this
        // rule identical for main stats, substats and the level-stop cross-check.
        if (raw is [':', >= '0' and <= '9', ..]) raw = raw[1..];
        var token = StringMatcher.NumericToken(raw);
        if (token != raw.Replace('O','0').Replace('o','0')) return null;
        if (token.StartsWith('+')) token = token[1..];
        bool percent = token.EndsWith('%');
        if (token.Contains('.') && decimal.TryParse(percent ? token[..^1] : token,
            System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var numeric))
            return numeric.ToString("0.############################", System.Globalization.CultureInfo.InvariantCulture)
                + (percent ? "%" : "");
        return token;
    }

    private static string NormalizeStatName(string stat, IReadOnlyDictionary<string, string> aliases)
    {
        stat = StringMatcher.SimplifyChinese(stat, keepChineseAndDigits: true);
        stat = stat.Replace("百分比", string.Empty, StringComparison.Ordinal);
        return aliases.TryGetValue(stat, out var alias) ? alias : stat;
    }

    private static bool IsSetEffectText(string text)
    {
        var simplified = StringMatcher.SimplifyChinese(text, keepChineseAndDigits: true);
        return simplified.Contains("套装", StringComparison.Ordinal)
            || simplified.Contains("效果", StringComparison.Ordinal);
    }
}
