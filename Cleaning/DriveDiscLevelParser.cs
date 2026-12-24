using System.Text;
using System.Text.RegularExpressions;

namespace ZZZScannerNext.Cleaning;

internal readonly record struct DriveDiscLevel(int Current, int Maximum)
{
    public string? Rarity => Maximum switch { 15 => "S", 12 => "A", 9 => "B", _ => null };
    public bool Matches(string rarity) => Rarity is { } known && known == rarity && Current >= 0 && Current <= Maximum;

    // NumericToken intentionally removes separators for stats. A level needs the separator.
    private static readonly Regex Pattern = new(@"^(?:等级|Lv\.?)?([0-9Oo]{1,2})/([0-9Oo]{1,2})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static DriveDiscLevel? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = string.Concat(raw.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)));
        var match = Pattern.Match(text);
        if (!match.Success) return null;
        static int Number(Group g) => int.Parse(g.Value.Replace('O','0').Replace('o','0'));
        var level = new DriveDiscLevel(Number(match.Groups[1]), Number(match.Groups[2]));
        return level.Rarity is not null && level.Current <= level.Maximum ? level : null;
    }
}
