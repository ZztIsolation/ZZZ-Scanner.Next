namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    // Only the copy of the scan loop in Experiments receives a synthetic window
    // and a level reader. Leave quality, pair bootstrap and commit logic intact.
    private static void ProbeCapture() => RunIsolatedScanner("capture", work =>
    {
        File.Copy("Tests/Rc32ECapture.Entry.cs", Path.Combine(work, "TestEntry.cs"));
        void Replace(string file, string before, string after, int expected = 1)
        {
            var path = Path.Combine(work, "Scanning", file + ".cs");
            var source = File.ReadAllText(path);
            if (source.Split(before).Length != expected + 1)
                throw new InvalidOperationException($"Probe seam has changed: {file} {before}");
            File.WriteAllText(path, source.Replace(before, after));
        }
        const string row = "ScanController.CellCapture";
        Replace(row, "GameWindow window", "IPanelWindow window");
        Replace("ScanController.PanelCapture", "GameWindow window", "IPanelWindow window", 3);
        foreach (var method in new[] { "CellPatch", "DetectRarityAround", "CaptureGridCellFingerprint" })
            Replace("ScanController", method + "(GameWindow window", method + "(IPanelWindow window");
        Replace(row, "runtimeState.QualityRecognizer is not null", "window is ReplayWindow");
        Replace(row, "var recognizer = runtimeState.QualityRecognizer!;", "var recognizer = (ReplayWindow)window;");
        // The virtual scheduler measures elapsed time at the first panel read.
        Replace("ScanPacingPolicy", "var previous = Pace;",
            "TestEntry.RecordPressure(waitMs); var previous = Pace;");
    });
}
