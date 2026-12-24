using System.Globalization;
using System.Text.Json;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;

namespace ZZZScannerNext.Scanning;

// Recovery has no original pixels. Validate stored values without applying OCR
// corrections or defaults and let the caller try the other source on failure.
internal static class RecoveredDisc
{
    private static readonly Lazy<StatRules> Rules = new(() => WikiData.Load().StatRules);
    private static readonly string[] Required = ["序号", "名称", "槽位", "品质", "等级", "最大等级", "主属性", "副属性"];

    internal static DriveDiscExport Read(JsonElement record, int previous)
    {
        var error = $"序号 {previous} 之后的恢复记录无效。";
        if (record.ValueKind != JsonValueKind.Object) throw new InvalidDataException(error);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in record.EnumerateObject())
            if (!names.Add(field.Name)) throw new InvalidDataException(error);
        if (!names.IsSupersetOf(Required)) throw new InvalidDataException(error);

        var item = record.Deserialize<DriveDiscExport>(JsonDefaults.Read);
        if (item is null || item.Index <= previous || !DriveDiscCleaner.PlausibleName(item.Name)
            || !new DriveDiscLevel(item.Level, item.MaxLevel).Matches(item.Rarity)
            || item.Slot is < 1 or > 6 || item.SubStats is not { Count: <= 4 })
            throw new InvalidDataException(error);

        var rules = Rules.Value;
        StatKey(record.GetProperty("主属性"), rules.MainStatValues[item.Rarity]);
        if (DriveDiscSlotSafety.Validate(item, rules).Count != 0)
            throw new InvalidDataException(error);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stat in record.GetProperty("副属性").EnumerateArray())
            if (!seen.Add(StatKey(stat, rules.SubStatValues[item.Rarity]))) throw new InvalidDataException(error);
        return item;
    }

    private static string StatKey(JsonElement stat, IReadOnlyDictionary<string, StatValueRange> ranges)
    {
        if (stat.ValueKind == JsonValueKind.Object)
        {
            var entries = stat.EnumerateObject();
            if (entries.MoveNext())
            {
                var property = entries.Current;
                var value = property.Value;
                var percent = value.ValueKind == JsonValueKind.String;
                var key = percent ? property.Name + "%" : property.Name;
                if (!entries.MoveNext() && !property.Name.EndsWith('%') && ranges.TryGetValue(key, out var range)
                    && range.IsPercent == percent)
                {
                    if (percent && range.All.Contains(value.GetString()!.Replace(',', '.'), StringComparer.Ordinal))
                        return key;
                    if (!percent && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n)
                        && range.All.Contains(n.ToString(CultureInfo.InvariantCulture))) return key;
                }
            }
        }
        throw new InvalidDataException("恢复记录中的属性名称、数值或单位无效。");
    }
}
