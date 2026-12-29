using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static class NavigationReplay202
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private static string Fixture(string sub, string file) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", sub, file);

    // No raw image or full-grid scores exist for E01. Never infer a physical displacement.
    private static void ReplayIncident(JsonElement e)
    {
        int N(string name) => e.GetProperty(name).GetInt32();
        Check(N("schema") == 1 && N("visited") == 27 && N("completed") == 27 && N("failed") == 0
            && N("delta") == -120 && N("initialLimit") == 24 && N("requiredMatches") == 2
            && N("printedMatches") == 1 && N("finalMatches") == 0
            && N("tick") < N("accepted") && N("rejected") < N("end")
            && e.GetProperty("physicalRows").ValueKind == JsonValueKind.Null
            && e.GetProperty("oldGridScores").ValueKind == JsonValueKind.Null
            && e.GetProperty("code").GetString() == "scan_navigation_failed", "E01 terminal");
        var frames = e.GetProperty("frames").Deserialize<int[][]>()!;
        Check(frames.Length == 95 && N("wait") == frames[0][0]+1, "E01 missing release");
        int lastMs = -1;
        for (int i=0; i<frames.Length; i++)
        {
            var s = frames[i];
            Check(s.Length == 10 && s[0] == N("accepted")+2+2*i+(i==0?0:1) && s[1] >= lastMs
                && s[2] == 2 && s[3] == 9 && s[4] == 100 && s[5] == 1 && s[6] == 0
                && s[7] is 2 or 3 && s[8] is 4 or 5 && s[9] == 11, $"E01 frame {i+1}");
            lastMs = s[1];
        }
        Check(frames[^1][0]+2 == N("rejected"), "E01 order");
    }

    // Drives the production observation coordinator with virtual elapsed times.
    private sealed record Reading(int Ms, int Rows, int FrameDelta=0, bool Fresh=true, bool Interrupted=false);
    private static async Task<(RowScrollCoordinatorResult Outcome,int Wheels)> ReplayObservations(
        IReadOnlyList<Reading> samples, int maxTicks=1, bool gridTracking=false)
    {
        int ordinal=0, wheels=0;
        long now=0;
        var result = await RowScrollCoordinator.RunAsync(maxTicks, ScrollAcceptMode.Safe, 10,
            (_, token) => { token.ThrowIfCancellationRequested(); wheels++; return Task.CompletedTask; },
            (_,_,_,_) =>
            {
                var r = samples[Math.Min(ordinal++, samples.Count-1)];
                now += r.Ms;
                var grid=RowAdvanceEvaluator.Evaluate(r.Rows==0?0:60, r.Rows==1?0:60,
                    r.Rows==2?0:60, r.Rows==0?0:60);
                return Task.FromResult(new RowScrollObservation(grid,r.FrameDelta,gridTracking ? null : 0,
                    r.Rows,r.Fresh,r.Interrupted,gridTracking));
            }, null, CancellationToken.None, quietWindowMs:1400, elapsedMilliseconds:()=>now);
        return (result,wheels);
    }

    private sealed record Step(long Ms,string Action,int Sequence,int Epoch,int Top);
    private static void Verify(IReadOnlyList<Step> trace, int expected, int sent, int origin=1)
    {
        Check(trace.Count>0 && trace.Count(x=>x.Action=="wheel")==sent, "dispatch count");
        int seq=0, epoch=0, stage=0;
        long time=0;
        foreach(var s in trace)
        {
            Check(s.Ms>=time && s.Epoch>=epoch && s.Sequence>=seq && stage<4, "stale or post-terminal record");
            Check(s.Top == (s.Action=="commit" ? origin+expected : origin), "wrong logical position");
            stage = s.Action switch
            {
                "frame" when s.Sequence>seq => stage,
                "wheel" when stage is 0 or 1 && seq>0 => 1,
                "release" when stage==1 => 2,
                "handoff" when stage==2 => 3,
                "commit" when stage==3 && expected>0 => 4,
                "reject" when stage is 1 or 2 && expected==0 => 4,
                "cancel" when expected==0 => 4,
                _ => throw new InvalidDataException($"out of order {s.Action}")
            };
            time=s.Ms; seq=s.Sequence; epoch=s.Epoch;
        }
        Check(stage==4,"missing terminal");
    }

    // Device knows only pixel inputs and their timing. Expected results stay in the caller.
    private sealed class Device(Bitmap before, Bitmap after, int travel, int delay, bool rebound,
        int resetAt, CancellationTokenSource? cancel, Bitmap? intermediate = null,
        string fault = "") : INavigationWindow
    {
        public Rectangle ClientScreenRect => new(0,0,1920,1080);
        public int Dpi => 96;
        public string ActiveCaptureMode => "dxgi";
        public string ActiveFrameBackend => "dxgi-raw";
        public string LastCaptureDiagnostic => "offline";
        public long ActiveMilliseconds { get; private set; }
        public long Timestamp => ActiveMilliseconds * Stopwatch.Frequency / 1000;
        public double AcquireMilliseconds => 0;
        public int CaptureGeneration { get; private set; }
        public ScrollRecovery ScrollRecovery { get; } = new();
        public LeftClickRecord? LastLeftClick => new(new Point(1295,670),0,1,0);
        public long WheelEpoch { get; private set; }
        private int sequence;
        private long? dispatched;
        private bool released;
        public bool AtEnd => fault.StartsWith("trial-end-",StringComparison.Ordinal);
        public int HeldViews { get; private set; }
        public int ReleaseViews { get; private set; }
        private bool Moved => dispatched.HasValue && ActiveMilliseconds-dispatched.Value>=delay && !(released && rebound);
        public List<Step> Steps { get; } = [];
        public List<string> Calls { get; } = [];
        public int Origin { get; init; } = 1;
        public void Mark(string name,int? top=null) => Steps.Add(new(ActiveMilliseconds,name,sequence,CaptureGeneration,top??Origin));
        public Func<bool>? ResumeCheck { get; private set; }
        public void SetResumeCheck(Func<bool> verify) { ResumeCheck=verify; Calls.Add("guard"); }
        public Point ToScreenPoint(PointF p,bool clientToScreen=true) =>
            GameWindow.MapToScreenPoint(ClientScreenRect,p,Dpi,clientToScreen);
        public Rectangle ToScreenRectangle(RectangleF r) => new(ToScreenPoint(r.Location),
            new Size((int)Math.Round(r.Width*1920),(int)Math.Round(r.Height*1080)));
        public Task DelayAsync(int ms,CancellationToken token)
        {
            Calls.Add($"delay {ms}");
            ActiveMilliseconds+=ms;
            if(dispatched is long start && ActiveMilliseconds-start>=resetAt) CaptureGeneration=1;
            if(dispatched is long sent && (fault!="trial-jump-cancel" || ActiveMilliseconds-sent>=40))
                cancel?.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
        public void MoveCursor(Point p)
        {
            Calls.Add($"move {p.X} {p.Y}");
            if(dispatched.HasValue && !released && p.X>1300) { released=true; Mark("release"); }
        }
        public bool TryMouseWheel(int delta,Func<bool>? validate)
        {
            Calls.Add($"wheel {delta}");
            if (fault=="trial-guard") CaptureGeneration++;
            if(validate!=null && !validate()) return false;
            Check(delta==-120, "unexpected input");
            WheelEpoch++; dispatched=ActiveMilliseconds; Mark("wheel"); return true;
        }
        public Bitmap Capture(Rectangle bounds)
        {
            Calls.Add($"bitmap {bounds}");
            if (fault=="stationary" && bounds.Contains(1366,252))
            {
                var frame = new Bitmap(bounds.Width,bounds.Height,PixelFormat.Format32bppArgb);
                using var g = Graphics.FromImage(frame);
                g.DrawImageUnscaled(before,80-bounds.Left,192-bounds.Top);
                g.FillRectangle(Brushes.Gray,1364-bounds.Left,252-bounds.Top,5,12);
                return frame;
            }
            if(bounds.Width==5)
            {
                var thumb = new Bitmap(5,bounds.Height);
                using var g=Graphics.FromImage(thumb);
                if (travel != int.MinValue) g.FillRectangle(Brushes.Gray,0,AtEnd ? bounds.Height-12 : 10+(Moved?travel:0),5,12);
                return thumb;
            }
            var local=bounds; local.Offset(-80,-192);
            Check(new Rectangle(Point.Empty,before.Size).Contains(local),"bad crop");
            if (fault=="trial-repeated" && dispatched is long wheel && !Moved)
            {
                int offset=(int)Math.Clamp(ActiveMilliseconds-wheel-10,0,40)*175/40;
                using var frame=new Bitmap(before.Width,before.Height);
                using var g=Graphics.FromImage(frame);
                g.DrawImageUnscaled(before,0,-offset);
                g.DrawImageUnscaled(before,0,525-offset);
                return frame.Clone(local,PixelFormat.Format32bppArgb);
            }
            var image = Moved ? after : before;
            if (AtEnd && dispatched.HasValue)
            {
                // The thumb remains flush throughout. The wheel can take effect only
                // after the pointer has left the list and one old image was captured.
                if (released) ReleaseViews++;
                else HeldViews++;
                image = fault switch
                {
                    "trial-end-late" or "trial-end-cached" when ReleaseViews >= 2 => after,
                    "trial-end-flash" when ReleaseViews == 2 => after,
                    "trial-end-stretch" when !released && HeldViews == NavigationMotion202.MaxFrames + 4 => intermediate!,
                    _ => before
                };
            }
            else if (intermediate != null && dispatched is long start && ActiveMilliseconds - start == 70)
                image = intermediate;
            return image.Clone(local,PixelFormat.Format32bppArgb);
        }
        public CapturedFrame CaptureFrame(Rectangle bounds)
        {
            if(++sequence>500) throw new InvalidDataException("unbounded capture");
            if(fault=="trial-pair-refocus" && sequence==2) CaptureGeneration++;
            Mark("frame");
            if (fault=="trial-origin-cached" && sequence is 3 or 4 && !dispatched.HasValue)
                return new BitmapCapturedFrame(Capture(bounds),"offline",false,2);
            if (fault=="trial-end-cached" && released && ReleaseViews==0 && bounds.Width>5)
                return new BitmapCapturedFrame(Capture(bounds),"offline",false,sequence-1);
            if (fault.StartsWith("trial-hover-",StringComparison.Ordinal) && bounds.Width>5 && Moved)
            {
                // The hover highlight disappears with the cursor. Cached reads
                // before the first present have no new pixels or position vote.
                var image=Capture(bounds);
                if (!released)
                {
                    using var g=Graphics.FromImage(image);
                    g.FillRectangle(Brushes.White,530,242,12,212);
                }
                else
                {
                    ReleaseViews++;
                    if (fault=="trial-hover-gap" ? ReleaseViews==2 : ReleaseViews<=(fault=="trial-hover-long" ? 12 : 1))
                        return new BitmapCapturedFrame(image,"offline",false,sequence-1);
                }
                return new BitmapCapturedFrame(image,"offline",true,sequence);
            }
            long native = fault=="trial-stale" && dispatched.HasValue && released ? 1 : sequence;
            var backend = fault=="trial-backend" && released ? "gdi" : "offline";
            return new BitmapCapturedFrame(Capture(bounds),backend,true,native);
        }
        public CapturedFrame CaptureStaticFrame(Rectangle bounds)
        {
            Calls.Add("static");
            Check(fault!="trial-origin-cached" || sequence is not (2 or 3) || dispatched.HasValue,
                "temporary static frame used as a grid origin");
            Check(fault!="trial-end-cached" || !released || ReleaseViews>0 || bounds.Width==5,
                "cached release substituted a static frame");
            return CaptureFrame(bounds);
        }
        public CapturedFrame? CropCurrent(Rectangle bounds,long seq,int epoch)
        {
            Calls.Add($"crop {bounds} {seq} {epoch}");
            if (fault=="stationary" && seq>0 && seq==sequence && epoch==CaptureGeneration)
                return new BitmapCapturedFrame(Capture(bounds),"offline",false,seq);
            return null;
        }
        public int[] CaptureSelectionSamples(Rectangle bounds)=>throw new InvalidOperationException();
        public void LeftClick(Point point,int durationMs=0)=>throw new InvalidOperationException("unexpected click");
        public bool TryClickProbedCell(GameWindow.InputFrame frame,int generation)=>throw new InvalidOperationException();
    }

    internal static async Task PixelCase(string output,string id,int travel,int actual, int delay=0,
        bool rebound=false, bool cancel=false, int resetAt=int.MaxValue, int requiredFrames=2
#if SCANNER_202_OBSERVE
        , NavigationObservation202Sink? observer = null, bool alignment = true
#endif
        )
    {
        var directory=Directory.CreateDirectory(Path.Combine(output,id)).FullName;
        var profile=ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
        using var before=new Bitmap(Fixture("SelectionAnchor","selected-r3-c9.png"));
        using var after=new Bitmap(Fixture("SelectionAnchor","wheel-after.png"));
        if (id is "trial-repeated" or "trial-jump" or "trial-jump-cancel" or "trial-jump-reset")
        {
            // The same endpoints can represent a full step or just a selection jump.
            using var tile=before.Clone(new Rectangle(0,175,1096,175), PixelFormat.Format32bppArgb);
            using (var background=Graphics.FromImage(before))
                for(int y=0;y<before.Height;y+=175) background.DrawImageUnscaled(tile,0,y);
            using var canvas=Graphics.FromImage(after);
            canvas.DrawImageUnscaled(before,0,-175);
            canvas.DrawImageUnscaled(before,0,350);
        }
        // Synthetic one/two-row shifts of real grid pixels. The exposed new rows have no item labels.
        if(id is "double" or "shift" or "trial-double" or "trial-recover-double" or "trial-pair-double")
        {
            using var canvas=Graphics.FromImage(after);
            canvas.Clear(Color.Black);
            canvas.DrawImageUnscaled(before,0,id.EndsWith("double",StringComparison.Ordinal)?-350:-175);
        }
        using var cancellation=new CancellationTokenSource();
        using var intermediate = id == "trial-end-stretch" ? new Bitmap(before.Width,before.Height) :
            id.StartsWith("motion-", StringComparison.Ordinal) ? new Bitmap(Fixture("SelectionAnchor","wheel-motion-002.png")) : null;
        if (id == "trial-end-stretch")
        {
            using var canvas = Graphics.FromImage(intermediate!);
            canvas.DrawImageUnscaled(before,0,-25);
        }
        bool pair = id.StartsWith("trial-pair-",StringComparison.Ordinal);
        int origin = pair ? 6 : 1;
        var device=new Device(before,after,travel,delay,rebound,resetAt,cancel?cancellation:null,intermediate,id)
            { Origin=origin };
        bool trial = id.StartsWith("trial-",StringComparison.Ordinal);
        if(id=="double")
        {
            device.ScrollRecovery.SettleBudget(0);
            for(int i=0;i<5;i++)device.ScrollRecovery.RecordPitch(0,6);
        }
        var grid=device.ToScreenRectangle(profile.Rectangle("listGridRect"));
        var rows=ScanController.BuildVisualRowSignatureRects(grid,4);
        var positions=new VerifiedInventoryTraversal(9);
        for(int previous=1; previous<origin; previous++) positions.Advance(previous,1,true);
        using(var log=new ScanController.ScanLog(Path.Combine(directory,"scan.log")))
        {
#if SCANNER_202_OBSERVE
            log.AlignmentEnabled = alignment;
            using var action = observer?.Begin(1, 1, cancellation.Token);
            action?.RecordCoverage(new HashSet<int>{1,2,3});
#endif
            var continuity=new ScanController.ViewportContinuity(device,profile,log,990) { GridNavigation=trial };
            int thumbEnd = device.AtEnd ? device.ToScreenPoint(profile.Point("scrollBarBottom")).Y : 263;
            continuity.Remember(origin,ScanController.CaptureRowSignatures(device,rows),new(true,thumbEnd-11,thumbEnd,1366,thumbEnd-6));
            try
            {
                var result=await ScanController.ScrollVerifiedRowAsync(device,profile,ScrollAcceptMode.Safe,grid,
                    rows,origin,107,pair || id is "double" or "trial-recover-double",log,0,cancellation.Token,
                    new(SelectionAnchorMode.Verify,"fixture",new() { RequiredStableFrames=requiredFrames },false),observeEnd:true,continuity:continuity
#if SCANNER_202_OBSERVE
                    , navObserve202: action
#else
                    , pendingOffset: 3, gridPairs: pair || id=="trial-recover-double",
                    estimatedCount: 990, gridStability: (device.CaptureGeneration, origin-1)
#endif
                    );
                if (id.StartsWith("trial-hover-",StringComparison.Ordinal))
                    Check(result.Success && result.CoolDown==(id!="trial-hover-cached") &&
                        device.ReleaseViews==(id=="trial-hover-long" ? 15 : 4),id+" unexpected cooldown or fresh frame count");
                if (device.AtEnd)
                {
                    Check(device.HeldViews > NavigationMotion202.MaxFrames && device.ReleaseViews >= 2 &&
                        device.WheelEpoch == 1, id + " incomplete end probe or extra wheel");
                    if (id is "trial-end-stretch" or "trial-end-swallowed")
                    {
                        Check(result.Proof == RowShiftProof.Bottom && result.GridOriginConfirmed &&
                            result.ObservedEndReturn == (id == "trial-end-stretch") &&
                            result.ExpectedSelection is { Row: 3, Column: 9 }, id + " missing or invented end response");
                        Check(result.AcceptsTail(9,9,null,27) == (id == "trial-end-stretch") &&
                            !result.AcceptsTail(9,9,45,27) && result.AcceptsTail(8,9,35,27) &&
                            !result.AcceptsTail(null,9,null,27), id + " unsafe tail admission");
                        await ScanController.ConfirmHandoffAsync(device,profile,grid,rows,result.AfterRows!,
                            result.ExpectedSelection,log,cancellation.Token);
                    }
                    else Check(result.Proof != RowShiftProof.Bottom && !result.ObservedEndReturn &&
                        !result.GridOriginConfirmed, id + " late movement treated as bottom");
                }
                if(!result.Success)
                {
                    device.Mark("reject");
#if SCANNER_202_OBSERVE
                    action?.Complete(result, false, 1);
#endif
                }
                else
                {
                    int generation = device.CaptureGeneration;
                    if (!trial) continuity.Remember(1+result.RowsAdvanced,result.AfterRows!,result.Thumb);
                    var settled = await ScanController.ConfirmHandoffAsync(device,profile,grid,rows,result.AfterRows!,
                        result.ExpectedSelection,log,cancellation.Token);
                    device.Mark("handoff");
                    var top=await ScanController.CommitVerifiedScrollAsync(device,profile,result,
                        Enumerable.Range(1,origin+2).ToHashSet(),origin,107,110,rows,positions,log,cancellation.Token,trial ? generation : null);
                    if (trial) continuity.Remember(top,settled,result.Thumb);
                    Check(positions.Capture(top+2,3,1)!=null,"untrusted");
                    device.Mark("commit",top);
#if SCANNER_202_OBSERVE
                    action?.Complete(result, true, top);
#endif
                }
            }
            catch(OperationCanceledException) when(cancel && cancellation.IsCancellationRequested) {device.Mark("cancel");}
        }
        File.WriteAllLines(Path.Combine(directory,"calls.txt"),device.Calls);
        var trace=device.Steps;
        File.WriteAllText(Path.Combine(directory,"actions.json"),JsonSerializer.Serialize(trace));
        Console.WriteLine($"{id} {trace[^1].Action} top={trace[^1].Top} ms={trace[^1].Ms} frames={trace[^1].Sequence}");
        if (id=="trial-guard")
        {
            Check(trace[^1].Action=="reject" && device.WheelEpoch==0 && device.CaptureGeneration>0,
                "generation changed during final guard");
            return;
        }
        int sent = pair && !cancel && resetAt==int.MaxValue && id!="trial-pair-refocus" ? 2 : 1;
        if (id=="trial-pair-refocus")
            Check(device.CaptureGeneration==1 && trace.Single(s=>s.Action=="wheel").Epoch==1,
                "a new baseline must earn its own stable steps");
        Verify(trace,actual,sent,origin);
        if (id is "trial-jump-cancel" or "trial-jump-reset")
        {
            var start=trace.Single(s=>s.Action=="wheel").Ms;
            Check(trace.Count(s=>s.Action=="frame" && s.Ms>start && s.Ms<start+40)>=2 &&
                !trace.Any(s=>s.Action=="release"),"interruption during remaining hold");
        }
        if (id is "trial-repeated" or "trial-jump")
        {
            var start=trace.Single(s=>s.Action=="wheel").Ms;
            Check(trace.Any(s=>s.Action=="frame" && s.Ms>start && s.Ms<start+profile.ScrollTickDelayMs) &&
                trace.Single(s=>s.Action=="release").Ms>=start+profile.ScrollTickDelayMs,
                "observe during the wheel hold without releasing early");
            if (id=="trial-repeated")
                Check(File.ReadLines(Path.Combine(directory,"scan.log")).Count(l=>l.Contains("observation=motion_cross_check"))==2,
                    "repeated rows advanced without a tracked step and two release confirmations");
        }
        if (id=="trial-origin-cached")
            Check(trace.Single(s=>s.Action=="wheel").Sequence>=5,"wheel dispatched before fresh origin");
        if (device.AtEnd)
        {
            var events = File.ReadAllLines(Path.Combine(directory,"scan.log"));
            Check(events.Any(l=>l.Contains("ROW_SCROLL_START:") && l.Contains("maxTicks=1")) &&
                events.Any(l=>l.Contains("ROW_SCROLL_RELEASE_EVIDENCE:") && l.Contains("provisionalDecision=NoMove")),
                id + " did not exercise stationary end release");
            if (id is "trial-end-late" or "trial-end-cached")
            {
                var decisions = events.Where(l=>l.Contains("GRID_DECISION:")).ToArray();
                Check(decisions.Select((line,i)=>line.Contains($"sample={i+1},")).All(x=>x) &&
                    decisions.Count(l=>l.Contains("candidate=OneRow")) == requiredFrames &&
                    decisions.Count(l=>l.Contains("action=Commit")) == 1 &&
                    !events.Any(l=>l.Contains("VIEWPORT_WAIT_ALIGNMENT:")), "late end step missed grid confirmation");
            }
            if (id is "trial-end-stretch" or "trial-end-swallowed")
                Check(!events.Any(l=>l.Contains("GRID_DECISION:")), id + " spurious advance decision at end");
        }
        if (pair && sent==2)
        {
            var times=trace.Where(t=>t.Action=="wheel").Select(t=>t.Ms).ToArray();
            Check(times[1]-times[0]==FixedTwoRowScrollPolicy.TwoRowDetentIntervalMs,"detent spacing");
        }
        Check((trace[^1].Action=="cancel")==cancel,"cancel");
        if(resetAt<int.MaxValue) Check(device.CaptureGeneration==1,"reset not hit");
        if(id is "tiny" or "zero")
        {
            var events=File.ReadAllLines(Path.Combine(directory,"scan.log"));
            Check(events.Count(l=>l.Contains("VIEWPORT_WAIT_ALIGNMENT:"))==1 &&
                events[^1].Contains("still_settling_after_release"),"wrong rejection path");
#if SCANNER_202_OBSERVE
            if (!alignment) return;
            using var report=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory,"navigation-202.alignment.json")));
            var samples=report.RootElement.GetProperty("Samples");
            Check(samples.GetArrayLength()==96 && samples[0].GetProperty("SampleBudget").GetInt32()==24 &&
                samples[95].GetProperty("SampleBudget").GetInt32()==96 &&
                samples.EnumerateArray().All(s=>s.GetProperty("BeforeGate").GetInt32()==1 &&
                    s.GetProperty("AfterGate").GetInt32()==0),"gate accounting");
#endif
        }
        if(actual>0)
        {
            Reject(()=>Verify(trace.Where(s=>s.Action!="handoff").ToArray(),actual,sent,origin));
            Reject(()=>Verify([..trace.Take(trace.Count-1),trace[^1] with {Top=origin+actual+1}],actual,sent,origin));
        }
        else Reject(()=>Verify([..trace.Take(trace.Count-1),trace[^1] with {Action="commit",Top=origin+1}],actual,sent,origin));
    }


    private static void Reject(Action action)
    {
        try { action(); } catch(InvalidDataException) { return; }
        throw new InvalidDataException("tampered result accepted");
    }

    public static async Task<int> Run(string output)
    {
        if(Directory.Exists(output)) throw new IOException("Choose a fresh output directory");
        Directory.CreateDirectory(output);
        using var doc=JsonDocument.Parse(File.ReadAllBytes(Fixture("Navigation202","e01.json")));
        ReplayIncident(doc.RootElement);
        // A thumb that reaches the bottom of the strip need not reach the
        // bottom of the shared desktop crop. Screen coordinates can be negative.
        using (var bitmap = new Bitmap(48, 40))
        {
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.FillRectangle(Brushes.Red, 33, 20, 5, 15);
            using var frame = new BitmapCapturedFrame(new Bitmap(bitmap),"offline",true,41);
            var track = ScanController.ReadScrollbarThumb(frame,new Rectangle(-50,-21,5,21),
                Color.Red,0,true,new Point(33,9));
            Check(track.Found && track.StartY==-10 && track.EndY==-1 && track.CenterX==-48 &&
                track.FrameSequence==41,"thumb escaped shared crop");
        }
        var votes=new List<object>();
        foreach(int? d in new int?[]{null,0,1,2,3,5,6})
        foreach(var margin in new[]{0,6,7,20})
        {
            var vote=ReleaseAlignment.Evaluate(5,d,0,d,RowAdvanceEvaluator.Evaluate(4+margin,4,65,20));
            Check(vote.Accepted==(d>=2 || margin>6),"legacy threshold");
            votes.Add(new{d,margin,vote});
        }
        File.WriteAllText(Path.Combine(output,"votes.json"),JsonSerializer.Serialize(votes));
        var late=await ReplayObservations([new(10,0),new(10,1,30),new(10,1)]);
        Check(late.Outcome.Accepted && late.Wheels==1,"delayed");
        var stale=await ReplayObservations([new(10,1,0,false)]);
        Check(!stale.Outcome.Accepted,"cached frame");
        var two=await ReplayObservations([new(10,2)]);
        Check(two.Outcome.Evidence.Decision==RowAdvanceDecision.TwoRows,"two");
        var falseTwo=await ReplayObservations([new(10,2,30),new(10,1)]);
        Check(falseTwo.Outcome.Accepted && falseTwo.Outcome.Evidence.Decision==RowAdvanceDecision.OneRow,"transient overshoot");
        var retry=await ReplayObservations([new(10,0,1)],2);
        Check(retry.Wheels==2 && !retry.Outcome.Accepted,"retry after responsive quiet window");
        var gridRetry=await ReplayObservations([new(10,0,1)],2,true);
        var gridDelayed=await ReplayObservations([new(10,0,1),new(10,1,15),new(10,1)],2,true);
        Check(gridRetry.Wheels==2 && !gridRetry.Outcome.Accepted &&
            gridDelayed.Wheels==1 && gridDelayed.Outcome.Accepted,"grid retry and late response");
        var frozen=await ReplayObservations([new(10,0)],2);
        Check(frozen.Wheels==1 && !frozen.Outcome.Accepted,"no retry on freeze");
        var interrupted=await ReplayObservations([new(10,0,1,true,true)],2);
        Check(interrupted.Wheels==1 && !interrupted.Outcome.Accepted,"no retry across generation");
        Check(ScrollRecovery.ContinueRelease(599,23,24,600) && !ScrollRecovery.ContinueRelease(600,23,24,600)
            && ScrollRecovery.ContinueRelease(1999,95,96,2000) && !ScrollRecovery.ContinueRelease(2000,95,96,2000),
            "time boundary");
        await PixelCase(output,"one",4,1);
        await PixelCase(output,"double",12,2);
        await PixelCase(output,"late",4,1,220);
        await PixelCase(output,"cancel",4,0,cancel:true);
        await PixelCase(output,"reset",4,1,resetAt:61);
        await PixelCase(output,"rebound",4,0,rebound:true);
        await PixelCase(output,"tiny",1,0);
        await PixelCase(output,"zero",0,0);
#if !SCANNER_202_OBSERVE && !SCANNER_201_OBSERVE
        using (var same = new Bitmap(Fixture("SelectionAnchor","selected-r3-c9.png")))
        using (var log = new ScanController.ScanLog(Path.Combine(output,"resume.log")))
        {
            var profile = ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
            var device = new Device(same,same,0,0,false,int.MaxValue,null,fault:"stationary");
            var bounds = device.ToScreenRectangle(profile.Rectangle("listGridRect"));
            var rows = ScanController.CaptureRowSignatures(device,ScanController.BuildVisualRowSignatureRects(bounds,4));
            var continuity = new ScanController.ViewportContinuity(device,profile,log,990) { GridNavigation=true };
            foreach (bool sameFrame in new[] { false, true })
            foreach (int delta in new[] { 0, 1, -1, 2, -2, 5, -5 })
            {
                continuity.Remember(6,rows,new(true,252+delta,263+delta,1366,257+delta));
                bool stationary = Math.Abs(delta)<=1;
                Check(device.ResumeCheck!()==stationary,"resume contradicted by track");
                try
                {
                    var before = device.Steps[^1].Sequence;
                    long seq = sameFrame ? before : 0;
                    var accepted = await continuity.StillCurrentAsync(seq,0,CancellationToken.None);
                    Check(stationary && accepted,"same rows hid a displaced viewport");
                    Check(device.Steps[^1].Sequence==before+(sameFrame ? 0 : 1),"grid and track acquired separately");
                }
                catch (ScannerFailureException e) when (!stationary && e.Code=="scan_navigation_failed") { }
            }
            Check(device.WheelEpoch==0,"unexpected stationary input");
        }
        foreach (var travel in new[] {int.MinValue,-8,0,1,2,3,5,6,220})
            await PixelCase(output,"trial-"+travel,travel,1);
        await PixelCase(output,"trial-rebound",0,0,rebound:true);
        await PixelCase(output,"trial-reset",0,0,resetAt:61);
        await PixelCase(output,"trial-cancel",1,0,cancel:true);
        await PixelCase(output,"trial-double",1,0);
        await PixelCase(output,"trial-recover-double",0,2);
        await PixelCase(output,"trial-pair-double",int.MinValue,2);
        await PixelCase(output,"trial-pair-single",0,1);
        await PixelCase(output,"trial-pair-cancel",1,0,cancel:true);
        await PixelCase(output,"trial-pair-reset",1,0,resetAt:30);
        await PixelCase(output,"trial-pair-refocus",1,1);
        using (var picture = new Bitmap(Fixture("SelectionAnchor","selected-r3-c9.png")))
        {
            var profile = ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
            var geometry = SelectionAnchorGeometry.FromProfile(profile, new Rectangle(0,0,1920,1080),
                new Rectangle(80,192,picture.Width,picture.Height));
            var origin = NavigationVision202.Measure(picture,geometry,9,new(),1,0,0);
            var constant = origin.Patches.Select(region => region.Select((_,i) => region[i/4*4]).ToArray()).ToArray();
            Check(!GridEvidence202.CanSeparateSteps(origin with {Patches=constant}),"ambiguous rows requested a double");
            for (int i=0; i<8; i++) constant[0][i]=[(byte)((i%4)*65)];
            Check(GridEvidence202.CanSeparateSteps(origin with {Patches=constant}),"two discriminating columns");
            for (int i=4; i<8; i++) constant[0][i]=[0];
            Check(!GridEvidence202.CanSeparateSteps(origin with {Patches=constant}),"single discriminating column");
        }
        Check(FixedTwoRowScrollPolicy.CanRequestGridPair(true,true,false,ScanPace.Normal,6,1016,5,3),
            "valid grid pair");
        foreach (int required in new[] {2,3,4,5})
        {
            Check(!FixedTwoRowScrollPolicy.NeedsCooldown(1,true,2,required,required,false) &&
                !FixedTwoRowScrollPolicy.NeedsCooldown(1,true,2,required,required+1,true) &&
                FixedTwoRowScrollPolicy.NeedsCooldown(1,true,2,required,required+1,false) &&
                FixedTwoRowScrollPolicy.NeedsCooldown(1,true,2,required,required+2,true) &&
                FixedTwoRowScrollPolicy.NeedsCooldown(1,true,1,required,required,true) &&
                FixedTwoRowScrollPolicy.NeedsCooldown(2,false,1,required,required,true), "pair cooldown");
        }
        Check(!FixedTwoRowScrollPolicy.CanRequestGridPair(true,true,false,ScanPace.Normal,6,null,5,3) &&
            !FixedTwoRowScrollPolicy.CanRequestGridPair(true,true,false,ScanPace.Normal,107,1016,5,3) &&
            !FixedTwoRowScrollPolicy.CanRequestGridPair(true,true,false,ScanPace.Normal,6,1016,4,3) &&
            !FixedTwoRowScrollPolicy.CanRequestGridPair(true,true,false,ScanPace.Normal,6,1016,5,2) &&
            !FixedTwoRowScrollPolicy.CanRequestGridPair(true,true,false,ScanPace.Uneven,6,1016,5,3),
            "unsafe pair request");
        await PixelCase(output,"trial-guard",1,0);
        await PixelCase(output,"trial-stale",1,0);
        await PixelCase(output,"trial-backend",1,0);
        await PixelCase(output,"trial-late",0,1,220);
        await PixelCase(output,"trial-end-late",0,1);
        await PixelCase(output,"trial-end-cached",0,1,requiredFrames:3);
        await PixelCase(output,"trial-origin-cached",1,1,requiredFrames:4);
        await PixelCase(output,"trial-five-frames",1,1,requiredFrames:5);
        await PixelCase(output,"trial-end-flash",0,0);
        await PixelCase(output,"trial-end-swallowed",0,0);
        await PixelCase(output,"trial-end-stretch",0,0);
        await PixelCase(output,"trial-repeated",0,1,50);
        await PixelCase(output,"trial-jump",0,0);
        await PixelCase(output,"trial-jump-cancel",0,0,cancel:true);
        await PixelCase(output,"trial-jump-reset",0,0,resetAt:40);
        await PixelCase(output,"trial-hover-cached",0,1);
        await PixelCase(output,"trial-hover-gap",0,1);
        await PixelCase(output,"trial-hover-long",0,1);
#endif
#if SCANNER_202_OBSERVE
        var overflow=Directory.CreateDirectory(Path.Combine(output,"overflow"));
        using(var log=new ScanController.ScanLog(Path.Combine(overflow.FullName,"scan.log")))
        {
            for(int i=0;i<4098;i++)log.ObserveAlignment(1,i,0,i,i,default,default,1,default,24,600);
            Check(log.Dropped==2,"lost overflow count");
        }
        using var dropped=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(overflow.FullName,"navigation-202.alignment.json")));
        Check(!dropped.RootElement.GetProperty("Complete").GetBoolean(),"overflow marked complete");
#endif
        Console.WriteLine("PASS C1 E01+legacy gates+observations+pixel replay");
        return 0;
    }
}
