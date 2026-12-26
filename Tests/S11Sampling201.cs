using System.Text.Json;
using ZZZScannerNext.Core;

namespace ZZZScannerNext.RegressionTests;

internal static partial class S11PanelEval201
{
    // This reader is for the pinned development trace only. Do not silently bridge
    // missing PNGs or treat a gap in an archive as evidence of stable pixels.
    private static void VerifyTrace(TraceManifest manifest, string root)
    {
        if (!manifest.Success || manifest.Items.Length != 40 || manifest.FrameBackend != "dxgi-raw" ||
            manifest.ClientWidth != 1920 || manifest.ClientHeight != 1080 ||
            manifest.Items.Sum(x => x.Frames.Length) != 1754)
            throw new InvalidDataException("Unexpected development trace.");

        int i = 0;
        foreach (var item in manifest.Items)
        {
            if (item.Index != ++i || item.Directory != $"item-{i:D4}" ||
                item.LogicalRow != (i - 1) / 9 + 1 || item.Column != (i - 1) % 9 + 1 ||
                !File.Exists(Path.Combine(root, item.Directory, "before.png")))
                throw new InvalidDataException($"Invalid click #{i} or missing baseline.");
            int k = 0;
            double ms = -1;
            long seq = 0;
            foreach (var f in item.Frames)
            {
                if (f.FrameIndex != ++k || f.File != $"frame-{k:D3}.png" ||
                    !f.IsNewFrame || f.FrameSequence <= 0 || (k > 1 && f.FrameSequence != seq + 1) ||
                    !double.IsFinite(f.ElapsedMs) || f.ElapsedMs <= ms ||
                    !File.Exists(Path.Combine(root, item.Directory, f.File)))
                    throw new InvalidDataException($"Incomplete trace at click #{i}, frame #{k}.");
                seq = f.FrameSequence;
                ms = f.ElapsedMs;
            }
        }
    }

    private sealed record ReferenceRun(int Index, int Start, bool FrozenBorder, int[] Sampled,
        int? Accepted, double? At, string Outcome);
    private sealed record ReferenceReport(string Mode, ReferenceRun[] Rows);

    private static ReferenceRun[] ReadReference(string outputDir, TraceManifest trace)
    {
        var path = Path.Combine(outputDir, "p0", "reference.json");
        if (!File.Exists(path)) return [];
        var report = JsonSerializer.Deserialize<ReferenceReport>(File.ReadAllText(path), JsonDefaults.Read);
        if (report?.Mode != "conditional_p0_synthetic_selection" || report.Rows.Length != 170)
            throw new InvalidDataException("Expected the conditional replay of 34 ordinary cells.");

        var result = new List<ReferenceRun>();
        foreach (var item in trace.Items.Where(c => c.Index >= 3 && c.Column != 1 && !c.PostScrollFirstCell))
        {
            var group = report.Rows.Where(r => r.Index == item.Index).ToArray();
            var frozen = group.Single(r => r.FrozenBorder);
            if (frozen.Start != 30 || frozen.Accepted != null || frozen.Outcome != "trace_ended" ||
                !frozen.Sampled.SequenceEqual(item.Frames.Where(f => f.ElapsedMs >= 30).Select(f => f.FrameIndex)))
                throw new InvalidDataException($"Frozen selection did not hold at #{item.Index}.");
            foreach (int start in new[] { 30, 38, 47, 114 })
            {
                var run = group.Single(r => !r.FrozenBorder && r.Start == start);
                if (run.Accepted is not int end || end < 1 || end > item.Frames.Length ||
                    run.At != item.Frames[end - 1].ElapsedMs || run.At < start + 120 ||
                    run.Outcome != "changed_text_core_stable_full_roi" ||
                    !run.Sampled.SequenceEqual(item.Frames.Take(end).Where(f => f.ElapsedMs >= start).Select(f => f.FrameIndex)))
                    throw new InvalidDataException($"Unexpected reference at #{item.Index}, start={start}.");
                result.Add(run);
            }
        }
        if (result.Count != 136) throw new InvalidDataException("Wrong sample partition.");
        return result.ToArray();
    }

    private static object ConditionalPick(AlgorithmDecision pick, AlgorithmDecision full,
        ReferenceRun run, string[]? diffs)
    {
        // Reuse a readability verdict only on the identical source frame.
        // No candidate or no advance is scored as zero, keeping the original clock.
        bool sameFrame = pick.Triggered && pick.SelectedFrameIndex == full.SelectedFrameIndex;
        return new
        {
            pick.Triggered, pick.SelectedFrameIndex, pick.SelectedElapsedMs,
            pick.FallbackOrReason, pick.Deliverable,
            checkedOcr = sameFrame && diffs != null,
            matchesFinal = sameFrame && diffs?.Length == 0,
            earlierMs = Math.Round(run.At!.Value - (pick.SelectedElapsedMs ?? run.At.Value), 2)
        };
    }
}
