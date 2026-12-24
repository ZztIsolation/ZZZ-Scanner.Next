using System.Collections.Concurrent;
using System.Drawing;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;
using ZZZScannerNext.Ocr;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Rc32CTests()
    {
        yield return ("RC3.2-C visible substat loss in real OCR batch", () => WithRc21Dir(CheckDamagedSubstat));
        foreach (var issue in new[] { "missing-level", "missing-stats", "null-stat", "null-quality", "wrong-slot",
            "negative", "invalid-type", "duplicate-field", "broken-tail", "too-many", "bad-level", "unknown-stat" })
            foreach (bool journal in new[] { true, false })
                yield return ($"RC3.2-C recovery {issue} journal={journal}",
                    () => WithRc21Dir(dir => InvalidRecovery(dir, issue, journal)));
        foreach (string problem in new[] { "name", "value", "both", "truncated", "oversized", "main", "duplicate", "garbage" })
            yield return ("RC3.2-C rejects " + problem, () => UnreadableFields(problem));
        yield return ("RC3.2-C set effect is outside the list", EffectBoundary);
        yield return ("RC3.2-C mixed quality with damaged stop item", () => WithRc21Dir(CheckFilteredStop));
        yield return ("RC3.2-C numeric evidence and locale", CheckNumericEvidence);
        foreach (string issue in new[] { "valid", "wrong-cell", "no-position", "bad-level", "missing-return", "filtered" })
            yield return ("RC3.2-C stop evidence " + issue, () => WithRc21Dir(dir => CheckStopProof(dir, issue)));
        foreach (int column in new[] { 1, 3, 0 })
            yield return ($"RC3.2-C reject duplicate, gap or missing stop position {column}",
                () => WithRc21Dir(dir => CheckLevelPosition(dir, column)));
    }

    private static void CheckDamagedSubstat(string dir)
    {
        using var stream = new MemoryStream(Convert.FromBase64String(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "ocr-equivalence.png.b64"))));
        using var good = new Bitmap(stream);
        Rectangle[] fields = [new(0,0,225,40), new(0,40,135,30), new(0,70,302,41),
            new(0,111,100,41), new(0,152,302,41), new(0,193,100,41)];
        using var damaged = new Bitmap(good);
        using (var g = Graphics.FromImage(damaged))
        {
            using var fill = new SolidBrush(good.GetPixel(0, 193));
            g.FillRectangle(fill, fields[5]);
            g.DrawLine(Pens.White, 40, 209, 40, 213);
        }
        bool[] presence = new bool[12];
        for (int i = 0; i < 6; i++) presence[i] = i < 4 ||
            VisualProbeEvaluator.EvaluateRelativeTextRowPresence(damaged, fields[2], fields[i], new Point(5,5)).Present;
        var layout = ScanController.EvaluateVariableRoiLayout(presence, Enumerable.Range(1,12).Select(i => i.ToString()).ToArray());
        AssertTrue(layout.ValidBoundary);
        AssertEqual(6, layout.Count);
        using var recognizer = new PaddleOcrRecognizer(AppPaths.ModelFile, AppPaths.CharacterDictFile, 1);
        var raw = recognizer.Recognize(damaged, fields);
        AssertTrue(!string.IsNullOrWhiteSpace(raw[4].Text) && string.IsNullOrWhiteSpace(raw[5].Text),
            $"unexpected damaged fixture OCR: {raw[4].Text} / {raw[5].Text}");
        using var input = new BlockingCollection<ScanController.DiscCapture>();
        using var output = new BlockingCollection<ScanController.OcrWorkResult>();
        using var log = new ScanController.ScanLog(Path.Combine(dir, "scan.log"));
        using var diagnostics = new OcrDiagnosticsWriter(Path.Combine(dir, "ocr.csv"));
        for (int i = 1; i <= 3; i++)
            input.Add(new(i, "S", new Bitmap(i == 2 ? damaged : good), fields,
                TargetVerificationKind.IdenticalNeighborRoundTrip, new(1, i)));
        input.CompleteAdding();
        var counters = new ScanController.Counters { Queued = 3 };
        var options = new ScanOptions { OcrBatchSize = 3, StopAtNonLevel15 = false };
        var controller = new ScanController(ScanProfileFile.Load(), WikiData.Load());
        controller.ConsumeOcrWorker(input, output, dir, options, log, 1, 1, counters, diagnostics,
            null, null, null, null, false);
        output.CompleteAdding();
        using var stop = new CancellationTokenSource();
        var items = new ConcurrentBag<DriveDiscExport>();
        ScanController.ConsumeOcrResults(output, items, counters, dir, new Progress<ScanProgress>(), log,
            new DuplicateGuard(9), options, stop);
        Console.WriteLine($"damaged-visible-roi completed={counters.Completed}, failed={counters.Failed}, retries={counters.Retries}");
        AssertEqual(1, counters.Retries);
        AssertEqual(1, counters.Failed);
        AssertEqual(2, counters.Completed);
        AssertTrue(!stop.IsCancellationRequested && items.All(d => d.SubStats.Count == 1));
        AssertTrue(ScanCheckpoint.ReadJournal(dir).Select(d => d.Index).SequenceEqual([1, 3]));
        AssertTrue(File.Exists(Path.Combine(dir, "failed-items", "0002.json")));
        AssertTrue(ScanOutcome.Decide(null,false,true,true,3,2,1,0).Partial);
    }

    private static void InvalidRecovery(string dir, string issue, bool journal)
    {
        var disc = JsonSerializer.SerializeToNode(SampleDisc(1), JsonDefaults.Wire)!.AsObject();
        switch (issue)
        {
            case "missing-level": disc.Remove("等级"); break;
            case "missing-stats": disc.Remove("副属性"); break;
            case "null-stat": disc["副属性"]![0] = null; break;
            case "null-quality": disc["品质"] = null; disc["最大等级"] = 88; break;
            case "wrong-slot": disc["主属性"] = new JsonObject { ["暴击率"] = "24%" }; break;
            case "negative": disc["主属性"]!["生命值"] = -1; break;
            case "invalid-type": disc["主属性"]!["生命值"] = "2200"; break;
            case "too-many": for (int i=0; i<4; i++) disc["副属性"]!.AsArray().Add(disc["副属性"]![0]!.DeepClone()); break;
            case "bad-level": disc["等级"] = 16; break;
            case "unknown-stat": disc["副属性"]![0] = new JsonObject { ["不存在"] = 10 }; break;
        }
        var json = disc.ToJsonString(JsonDefaults.Wire);
        if (issue == "duplicate-field") json = "{\"等级\":0," + json[1..];
        if (issue == "broken-tail") json = "{broken}";
        var file = journal ? ScanCheckpoint.JournalName : ScanCheckpoint.SnapshotName;
        File.WriteAllText(Path.Combine(dir, file), journal ? json + "\n" : "[" + json + "]");
        AssertThrows<InvalidDataException>(() => ScanCheckpoint.Recover(dir));
        AssertTrue(!File.Exists(Path.Combine(dir, "export.recovered.partial.json")));
        var alternate = journal ? ScanCheckpoint.SnapshotName : ScanCheckpoint.JournalName;
        var valid = JsonSerializer.Serialize(SampleDisc(1), JsonDefaults.Wire);
        File.WriteAllText(Path.Combine(dir, alternate), journal ? "[" + valid + "]" : valid + "\n");
        ScanCheckpoint.Recover(dir, out var source);
        AssertEqual(alternate, source);
    }

    private static Task UnreadableFields(string problem)
    {
        var fields = new List<string> { "呼啸沙龙[1]", "等级15/15", "生命值", "2200", "暴击率", "2.4%" };
        switch (problem)
        {
            case "name": fields[4] = " "; break;
            case "value": fields[5] = ""; break;
            case "both": fields[4] = fields[5] = ""; break;
            case "main": fields[3] = ""; break;
            case "truncated": fields.RemoveAt(5); break;
            case "oversized": fields.AddRange(Enumerable.Repeat("异常精通", 8)); break;
            case "duplicate": fields.AddRange(["暴击率+1","4.8%"]); break;
            case "garbage": fields[5] = "??"; break;
        }
        var cleaner = new DriveDiscCleaner(WikiData.Load());
        AssertThrows<InvalidDataException>(() => cleaner.Clean(1, "S", fields.Select(s => new OcrResult(1,s)).ToArray()));
        return Task.CompletedTask;
    }

    private static Task EffectBoundary()
    {
        var cleaner = new DriveDiscCleaner(WikiData.Load());
        var result = cleaner.Clean(1,"S", [new(1,"呼啸沙龙[1]"), new(1,"等级15/15"), new(1,"生命值"),
            new(1,"2200"), new(1,"攻击力"), new(1,"19"), new(1,"攻击力+1"), new(1,"6%"),
            new(1,"套装效果"), new(1,"")]);
        AssertEqual(2, result.SubStats.Count);
        AssertThrows<InvalidDataException>(() => cleaner.Clean(1,"S",
            [new(1,"呼啸沙龙[1]"), new(1,"等级15/15"), new(1,"生命值"), new(1,"2200"),
             new(1,"套装效果"), new(1,""), new(1,"攻击力"), new(1,"19")]));
        return Task.CompletedTask;
    }

    private static Task CheckNumericEvidence()
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("de-DE");
            var wiki = WikiData.Load();
            var cleaner = new DriveDiscCleaner(wiki);
            DriveDiscExport Disc(string name, string main, string value, string crit) =>
                cleaner.Clean(1,"S",[new(1,name), new(1,"15/15"), new(1,main),
                    new(1,value), new(1,"暴击率"), new(1,crit)]);
            AssertThrows<InvalidDataException>(() => Disc("ABC[1]", "生命值","2200","2.4%"));
            foreach (var label in new[] { "属性伤害", "属性伤害加成", "伤害加成", "水属性伤害加成", "雷属性伤害加成" })
                AssertThrows<InvalidDataException>(() => Disc("呼啸沙龙[5]", label,"30%","2.4%"));
            foreach (var element in new[] { "物理", "以太", "火", "冰", "电", "风" })
            {
                var key = element + (element.Length == 1 ? "属性" : "") + "伤害加成";
                foreach (var suffix in new[] { "伤害加成", "属性伤害加成" })
                    AssertTrue(Disc("呼啸沙龙[5]", element + suffix, "30%", "2.4%").MainStat.ContainsKey(key));
            }
            AssertThrows<InvalidDataException>(() => Disc("呼啸沙龙[45]", "生命值","30%","2.4%"));
            foreach (var label in new[] { "山大王[4]", "山大王[4】", "山大王[4〕", "山大王[4」", "山大王【４】" })
            {
                bool Conflict(string value) => DriveDiscCleaner.ConflictsWithLevel(
                    [new(1,label), new(1,"12/15"), new(1,"攻击力"), new(1,value)], "S", new(12,15), wiki.StatRules);
                AssertTrue(Conflict("30"));
                AssertTrue(!Conflict("25.5"));
            }
            foreach (var label in new[] { "呼4啸沙龙[5]", "呼啸沙龙[５]", "呼啸沙龙[5】", "呼啸沙龙[5〕", "呼啸沙龙[5」" })
                AssertEqual(5, Disc(label, "生命值","30%","2.4%").Slot);
            foreach (var main in new[] { "316", "31.6%" })
                AssertThrows<InvalidDataException>(() => Disc("呼啸沙龙[4]", "攻击力",main,"2.4%"));
            foreach (var crit in new[] { "99%", "1", "24..0%", "2%4", "0" })
                AssertThrows<InvalidDataException>(() => Disc("呼啸沙龙[1]", "生命值","2200",crit));
            foreach (var crit in new[] { "2.4%", "2,4%", "2.40％", "2.4" })
            {
                var disc = Disc("呼啸沙龙[4]", "攻击力","30%",crit);
                AssertEqual("2.4%", disc.SubStats.Single()["暴击率"].ToString()!);
                var json = JsonSerializer.SerializeToElement(disc, JsonDefaults.Wire);
                AssertEqual(1, RecoveredDisc.Read(json, 0).Index);
                disc.SubStats.Single()["暴击率"] = "2,4%";
                var old = JsonSerializer.SerializeToElement(disc, JsonDefaults.Wire);
                AssertEqual("2,4%", RecoveredDisc.Read(old,0).SubStats.Single()["暴击率"].ToString()!);
            }
            foreach (var (grade, max) in new[] { ("S",15), ("A",12), ("B",9) })
            {
                var ranges = wiki.StatRules.MainStatValues[grade];
                foreach (var (slot, names) in wiki.StatRules.SlotMainStats)
                foreach (var main in names)
                {
                    var key = int.Parse(slot) >= 4 && ranges.ContainsKey(main+"%") ? main+"%" : main;
                    var range = ranges[key];
                    for (int level = 0; level <= max; level++)
                    {
                        var item = cleaner.Clean(1, grade,[new(1,$"呼啸沙龙[{slot}]"),new(1,$"{level}/{max}"),
                            new(1,main),new(1,range.All[level])]);
                        var json = JsonSerializer.SerializeToElement(item, JsonDefaults.Wire);
                        AssertEqual(grade, RecoveredDisc.Read(json,0).Rarity);
                    }
                }
                foreach (var (stat, range) in wiki.StatRules.SubStatValues[grade])
                foreach (var value in range.All)
                {
                    var item = cleaner.Clean(1,grade,[new(1,"呼啸沙龙[1]"),new(1,$"0/{max}"),
                        new(1,"生命值"),new(1,ranges["生命值"].All[0]),new(1,stat.TrimEnd('%')),new(1,value)]);
                    var json = JsonSerializer.SerializeToElement(item, JsonDefaults.Wire);
                    AssertEqual(1, RecoveredDisc.Read(json,0).SubStats.Count);
                }
            }
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
        return Task.CompletedTask;
    }

    private static void CheckFilteredStop(string dir)
    {
        using var queue = new BlockingCollection<ScanController.OcrWorkResult>();
        using var log = new ScanController.ScanLog(Path.Combine(dir, "scan.log"));
        using var stop = new CancellationTokenSource();
        var counters = new ScanController.Counters { Queued = 3, Filtered = 2, Visited = 5 };
        var selected = new HashSet<string> { "S" };
        AssertTrue(CellObservation.ShouldCapture("pending", selected));
        foreach (var (rarity, max) in new[] { ("A",12), ("B",9), ("S",15) })
        {
            var r = new OcrResult(1,$"等级0/{max}");
            var readings = new CellObservation.QualityReadings();
            AssertTrue(!readings.Observe(r, out _));
            AssertTrue(readings.Observe(r, out var confirmed));
            AssertEqual(rarity, confirmed!);
            AssertEqual(rarity == "S", CellObservation.ShouldCapture(confirmed!, selected));
        }
        using var capture = new ScanController.DiscCapture(2, "S", new Bitmap(1,1),
            new Rectangle[6], TargetVerificationKind.ChangedText, new(1,4), expectedOrdinal: 4);
        OcrResult[] raw = [new(1,"呼啸沙龙[1]"), new(1,"12/15"), new(1,"生命值"),
            new(1,"1870"), new(1,"攻击力"),new(1,"")];
        var level = DriveDiscLevel.Parse(raw[1].Text)!.Value;
        AssertThrows<InvalidDataException>(() => ScanController.ConfirmLevelStop(capture,raw,level,new(1,"15/15")));
        var boundary = ScanController.ConfirmLevelStop(capture,raw,level,new(1,"12/15"));
        AssertTrue(boundary.Export is null);
        queue.Add(ScanController.OcrWorkResult.Success(3,SampleDisc(3),TargetVerificationKind.ChangedText,null,new(1,5)));
        queue.Add(boundary);
        queue.Add(ScanController.OcrWorkResult.Success(1,SampleDisc(1),TargetVerificationKind.ChangedText,null,new(1,1)));
        queue.CompleteAdding();
        ScanController.ConsumeOcrResults(queue,new(),counters,dir,new Progress<ScanProgress>(),log,
            new DuplicateGuard(9),new ScanOptions { StopAtNonLevel15 = true },stop);
        AssertEqual("non_level_15_stop", counters.StopReason!);
        AssertEqual(2, counters.StopAfterIndex);
        AssertEqual(1, ScanCheckpoint.ReadJournal(dir).Single().Index);
    }

    private static void CheckStopProof(string dir, string issue)
    {
        var column = issue == "filtered" ? 3 : issue == "wrong-cell" ? 1 : 2;
        var proof = $"index=2, level=12, max={(issue == "bad-level" ? 9 : 15)}";
        if (issue != "no-position") proof += $", logicalRow=1, column={column}, kind={(issue == "missing-return" ? "IdenticalNeighborRoundTrip" : "ChangedText")}";
        var lines = new List<string>
        {
            "[2026-12-21T00:00:00Z] Start scan. StopAtNonLevel15=True, MaxItems=0, OcrWorkers=1, OcrBatchSize=1, OcrQueueCapacity=4, OcrIntraOpThreads=1",
            "[2026-12-21T00:00:00Z] SelectionAnchorMode=Verify",
            "[2026-12-21T00:00:00Z] Traversal: overlap-signature-page. totalRows=20",
            "[2026-12-21T00:00:00Z] EVENT #1 SCAN_PROCESS: candidate=1.0.54-rc3.2-c",
            "[2026-12-21T00:00:01Z] EVENT #2 ITEM_TARGET_VERIFICATION: index=1, kind=ChangedText",
            "[2026-12-21T00:00:01Z] EVENT #3 ITEM_POSITION_VERIFIED: index=1, logicalRow=1, column=1"
        };
        if (issue == "filtered") lines.Add("[2026-12-21T00:00:01Z] EVENT #4 ITEM_FILTERED: logicalRow=1, column=2, rarity=B");
        lines.Add("[2026-12-21T00:00:02Z] EVENT #5 LEVEL_STOP_CONFIRMED: " + proof);
        lines.Add("[2026-12-21T00:00:03Z] EVENT #6 SCAN_TERMINAL: visited=3, queued=2, completed=1, failed=0, partial=True, terminationCode=non_level_15_stop, exportFile=export.partial.json");
        File.WriteAllLines(Path.Combine(dir, "scan.log"), lines);
        File.WriteAllText(Path.Combine(dir,"0002.non15.txt"),"level=12");
        ScanCheckpoint.SaveAtomic(Path.Combine(dir,"export.partial.json"),[SampleDisc(1)]);
        using var sink = new StringWriter();
        var original = Console.Out;
        try
        {
            Console.SetOut(sink);
            AssertEqual(issue is "valid" or "filtered" ? 0 : 1, ScanBenchmark.Run(dir,null));
        }
        finally { Console.SetOut(original); }
    }

    private static void CheckLevelPosition(string dir, int column)
    {
        using var queue = new BlockingCollection<ScanController.OcrWorkResult>();
        using var log = new ScanController.ScanLog(Path.Combine(dir, "scan.log"));
        using var stop = new CancellationTokenSource();
        var counters = new ScanController.Counters { Queued = 2 };
        queue.Add(ScanController.OcrWorkResult.Success(1, SampleDisc(1), TargetVerificationKind.ChangedText, null, new(1,1)));
        queue.Add(new(2, null, TargetVerificationKind.ChangedText, "level", null,
            column == 0 ? null : new(1,column), StopLevel: new(9,15), StopOrdinal: 2));
        queue.CompleteAdding();
        ScanController.ConsumeOcrResults(queue, new(), counters, dir, new Progress<ScanProgress>(), log,
            new DuplicateGuard(9), new ScanOptions { StopAtNonLevel15 = true }, stop);
        AssertEqual("duplicate_guard", counters.StopReason!);
        AssertTrue(!File.Exists(Path.Combine(dir, "0002.non15.txt")));
    }
}
