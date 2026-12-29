#if SCANNER_202_OBSERVE
using System.Diagnostics;
using System.Drawing;
using System.Security.Cryptography;
using System.Text.Json;
using ZZZScannerNext.Scanning;
using static ZZZScannerNext.Scanning.NavigationVision202;

namespace ZZZScannerNext.RegressionTests;

// Only frames.json is visible to this process. Scoring against truth.json happens later.
internal static class VisionReplay202
{
    private sealed record FileSpec(string Sha,int Width,int Height);
    private sealed record Input(string Id,int Height,int X,int Y,string Backend,int? Dpi,string[] Files,double[]? MotionMs);
    private sealed record Corpus(int Schema,string Group,string Split,Dictionary<string,FileSpec> Files,Input[] Pairs);

    private static void Check(bool valid,string problem)
    {
        if(!valid)throw new InvalidDataException(problem);
    }

    public static int Run(string root,string index,string output)
    {
        SelfTest();
        var bytes=File.ReadAllBytes(index);
        var source=JsonSerializer.Deserialize<Corpus>(bytes,new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Check(source.Schema==1 && source.Split=="development" && source.Pairs.Length>0,"invalid corpus");
        var profile=ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
        var seen=new HashSet<string>();
        root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))+Path.DirectorySeparatorChar;
        using var log=new StreamWriter(File.Open(output,FileMode.CreateNew));
        log.WriteLine(JsonSerializer.Serialize(new {build=NavigationObservation202Sink.BuildStamp,index=Convert.ToHexString(SHA256.HashData(bytes)),
            source.Group,source.Split, parts=new[]{"slot","portrait","lock","art"}}));
        int count=0;
        foreach(var input in source.Pairs)
        {
            Check(seen.Add(input.Id) && input.Height is >=540 and <=4320 && input.Files.Length>=2,"bad sample");
            var times=input.MotionMs;
            Check(times==null ? input.Files.Length==2 : times.Length==input.Files.Length-2 && times.Length>=2,"missing frames");
            var frames=new List<Frame>();
            var old=new List<RowVisualSignature[]>();
            var interior=new List<RowVisualSignature[]>();
            long lastTime=-1;
            for(int i=0;i<input.Files.Length;i++)
            {
                string name=input.Files[i],file=Path.GetFullPath(name,root);
                Check(file.StartsWith(root,StringComparison.OrdinalIgnoreCase) && name.EndsWith(".png"),"unexpected path");
                var meta=source.Files[name];
                using var stream=File.OpenRead(file);
                Check(Convert.ToHexString(SHA256.HashData(stream)).Equals(meta.Sha,StringComparison.OrdinalIgnoreCase),"bad frame digest");
                stream.Position=0;
                using var bitmap=new Bitmap(stream);
                var crop=new Rectangle(input.X,input.Y,bitmap.Width,bitmap.Height);
                var client=new Rectangle(0,0,(int)Math.Round(input.Height*16/9d),input.Height);
                Check(bitmap.Width==meta.Width && bitmap.Height==meta.Height && client.Contains(crop),"bad crop");
                var geo=SelectionAnchorGeometry.FromProfile(profile,client,crop);
                // Endpoint-only pairs have order but no frame clock. Exclude them from motion tracking.
                long ms=times==null||i==0||i==input.Files.Length-1 ? lastTime+1 : 1+(long)Math.Round(times[i-1]);
                Check(ms>lastTime,"stale timestamp");
                lastTime=ms;
                frames.Add(Measure(bitmap,geo,9,profile.VisualProbes.SelectionAnchor,i+1,0,ms));
                if(i==0||i==input.Files.Length-1)
                {
                    using var image=new BitmapCapturedFrame((Bitmap)bitmap.Clone(),"offline");
                    var grid=new Rectangle((int)Math.Round(96*geo.ScaleX),(int)Math.Round(208*geo.ScaleY),
                        (int)Math.Round(1216*geo.ScaleX),(int)Math.Round(684*geo.ScaleY));
                    Check(crop.Contains(grid),"missing grid");
                    old.Add(ScanController.ReadRowSignatures(image,crop,ScanController.BuildVisualRowSignatureRects(grid,4)));
                    interior.Add(ScanController.CaptureAnchorRowSignatures(image,geo,grid.X-crop.X,grid.Width));
                }
            }
            // Content alone must never be counted as a successful scroll.
            // Expose the isolated endpoint hypothesis before considering motion.
            var origin = frames[0];
            var end = frames[^1];
            var pair = GridEvidence202.MeasurePair(origin, end, out var compare);
            int? endpoint = null;
            if (origin.FixedRow is 2 or 3 && end.FixedRow.HasValue)
            {
                var reading = GridEvidence202.Observe(end.Sequence,end.Generation,end.TimeMs,
                    true,true,pair,origin.FixedRow.Value,origin.Border.Column,end.FixedRow,end.Border.Column,
                    true,3,false,null,null);
                endpoint = reading.Candidate switch
                {
                    NavigationCandidate202.OneRow => 1,
                    NavigationCandidate202.TwoRows => 2,
                    NavigationCandidate202.NoMove => 0,
                    _ => null
                };
            }
            // The outer endpoints have no capture clock. Reserve the last two
            // timed frames for alignment checks; neither participates in Track.
            var timed = times != null ? frames.GetRange(1, frames.Count - 2) : null;
            var motion = timed == null ? null : Track(timed);
            var witness = timed is { Count: >= 5 }
                ? NavigationMotion202.Assess(frames[0], timed.Take(timed.Count - 2).ToArray()) : null;
            var releases = witness == null ? null : timed!.TakeLast(2).Select(frame =>
                GridEvidence202.MeasurePair(frames[0], frame)).ToArray();
            // Only a measurement check: the historical trace has no dispatch or
            // handoff timing. It must not count as a successful C4 traversal.
            bool? supported = witness == null ? null :
                witness.CanConfirm(releases![0], timed![^2].TimeMs, null) &&
                witness.CanConfirm(releases[1], timed[^1].TimeMs, timed[^2].TimeMs) &&
                releases.All(v => v.Pitch is double pitch && v.Offset is double offset &&
                    v.Residual is double residual && v.BorderShift is double shift &&
                    Math.Abs(offset) <= .04 * pitch && residual <= .04 * pitch &&
                    Math.Abs(shift / pitch - 1) <= NavigationMotion202.RowTolerance);
            log.WriteLine(JsonSerializer.Serialize(new {input.Id,compare,motion,witness,releases,supported,
                endpoint, pair.DistributedRows, separable=GridEvidence202.CanSeparateSteps(origin),
                old=Costs(old),interior=Costs(interior),
                frames=frames.Select(f=>new{f.Sequence,f.Grid,f.Border,f.FixedRow,f.FixedScore,f.CostMs})}));
            count+=frames.Count;
        }
        log.WriteLine(JsonSerializer.Serialize(new {complete=true,pairs=seen.Count,frames=count}));
        Console.WriteLine($"C2 pairs={seen.Count}, frames={count}");
        return 0;
    }

    private static double[] Costs(List<RowVisualSignature[]> rows) =>
        Enumerable.Range(0,3).Select(d=>Enumerable.Range(0,4-d)
            .Average(i=>RowVisualSignatureExtractor.Distance(rows[0][i+d],rows[1][i]))).ToArray();

    internal static void SelfTest()
    {
        var rng = new Random(202);
        foreach (int size in new[] { 0, 1, 15, 16, 17, 129, 1735, 1790, 2560 })
        {
            var left = new byte[size];
            var right = new byte[size];
            rng.NextBytes(left);
            rng.NextBytes(right);
            Check(AbsoluteDifference(left, right) == left.Zip(right, (u,v) => Math.Abs(u-v)).Sum(),
                "strip sum " + size);
        }
        var profile=ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
        var geo=SelectionAnchorGeometry.FromProfile(profile,new Rectangle(-1920,-300,1920,1080),
            new Rectangle(-1840,-108,1248,716));
        Check(geo.Center(3,9)==new Point(1166,425),"client transform");
        Frame Load(string name,long seq,int col=9)
        {
            using var img=new Bitmap(Path.Combine(AppContext.BaseDirectory,"Fixtures","SelectionAnchor",name+".png"));
            return Measure(img,geo,col,new SelectionAnchorPolicy(),seq,1,seq*50);
        }
        var a=Load("selected-r3-c9",1);
        var mid=Load("wheel-motion-002",2);
        var b=Load("wheel-after",3);
        var shift=a.Border.Center-b.Border.Center;
        Check(shift is >170 and <180 && a.Border.Center-mid.Border.Center is >80 and <140,"real trajectory");
        Check(Load("selected-r3-c9",1,4).Border.Center==null,"wrong column");
        var origin = a with { Sequence = 0, TimeMs = 0 };
        var end = a with {Sequence=4,TimeMs=200};
        var stretch = mid with { Grid=a.Grid with {Offset=a.Grid.Offset-25}, Border=a.Border with {Center=a.Border.Center-25} };
        Check(NavigationMotion202.ReturnedAtEnd(origin,[a,stretch],end) &&
            !NavigationMotion202.ReturnedAtEnd(origin,[a],end) &&
            !NavigationMotion202.ReturnedAtEnd(origin,[a,stretch with {Grid=a.Grid}],end) &&
            !NavigationMotion202.ReturnedAtEnd(origin,[a,stretch],end with {Generation=2}) &&
            !NavigationMotion202.ReturnedAtEnd(origin,[a,b],end),"full-tail response");
        bool Supports(params Frame[] samples) => NavigationMotion202.Assess(origin, samples).Status is "one_row" or "grid_track";
        Frame Step(int n, double distance) => a with { Sequence=n, TimeMs=30*n,
            Grid=a.Grid with { Offset=Math.IEEERemainder(a.Grid.Offset!.Value-distance,a.Grid.Pitch!.Value) },
            Border=a.Border with {Center = a.Border.Center-distance} };
        Check(Supports(Step(1,35),Step(2,100),Step(3,140),Step(4,174)) &&
            !Supports(Step(1,35),Step(3,100),Step(4,140),Step(5,174)) &&
            !Supports(Step(1,35),Step(2,100) with {Grid=a.Grid},Step(3,140),Step(4,174)) &&
            !Supports(Step(1,35),Step(2,100),Step(3,60),Step(4,120),Step(5,174)), "continuous grid phase");
        Check(Supports(a,mid,b), "motion through real intermediate frame");
        Check(!Supports(a,b), "motion from endpoints only");
        Check(!Supports(a,mid with {Generation=2},b), "motion across generation");
        Check(!Supports(a,mid with {Sequence=3},b with {Sequence=4}), "motion across sequence gap");
        Check(!Supports(a,mid with {TimeMs=50},b), "motion across duplicate time");
        Check(!Supports(a,mid,b with {TimeMs=221}), "motion across time gap");
        Check(!Supports(a,mid,a with {Sequence=3,TimeMs=150}), "rebound");
        Check(!Supports(a,mid with {Strips=a.Strips},b with {Strips=a.Strips}), "selection moved alone");
        Check(!Supports(a,mid with {Border=a.Border},b), "border and grid moved at different times");
        Check(!Supports(a,mid with {Strips=[..mid.Strips[..4],..a.Strips[4..]]},
            b with {Strips=[..b.Strips[..4],..a.Strips[4..]]}), "one side moved alone");
        Check(!Supports(a,mid,mid with {Sequence=3,TimeMs=150}), "stalled mid-row");
        var original = GridEvidence202.MeasurePair(a,b);
        Check(original.ContentConflict && original.SupportsMotion(), "raster ambiguity");
        var track = NavigationMotion202.Assess(origin,[a,mid,b]);
        Check(track.CanConfirm(original,270,null) && track.CanConfirm(original,390,270) &&
            !track.CanConfirm(original,271,null) && !track.CanConfirm(original,391,270) &&
            !track.CanConfirm(original,270,270) && !track.CanConfirm(original,391,390),
            "release clock and stale proof");
        Check(!(original with { MeanCosts = [[20,1,18],[0,19,32],[0,1,2],[1,0,1]] }).SupportsMotion(),
            "override strong contrary evidence");
        var repeatedInk = original with { ContentRows=0,DistributedRows=0,ContentConflict=false,RegionRows=[null,null,0,0],
            MeanCosts = [[3.7,1.9,5.4],[0,1.6,3.9],[0,1.9,1.8],[0,1.5,2.7]] };
        Check(GridEvidence202.Observe(4,1,175,true,true,repeatedInk,3,9,2,9,false,3,true,track,null)
            .Candidate == NavigationCandidate202.OneRow, "synchronized grid with repeated icons");
        Check(GridEvidence202.Observe(4,1,175,true,true,repeatedInk,3,9,2,9,false,3,true,null,null)
            .Candidate == NavigationCandidate202.Conflict,"static texture and selection jump");
        Check(Track([a,b]).HasGap && Track([a,b]).Pixels==null,"sequence gap");
        Check(Track([a,mid with {Generation=2}]).HasGap,"generation");
        Check(Track([a,mid with {TimeMs=a.TimeMs}]).HasGap,"clock");
        Check(Track([a,mid with {TimeMs=a.TimeMs+121}]).HasGap,"late");
        var moved=a.Strips.Select(strip=>strip.Skip(25*5).Concat(strip.Take(25*5)).ToArray()).ToArray();
        var returned=Track([a,mid with {Strips=moved},b with {Strips=a.Strips}]);
        Check(returned.Reversed && returned.Pixels==0,"return to origin after motion");
        var stationary=Track([a,mid with {Strips=a.Strips}]);
        Check(stationary.Stationary==1 && stationary.Pixels==0,"stationary");
        var repeated=a.Patches.Select(region=>region.Select((_,i)=>region[i/4*4]).ToArray()).ToArray();
        var flat=a with {Patches=repeated};
        Check(Compare(flat,flat with {Sequence=2,TimeMs=100}).Parts.All(m=>m.Best==null),"flat tie");
        var identical=GridEvidence202.MeasurePair(flat,b with {Patches=repeated});
        Check(track.CanConfirm(identical,170,null) &&
            !NavigationMotion202.Assess(origin,[a,mid with {Strips=a.Strips},b with {Strips=a.Strips}])
                .CanConfirm(identical,170,null),"flat content needs real motion");
        var local=repeated.Select(r=>r.ToArray()).ToArray();
        for(int i=0;i<4;i++) local[0][i]=Enumerable.Repeat((byte)(255*(i%2)),441).ToArray();
        var changed=local.Select(r=>r.ToArray()).ToArray();
        (changed[0][0],changed[0][1])=(changed[0][1],changed[0][0]);
        var spoof=GridEvidence202.MeasurePair(a with {Patches=local}, b with {Patches=changed});
        Check(spoof.ContentRows==null && spoof.DistributedRows == null,"single-column false shift");
        // Same ink area, different positions. A constant panel or a single
        // animated column must not establish a physical translation.
        var digits = repeated.Select(r => r.ToArray()).ToArray();
        for (int i=0; i<32; i++)
        {
            int block = (i%4) switch { 0=>0, 1=>2, 2=>6, _=>8 };
            digits[0][i] = Enumerable.Range(0,441).Select(j =>
                (byte)((j/147)*3 + (j%21)/7 == block ? 255 : 0)).ToArray();
        }
        var slots = a with {Patches=digits};
        foreach (var rows in new[]{0,1,2})
        {
            var next = digits.Select(region => Enumerable.Range(0,32)
                .Select(i => region[i/4*4 + (i%4+rows)%4]).ToArray()).ToArray();
            var pair = GridEvidence202.MeasurePair(slots, b with {Patches=next});
            Check(pair.DistributedRows == rows && pair.MeanCosts![0].All(x=>x==0),
                "equal luminance slot shapes "+rows);
        }
        var black = new byte[17];
        try
        {
            AbsoluteDifference(black,black.AsSpan(0,15));
            throw new InvalidDataException("mismatched strips");
        }
        catch (ArgumentException) { }
        using var blank=new Bitmap(1248,716);
        var unknown=Measure(blank,geo,9,new(),1,0,0);
        Check(unknown.Grid.Pitch==null && unknown.Border.Center==null,"blank");
        using(var pen=Graphics.FromImage(blank))
        {
            foreach(var row in new[]{2,3})
            {
                var c=geo.Center(row,9);
                pen.FillRectangle(Brushes.Yellow,c.X-60,c.Y-62,4,126);
                pen.FillRectangle(Brushes.Yellow,c.X+58,c.Y-62,4,126);
            }
        }
        Check(Measure(blank,geo,9,new(),1,0,0).Border.Center==null,"multiple peaks");
        using(var pen=Graphics.FromImage(blank))
        {
            pen.Clear(Color.Black);
            for(int c=1;c<=8;c++)
            {
                var pt=geo.Center(1,c);
                pen.FillRectangle(Brushes.Orange,pt.X-55,pt.Y+51,110,11);
            }
            var focus=geo.Center(2,9);
            pen.FillRectangle(Brushes.Yellow,focus.X-60,focus.Y-62,4,126);
        }
        var incomplete=Measure(blank,geo,9,new(),1,0,0);
        Check(incomplete.Grid.Pitch==null && incomplete.Border.Center==null,"single row and one-sided edge");
        Console.WriteLine("PASS C2 synthetic and cropped-frame controls");
    }
}
#endif
