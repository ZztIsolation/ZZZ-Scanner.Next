namespace ZZZScannerNext.Scanning;

internal enum ScanPace { Normal, Uneven, Slow }

// Session-local hysteresis. Use actual game feedback, not machine-wide CPU or memory limits.
internal sealed class ScanPacingPolicy
{
    private int pressure, clean;

    // A longer wait can upgrade one attempt, without counting a second failure.
    internal readonly record struct Attempt(int Pressure, ScanPace Pace);
    internal Attempt BeginAttempt() => new(pressure, Pace);

    internal bool Escalate(Attempt initial, double waitMs, bool blank)
    {
        if (waitMs < 115 && !blank) return false;
        var before = Pace;
        var updated = Math.Min(8, initial.Pressure + Weight(waitMs, blank));
        if (updated <= pressure) return false;
        ApplyPressure(updated, initial.Pace);
        return Pace != before;
    }

    private static int Weight(double waitMs, bool blank) => blank || waitMs >= 620 ? 4 : 2;

    private void ApplyPressure(int updated, ScanPace previous)
    {
        clean = 0;
        pressure = updated;
        Pace = pressure >= 6 ? ScanPace.Slow : pressure >= 3 && previous == ScanPace.Normal ? ScanPace.Uneven : previous;
    }
    public ScanPace Pace { get; private set; }
    public int ChangeGraceMs => Pace switch { ScanPace.Slow => 200, ScanPace.Uneven => 80, _ => 0 };
    public int ExtraWaitMs => Pace switch { ScanPace.Slow => 850, ScanPace.Uneven => 300, _ => 0 };

    public int TimeoutMs(int configured) => configured + Math.Min(ExtraWaitMs, Math.Max(0, 2500 - configured));

    // Charge a slow attempt once, while it can still be rescued without another click.
    public static bool IsDelayedAttempt(double elapsedMs, bool sawChange, bool blank) =>
        elapsedMs >= 320 || (!sawChange && elapsedMs >= 110 && !blank) || blank && elapsedMs >= 120;

    public static bool IsDelayedBlank(double elapsedMs, bool sawChange) => sawChange || elapsedMs >= 120;

    public bool Observe(double waitMs, double? changedMs, bool retry, bool blank)
    {
        var previous = Pace;
        if (retry || blank || waitMs >= 320 || changedMs >= 115)
        {
            ApplyPressure(Math.Min(8, pressure + Weight(waitMs, blank)), previous);
        }
        else
        {
            pressure = Math.Max(0, pressure - 1);
            if (++clean >= 8)
            {
                if (Pace != ScanPace.Normal) Pace--;
                clean = 0;
            }
        }
        return previous != Pace;
    }
}
