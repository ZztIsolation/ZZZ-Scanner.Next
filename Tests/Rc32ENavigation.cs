namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static void ProbeNavigation() => RunIsolatedScanner("nav", work =>
    {
        File.Copy("Tests/Rc32ENavigation.Entry.cs", Path.Combine(work, "TestEntry.cs"));
        var scanner = Path.Combine(work, "Scanning");
        var file = Path.Combine(scanner, "GameWindow.cs");
        var code = Read();
        Replace("private GameWindow(IntPtr handle, ClientMetrics metrics)",
            "internal static GameWindow Simulate() => new(IntPtr.Zero, new(new(0, 0, 1920, 1080), 1));\n    private GameWindow(IntPtr handle, ClientMetrics metrics)");
        Replace("Dpi = NativeMethods.TryGetDpiForWindow(handle);", "Dpi = 96;");
        Replace("NativeMethods.GetForegroundWindow() == _handle && !NativeMethods.IsIconic(_handle)", "ScanController.Probe.Foreground()");
        Replace("GetClientMetrics(_handle).ScreenRect == _clientScreenRect\n        && Dpi == NativeMethods.TryGetDpiForWindow(_handle)", "true");
        Body("private InputTarget ReadTarget()", "return InputTarget.Ready;");
        Body("public void MoveCursor(Point point)", "CheckWindow(); _cursor = point;");
        Body("public void LeftClick(Point point", "throw new InvalidOperationException(\"Unexpected click\");");
        Body("public Bitmap Capture(Rectangle screenRect)", "return ScanController.Probe.Frame(screenRect);");
        Body("internal CapturedFrame CaptureFrame(Rectangle", "throw new InvalidOperationException(\"Unexpected live capture\");");
        Replace("NativeMethods.mouse_event(NativeMethods.MouseEventWheel, 0, 0, delta, UIntPtr.Zero);",
            "ScanController.Probe.Wheel(delta);");
        Replace("internal bool TryMouseWheel(int delta, Func<bool>? validate)\n    {", "internal bool TryMouseWheel(int delta, Func<bool>? validate)\n    {\n        ScanController.Probe.BeforeWheel();");
        // Fail closed even if a different input path is reached.
        foreach (var call in new[] { "mouse_event", "SetCursorPos" })
            code = code.Replace($"NativeMethods.{call}(", $"ScanController.Scene.Forbidden_{call}(");
        Save();
        file = Path.Combine(scanner, "ScanController.cs");
        code = Read();
        Body("internal static RowVisualSignature[] CaptureRowSignatures(", "return Probe.Rows();");
        Body("internal static RowVisualSignature[] ReadRowSignatures(", "return Probe.Rows();");
        Body("private static ViewportSignatures CaptureViewportSignatures(", "return ProbeView();");
        Body("private static ScrollbarThumbProbe CaptureScrollbarThumbProbe(", "return Probe.Thumb();");
        Body("private static WarehouseStrongProbe CaptureWarehouseStrongProbe(", "return ProbeHeader();");
        // Only the initial healthy preflight is scripted. All subsequent count votes
        // and the caller's decision whether to admit an unknown count remain live.
        Slice("lastHealth = WarehousePreflightEvaluator.EvaluateCaptureHealth(frame);",
            "var emptyCandidate = allowUnknown",
            "lastHealth = new(true, 100, 110, 60, 0, 0, 100); lastStructure = new(100,100,36,90,90,90,90); lastHeader = Probe.Header; var localListGridRect = listGridRect;\n            ");
        Slice("var pageConfirmed = lastHealth.Passed && recovery.CheckPage(", "var accepted = gate.Observe(", "var pageConfirmed = true;\n            ");
        Save();
        file = Path.Combine(scanner, "ScanController.CellCapture.cs");
        code = Read();
        Body("private static async Task<RowScanResult> ScanVisualRowAsync(",
            "await Task.CompletedTask; return ProbeRow(window, runtimeState, counters, logicalRow!.Value, row, startColumn, maxColumns);");
        Save();
        file = Path.Combine(scanner, "ScanController.Navigation.cs");
        code = Read();
        Body("private static async Task<RowVisualSignature[]> WaitForListStableAsync(", "await Task.CompletedTask; return Probe.Rows();");
        Replace("if (visibleTopLogicalRow >= maxVisibleTop)\n        {\n            return ScrollRowsResult.",
            "if (Probe.ScriptedAdvance()) return ScrollRowsResult.Ok(\"scripted\", 1, Probe.Rows(), proof: RowShiftProof.Anchor, thumb: Probe.Thumb());\n        if (visibleTopLogicalRow >= maxVisibleTop)\n        {\n            return ScrollRowsResult.");
        Save();
        file = Path.Combine(scanner, "ScanController.SelectionAnchor.cs");
        code = Read();
        Body("private static async Task<AnchorBaselineResult> ConfirmAnchorBaselineAsync(",
            "await Task.CompletedTask; Probe.Arm(); return new(true, ProbeView(), new(3,9), 1, 0, \"fixture\");");
        Save();

        string Read() => File.ReadAllText(file).ReplaceLineEndings("\n");
        void Save() => File.WriteAllText(file, code);
        int Locate(string part, int from = 0)
        {
            var at = code.IndexOf(part, from, StringComparison.Ordinal);
            if (at < 0) throw new InvalidDataException($"{Path.GetFileName(file)}: missing {part}");
            return at;
        }
        void Replace(string part, string replacement)
        {
            var start = Locate(part);
            if (start != code.LastIndexOf(part, StringComparison.Ordinal)) throw new InvalidDataException("Ambiguous patch: " + part);
            code = code[..start] + replacement + code[(start + part.Length)..];
        }
        void Slice(string start, string end, string replacement)
        {
            var pos = Locate(start);
            code = code[..pos] + replacement + code[Locate(end, pos)..];
        }
        void Body(string signature, string body)
        {
            var pos = Locate("\n    {", Locate(signature));
            code = code[..pos] + "\n    {\n        " + body + code[Locate("\n    }", pos)..];
        }
    });
}
