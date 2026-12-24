using System.Collections.Concurrent;
using System.Drawing;
using System.Text.Json;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;
using ZZZScannerNext.Ocr;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    // Text is injected after recognition. No assumption about how often a real image yields these strings.
    private static void ProbeOcr()
    {
        var cleaner = new DriveDiscCleaner(WikiData.Load());
        var kind = TargetVerificationKind.ChangedText;
        var differences = 0;
        void Check(string id, string expected, string actual)
        {
            if (expected != actual) differences++;
            Console.WriteLine($"{id} expected={expected} actual={actual} match={expected == actual}");
        }

        foreach (var (id, level, value, slot, valid) in new[]
        {
            ("fixed12",12,"1870",1,true), ("wrong12",12,"2200",1,false),
            ("fixed15",15,"2200",1,true), ("fixed0",0,"550",1,true),
            ("variable15",15,"30%",4,true), ("wrong15",15,"7.5%",4,false),
            ("variable0",0,"7.5%",4,true)
        })
        {
            var fields = Fields($"呼啸沙龙[{slot}]", $"{level}/15", "生命值", value, "攻击力", "19");
            var item = SampleDisc(1);
            item.Level = level;
            item.Slot = slot;
            item.MainStat["生命值"] = slot == 1 ? int.Parse(value) : value;
            var expected = valid ? "accept" : "review";
            Check("OCR-01/clean/" + id, expected, Read(() => cleaner.Clean(1, "S", fields)));
            Check("OCR-01/recover/" + id, expected,
                Read(() => RecoveredDisc.Read(JsonSerializer.SerializeToElement(item, JsonDefaults.Wire), 0)));
        }

        foreach (var (id, level, slot, raw, expected) in new[]
        {
            ("hp0",0,1,"：550","550"), ("hp3",3,1,":880","880"),
            ("wrong-level",3,1,"：550","review"), ("unit",0,1,"：550%","review"),
            ("double",0,1,"：:550","review"), ("split",0,1,"5:50","review"),
            ("suffix",0,1,"550:","review"), ("digits",0,1,"：551","review"),
            ("ratio",15,4,"：30.0%","30%"), ("ratio-wrong",12,5,":30%","review"),
            ("space",0,1,": 550","review"), ("sign",0,1,":+550","review")
        })
        {
            var fields = Fields($"呼啸沙龙[{slot}]", $"{level:00}/15", "生命值", raw, "攻击力", "19");
            DriveDiscExport? cleaned = null;
            try { cleaned = cleaner.Clean(1,"S",fields); }
            catch (InvalidDataException) { }
            Check("OCR-02/main/" + id, expected, cleaned?.MainStat["生命值"].ToString() ?? "review");
            if (cleaned is not null)
            {
                var saved = RecoveredDisc.Read(JsonSerializer.SerializeToElement(cleaned, JsonDefaults.Wire), 0);
                AssertEqual(expected, saved.MainStat["生命值"].ToString()!);
            }
        }
        foreach (var (id, slot, value) in new[] { ("flat",1,":2200"), ("ratio",4,"：30%"), ("sub",1,":2.4%") })
        {
            var item = SampleDisc(1);
            item.Slot = slot;
            if (id == "sub") item.SubStats[0] = new() { ["暴击率"] = value };
            else item.MainStat["生命值"] = value;
            Check("OCR-02/raw-recovery/" + id, "review",
                Read(() => RecoveredDisc.Read(JsonSerializer.SerializeToElement(item, JsonDefaults.Wire), 0)));
        }
        foreach (var (id, panel, check, expected) in new[]
        {
            ("colon0","：550","00/15","stop"), ("colon3","：880","03/15","stop"),
            ("colon-valid",":1870","12/15","stop"), ("colon-wrong","：2200","12/15","review"),
            ("ratio-colon","：30","12/15","review"), ("ratio5-colon","：30.0%","12/15","review"),
            ("ratio6-colon",":30%","12/15","review"), ("ratio6-colon-ok",":25.5%","12/15","stop"),
            ("level12","1870","12/15","stop"), ("misread15","2200","12/15","review"),
            ("misread15decimal","2200.0","12/15","review"),
            ("ratio-no-unit","30","12/15","review"), ("ratio","30.0%","12/15","review"),
            ("ratio5","30","12/15","review"), ("ratio6","30","12/15","review"),
            ("ratio5-ok","25.5","12/15","stop"), ("ratio6-ok","25.5","12/15","stop"),
            ("fixed-no-ratio","30","12/15","stop"),
            ("different","2200","15/15","review"), ("unrelated-missing","","12/15","stop")
        })
            WithRc21Dir(dir =>
            {
                using var capture = new ScanController.DiscCapture(2,"S",new Bitmap(1,1),new Rectangle[6],kind,new(1,2),expectedOrdinal:2);
                var slot = id.StartsWith("ratio5") ? 5 : id.StartsWith("ratio6") ? 6 : id.StartsWith("ratio") ? 4 : 1;
                var level = id == "colon0" ? 0 : id == "colon3" ? 3 : 12;
                var fields = Fields($"呼啸沙龙[{slot}]",$"{level:00}/15","生命值",panel,"攻击力","");
                ScanController.OcrWorkResult stop;
                try { stop = ScanController.ConfirmLevelStop(capture,fields,new(level,15),new(1,check)); }
                catch (InvalidDataException) { Check("OCR-01/stop/" + id, expected, "review"); return; }
                var (reason, indices, _) = Commit(dir,3,[Success(3),stop,Success(1)],true);
                Check("OCR-01/stop/" + id, expected, reason == "non_level_15_stop" && indices == "1" ? "stop" : "unexpected");
            }).GetAwaiter().GetResult();

        foreach (var (id, stat, value, expected) in new[]
        {
            ("split","攻击力","1/9","review"), ("plain","攻击力","19","19"),
            ("prefix-full","生命值+1","：224","224"), ("prefix","生命值+1",":224","224"),
            ("inside","生命值+1","2:24","review"), ("double","生命值+1","::224","review"),
            ("suffix","生命值+1","224:","review"), ("bad-value","生命值+1",":225","review"),
            ("text","生命值+1","值224","review"), ("unit-conflict","生命值+1",":224%","review"),
            ("decimal","暴击率","2,40%","2.4%"), ("title","套装效果","","none"),
            ("title-with-value","套装效果","19","review"), ("partial-title","攻击力效果","19","review"),
            ("blank","攻击力","","review"), ("unit","攻击力","19%","review")
        })
        {
            var fields = stat == "生命值+1"
                ? Fields("呼啸沙龙[2]","15/15","攻击力","316","防御力","15",stat,value)
                : Fields("呼啸沙龙[1]","15/15","生命值","2200","防御力","15",stat,value);
            string actual;
            try
            {
                var item = cleaner.Clean(1,"S",fields);
                AssertEqual("15",item.SubStats.First()["防御力"].ToString()!);
                if (item.SubStats.Count > 1) AssertEqual(stat.Split('+')[0],item.SubStats.Last().Single().Key);
                actual = item.SubStats.Count == 1 ? "none" : item.SubStats.Last().Single().Value.ToString()!;
            }
            catch (InvalidDataException) { actual = "review"; }
            Check("OCR-02/" + id,expected,actual);
        }
        foreach (var (name, expected) in new[] { ("甲甲甲甲","review"), ("呼啸沙龙","呼啸沙龙"), ("雾中奏鸣曲","雾中奏鸣曲") })
        {
            var fields = Fields(name+"[1]","15/15","生命值","2200","攻击力","19");
            string actual;
            try
            {
                actual = cleaner.Clean(1,"S",fields).Name;
            }
            catch (InvalidDataException) { actual = "review"; }
            Check("OCR-03/clean/" + name,expected,actual);
            var independent = SampleDisc(1);
            independent.Name = name;
            try { actual = RecoveredDisc.Read(JsonSerializer.SerializeToElement(independent,JsonDefaults.Wire),0).Name; }
            catch (InvalidDataException) { actual = "review"; }
            Check("OCR-03/recover/" + name,expected,actual);
        }

        foreach (var (id, order, reason, committed, epochs) in new[]
        {
            ("ordered",new[]{1,2},"","1,2",0), ("reversed",new[]{2,1},"","1,2",0),
            ("duplicate-pending",new[]{2,2,1},"ocr_incomplete","1,2",0),
            ("duplicate-committed",new[]{1,1,2},"ocr_incomplete","1,2",0),
            ("failure",new[]{3,-2,1,4},"ocr_item_failed","1,3,4",0),
            ("gap",new[]{3,1,4},"ocr_incomplete","1,3,4",0),
            ("recovered",new[]{-1,-2,-3,4,-5,6},"ocr_item_failed","4,6",1),
            ("unreadable",new[]{-1,-2,-3,-4,-5,-6},"ocr_item_failed","",2)
        })
            WithRc21Dir(dir =>
            {
                var seen = new HashSet<int>();
                var actual = Commit(dir,order.Max(Math.Abs),order.Select(i=>i>0 ? Success(i,!seen.Add(i)) :
                    ScanController.OcrWorkResult.Failure(-i,kind,"invalid","invalid",new(1,-i))),false);
                Check("O08-O10/" + id,(reason,committed,epochs).ToString(),actual.ToString());
            }).GetAwaiter().GetResult();

        Console.WriteLine($"ocr differences={differences}");
        if (differences != 0) Environment.ExitCode = 1;

        static OcrResult[] Fields(params string[] fields) => fields.Select(text => new OcrResult(1,text)).ToArray();
        static string Read(Func<DriveDiscExport> parse)
        {
            try { parse(); return "accept"; }
            catch (InvalidDataException) { return "review"; }
        }
        ScanController.OcrWorkResult Success(int index, bool repeat = false)
        {
            var disc = SampleDisc(index);
            disc.Name = new[] { "呼啸沙龙", "啄木鸟电音", "流光咏叹", "混沌爵士", "极地重金属", "炎狱重金属" }[index-1];
            if (repeat) disc.Name = "自由蓝调";
            return ScanController.OcrWorkResult.Success(index,disc,kind,null,new(1,index));
        }

        static (string, string, int) Commit(string dir, int queued, IEnumerable<ScanController.OcrWorkResult> sequence, bool level)
        {
            using var queue = new BlockingCollection<ScanController.OcrWorkResult>();
            foreach (var result in sequence) queue.Add(result);
            queue.CompleteAdding();
            var counters = new ScanController.Counters { Queued=queued,Visited=queued };
            using var log = new ScanController.ScanLog(Path.Combine(dir,"scan.log"));
            using var stop = new CancellationTokenSource();
            var results = new ConcurrentBag<DriveDiscExport>();
            ScanController.ConsumeOcrResults(queue,results,counters,dir,new Progress<ScanProgress>(),log,
                new DuplicateGuard(9),new ScanOptions { StopAtNonLevel15=level },stop);
            // Simulate a successfully visited grid. Only the consumer's veto is under test.
            var outcome = ScanOutcome.Decide(counters.StopReason,false,true,true,queued,counters.Completed,
                counters.Failed,0,counters.StopAfterIndex,level,queued == counters.Completed && counters.Failed == 0);
            AssertEqual(outcome.Code == "",outcome.InventoryComplete);
            AssertTrue(results.All(d=>d.Name != "自由蓝调"));
            var saved = results.Count == 0 ? "" : string.Join(",",ScanCheckpoint.ReadJournal(dir).Select(d=>d.Index));
            AssertEqual(string.Join(",",results.Select(d=>d.Index).Order()),saved);
            return (outcome.Code,saved,counters.HealthEpoch);
        }
    }
}
