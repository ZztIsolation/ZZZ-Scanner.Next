using System.Drawing;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;
using ZZZScannerNext.Ocr;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Rc1Tests()
    {
        yield return ("RC1 pointer events and duplication rebuild", TestDesktopFrames);
        yield return ("RC1 inventory truncation and consensus", TestCountRecovery);
        yield return ("RC1 separate title and quantity readings", TestHeaderMerge);
        yield return ("RC1 detail identity and wrong categories", TestDetailIdentity);
        yield return ("RC1 hover and empty cell evidence", TestCellRecovery);
        yield return ("RC1 window input and thumb geometry", TestWindowAndThumb);
        yield return ("RC1 moved then rebounded must not send second wheel", TestRebound);
        yield return ("RC1 capture switch resets scroll confirmation", TestCaptureInterruption);
        yield return ("RC1 adaptive scroll observation and generation", TestAdaptiveScroll);
        yield return ("RC1 verified overlap requires agreement", TestOverlapRecovery);
        // Only the 12 distances are from the reports. The follow-up frames are synthetic.
        yield return ("RC1 release after 63 items", () => ReplayRelease([41,32,23,16,20,20,15,8,5,4,13,0]));
        yield return ("RC1 release after 144 items", () => ReplayRelease([24,36,26,15,27,13,7,7,3,5,17,0]));
        if (Environment.GetEnvironmentVariable("ZZZ_SCANNER_RC1_FIXTURE") is { Length: > 0 } path)
            yield return ("RC1 local warehouse OCR at native resolutions", () => CheckWarehouseFixture(path));
    }

    private static Task TestDesktopFrames()
    {
        var state = new DxgiTimeoutCacheState(1000);
        AssertTrue(!state.ObserveDesktop(0, 0) && !state.HasCachedFrame);
        AssertTrue(state.ObserveDesktop(100, 1));
        AssertTrue(!state.ObserveDesktop(0, 0));
        AssertEqual(1L, state.FrameSequence);
        AssertTrue(!state.IsStalled(50, 60, out _));
        state.Invalidate();
        AssertEqual(1, state.Generation);
        AssertTrue(!state.TryUseCachedFrameOnTimeout(70, 150, out _));
        AssertTrue(!state.ObserveDesktop(0, 0));
        AssertTrue(state.IsStalled(800, 1050, out _));
        AssertTrue(state.ObserveDesktop(1800, 2));
        AssertEqual(2L, state.FrameSequence);
        AssertTrue(state.TryUseCachedFrameOnTimeout(1900, 1980, out _));
        return Task.CompletedTask;
    }

    private static Task TestCountRecovery()
    {
        var policy = new WarehousePreflightPolicy();
        foreach (var bad in new[] { "100/300", "537/30", "3501/3000", "15370/3000", "537/30000", "2/3000 3/3000" })
            AssertTrue(!WarehousePreflightEvaluator.EvaluateHeader($"驱动仓库[{bad}]", 1, policy).InventoryCountDetected);
        foreach (var good in new[] { "537|3000", "3001／3000", "3500\\3000", "537｜3000" })
            AssertTrue(WarehousePreflightEvaluator.EvaluateHeader($"驱动仓库[{good}]", 1, policy).InventoryCountDetected);
        var votes = new InventoryVotes(2);
        AssertTrue(!votes.Add(537, 3000, false) && votes.Add(537, 3000, false));
        votes = new InventoryVotes(2);
        AssertTrue(!votes.Add(537, 3000, false) && !votes.Add(587, 3000, false));
        AssertTrue(!votes.Add(537, 3000, false) && votes.Add(537, 3000, false));
        votes = new InventoryVotes(2);
        AssertTrue(!votes.Add(3500, 3000, false) && !votes.Add(3500, 3000, false) && votes.Add(3500, 3000, false));
        return Task.CompletedTask;
    }

    private static Task TestHeaderMerge()
    {
        var title = WarehousePreflightEvaluator.EvaluateHeader("驱动仓库", .9f);
        var number = WarehousePreflightEvaluator.EvaluateHeader("[872/3000]", .95f);
        var wrong = WarehousePreflightEvaluator.EvaluateHeader("音擎仓库[872/3000]", .95f);
        foreach (var combined in new[] { WarehouseRecovery.MergeReadings(title, number), WarehouseRecovery.MergeReadings(number, title) })
        {
            AssertTrue(combined.HeaderDetected && combined.SeparateCount && combined.InventoryCount == 872);
            AssertTrue(WarehouseRecovery.WrongCategory(WarehouseRecovery.MergeReadings(combined, wrong).NormalizedText));
        }
        AssertTrue(!WarehouseRecovery.MergeReadings(title, number with { Confidence = .6f }).InventoryCountDetected);
        var votes = new InventoryVotes(2);
        AssertTrue(!votes.Add(872, 3000, true) && !votes.Add(872, 3000, false) && votes.Add(872, 3000, false));
        return Task.CompletedTask;
    }

    private static Task TestDetailIdentity()
    {
        var wiki = WikiData.Load();
        var name = wiki.DiscCatalog.Sets.First().Name;
        bool Match(string label, string level, string stat, float confidence = 1) =>
            WarehouseRecovery.MatchesDisc(wiki, [new(confidence, label), new(1, level), new(1, stat)]);
        AssertTrue(Match(name + "[1]", "15/15", "生命值"));
        AssertTrue(Match("纖羽之誓[5]", "等级15/15", "电属性伤害加成", .82f));
        AssertTrue(!Match(name + "[1]", "16/15", "生命值"));
        AssertTrue(!Match(name + "[1]", "15/15", "暴击率"));
        AssertTrue(!Match(name + "[1]", "15/15", "生命值", .4f));
        AssertTrue(!Match("識羽之哲[1]", "等级15/15", "生命值", .769f));
        AssertTrue(!Match("未知套装[1]", "15/15", "生命值"));
        AssertTrue(WarehouseRecovery.WrongCategory("音擎仓库[200/2000]"));
        return Task.CompletedTask;
    }

    private static Task TestCellRecovery()
    {
        using var patch = new Bitmap(49, 49);
        using var g = Graphics.FromImage(patch);
        g.Clear(Color.Black);
        AssertTrue(!CellObservation.HasCardFeatures(patch));
        g.FillRectangle(Brushes.White, 10, 8, 24, 30);
        AssertTrue(CellObservation.HasCardFeatures(patch));
        static string? Read(params OcrResult[] samples)
        {
            var readings = new CellObservation.QualityReadings();
            foreach (var sample in samples)
                if (readings.Observe(sample, out var rarity)) return rarity;
            return null;
        }
        AssertEqual("S", Read(new(.95f, "等级15/15"), new(.96f, "等级15/15"))!);
        AssertEqual("A", Read(new(1, "03/12"), new(1, "03/12"))!);
        AssertEqual("B", Read(new(1, "09/09"), new(1, "09/09"))!);
        AssertTrue(Read(new(.78f, "15/15"), new(1, "15/15")) is null);
        AssertTrue(Read(new(1, "15/15"), new(1, "10/12")) is null);
        AssertTrue(Read(new(1, "15/12"), new(1, "15/12")) is null);
        AssertEqual("S", Read(new(1, "15/15"), new(.8f, "10/12"), new(1, "15/15"))!);
        AssertTrue(Read(new(1, "15/15"), new(1, "14/15"), new(1, "14/15")) is null);
        var slot = new CellObservation();
        slot.Observe(null, false);
        slot.Observe(null, false);
        AssertTrue(!slot.Empty);
        slot.Observe(null, true);
        AssertTrue(!slot.Empty && slot.Rarity is null);
        slot.Observe(null, true);
        AssertTrue(slot.Occupied);
        for (int i = 0; i < 3; i++) slot.Observe(null, false);
        AssertTrue(slot.Empty && !slot.Occupied);
        slot.Observe("A", true);
        slot.Observe("S", true);
        AssertTrue(slot.Rarity is null);
        slot.Observe("S", true);
        AssertEqual("S", slot.Rarity!);
        return Task.CompletedTask;
    }

    private static Task TestWindowAndThumb()
    {
        RowVisualSignature[] original = [new(1, [10,20]), new(2, [40,50])];
        AssertTrue(ScanController.SameViewport(original, original));
        AssertTrue(!ScanController.SameViewport(original, [original[1], original[0]]));
        var bounds = new Rectangle(-1600, 100, 1600, 900);
        AssertTrue(GameWindow.IsTargetValid(bounds, new(-50, 110), new(-51, 110)));
        AssertTrue(!GameWindow.IsTargetValid(bounds, new(-50, 110), new(-40, 110)));
        AssertTrue(!GameWindow.IsTargetValid(bounds, new(-1, 110), new(0, 110)));
        AssertTrue(ScrollRecovery.CanDrag(650, 684, 242, 862, 650, 685));
        AssertTrue(!ScrollRecovery.CanDrag(249, 284, 242, 862, 249, 284));
        AssertTrue(!ScrollRecovery.CanDrag(650, 684, 242, 862, 623, 655));
        return Task.CompletedTask;
    }

    private static async Task TestRebound()
    {
        var count = 0;
        var moved = RowAdvanceEvaluator.Evaluate(70, 3, 80, 40);
        var zero = RowAdvanceEvaluator.Evaluate(3, 60, 80, 3);
        var result = await RowScrollCoordinator.RunAsync(2, ScrollAcceptMode.Safe, 50,
            (_, _) => { count++; return Task.CompletedTask; },
            (_, sample, phase, _) => Task.FromResult(phase == RowScrollPhase.FastProbe && sample == 1
                ? new RowScrollObservation(moved, 25, 7, 1)
                : new RowScrollObservation(zero, 0, 0, 0)), null, CancellationToken.None);
        AssertEqual(1, count);
        AssertEqual(RowScrollCoordinatorOutcome.AmbiguousStop, result.Outcome);
    }

    private static async Task TestCaptureInterruption()
    {
        var one = RowAdvanceEvaluator.Evaluate(70, 3, 80, 40);
        var zero = RowAdvanceEvaluator.Evaluate(3, 60, 80, 3);
        foreach (var resumes in new[] { false, true })
        {
            var count = 0;
            var samples = 0;
            var result = await RowScrollCoordinator.RunAsync(2, ScrollAcceptMode.Safe, 50,
                (_, _) => { count++; return Task.CompletedTask; },
                (_, _, _, _) =>
                {
                    samples++;
                    return Task.FromResult(new RowScrollObservation(resumes ? one : zero, 0, resumes ? 7 : 0,
                        CaptureInterrupted: samples == 2));
                }, null, CancellationToken.None);
            AssertEqual(1, count);
            AssertEqual(resumes ? RowScrollCoordinatorOutcome.Accepted : RowScrollCoordinatorOutcome.AmbiguousStop, result.Outcome);
            if (resumes) AssertEqual(4, samples);
        }
    }

    private static Task TestAdaptiveScroll()
    {
        var policy = new ScrollRecovery();
        AssertEqual(500, policy.SettleBudget(1));
        for (var i = 0; i < 12; i++) policy.Record(1, 550);
        AssertEqual(700, policy.SettleBudget(1));
        AssertEqual(500, policy.SettleBudget(2));
        AssertTrue(ScrollRecovery.ContinueRelease(260, 24, 24, 600));
        AssertTrue(!ScrollRecovery.ContinueRelease(600, 2, 24, 600));
        return Task.CompletedTask;
    }

    private static Task TestOverlapRecovery()
    {
        var one = RowAdvanceEvaluator.Evaluate(70, 3, 80, 40);
        var thumb = RowAdvanceEvaluator.ReconcileScrollbarPosition(one, 7, 7.4);
        AssertTrue(ScrollRecovery.CanConfirmOverlap(one, thumb, 7, true, false));
        AssertTrue(!ScrollRecovery.CanConfirmOverlap(one, thumb, 7, true, true));
        AssertTrue(!ScrollRecovery.CanConfirmOverlap(one, thumb, 7, false, false));
        AssertTrue(!ScrollRecovery.CanConfirmOverlap(one with { Strong = false }, thumb, 7, true, false));
        AssertTrue(!ScrollRecovery.CanConfirmOverlap(one, thumb, -7, true, false));
        return Task.CompletedTask;
    }

    private static Task ReplayRelease(int[] distances)
    {
        var baseline = 3;
        var one = RowAdvanceEvaluator.Evaluate(70, 3, 80, 40);
        foreach (var nextRow in new[] { 1, 2, 3 })
        {
            var tracker = new SelectionAnchorReleaseTracker();
            var anchor = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 2, 9, 100, 0, [], .1);
            foreach (var distance in distances)
            {
                tracker.Observe(anchor, one, distance <= RowScrollCoordinator.StableFrameTolerance);
                AssertTrue(tracker.StableFrames < 2);
            }
            AssertEqual(1, tracker.StableFrames);
            AssertTrue(ScrollRecovery.ContinueRelease(146, distances.Length, 24, 600));
            tracker.Observe(anchor, one, true, false);
            AssertEqual(1, tracker.StableFrames);
            var next = anchor with { Row = nextRow };
            var evidence = SelectionAnchorAdvancePolicy.Reconcile(one, next, baseline);
            tracker.Observe(next, evidence, true);
            AssertEqual(nextRow == 2, tracker.StableFrames >= 2 && evidence.Decision == RowAdvanceDecision.OneRow);
        }
        return Task.CompletedTask;
    }

    private static Task CheckWarehouseFixture(string path)
    {
        using var recognizer = new PaddleOcrRecognizer(AppPaths.ModelFile, AppPaths.CharacterDictFile, 1);
        var profile = ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
        var wiki = WikiData.Load();
        var positive = 0;
        var negative = 0;
        var detailConfirmed = 0;
        foreach (var file in Directory.EnumerateFiles(path, "*.png").Where(f =>
                     Path.GetFileName(f) is not ("gutter-strip.png" or "scrollbar-crop.png")))
        {
            using var image = new Bitmap(file);
            Rectangle Rect(string key)
            {
                var r = profile.Rectangle(key);
                return new Rectangle((int)Math.Round(r.X * image.Width), (int)Math.Round(r.Y * image.Height),
                    (int)Math.Round(r.Width * image.Width), (int)Math.Round(r.Height * image.Height));
            }
            Point Map(string key) => GameWindow.MapToScreenPoint(new Rectangle(Point.Empty, image.Size), profile.Point(key), 96);
            var recovery = new WarehouseRecovery(wiki, [Rect("name"), Rect("level"), Rect("mainStat")]);
            WarehouseHeaderProbeResult header = default;
            var structure = WarehousePreflightEvaluator.EvaluateStructure(image, Rect("listGridRect"), Rect("detailPanel"),
                Map("driveDiscOffset"), (Size)Map("driveDiscStep"));
            var page = recovery.CheckPage(image, Rect("inventoryCount"), ref header, structure, new(), recognizer, Console.WriteLine);
            var detail = recovery.ConfirmDetail(image, default, structure, new(), recognizer);
            AssertTrue(!recovery.ConfirmDetail(image, header with { NormalizedText = "音擎仓库" }, structure, new(), recognizer));
            if (Path.GetFileName(file) == "preflight-1920.png")
            {
                AssertTrue(!page && !detail && !header.HeaderDetected);
                negative++;
                continue;
            }
            var health = WarehousePreflightEvaluator.EvaluateCaptureHealth(image);
            AssertTrue(page && WarehousePreflightEvaluator.IsStrongConfirmationAccepted(health, header, structure, new()));
            AssertEqual(872, header.InventoryCount ?? -1);
            if (detail) detailConfirmed++;
            // At 720p and 900p the title is readable but the name can be ambiguous.
            if (image.Height >= 1080) AssertTrue(detail);
            positive++;
        }
        AssertEqual(23, positive);
        AssertEqual(1, negative);
        AssertTrue(detailConfirmed >= 21);
        Console.WriteLine($"RC1 warehouse title and count={positive}, detail={detailConfirmed}, negative={negative}");
        return Task.CompletedTask;
    }
}
