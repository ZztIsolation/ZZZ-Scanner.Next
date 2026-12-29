using System.Diagnostics;
using static ZZZScannerNext.Scanning.NavigationVision202;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ZZZScannerNext.Scanning;

// C2 produces observations only. No controller, input API, scrollbar, expected movement or labels.
internal static class NavigationVision202
{
    internal sealed record Layout(double? Pitch, double? Offset, double? Residual, int Columns,
        double[] Centers, double? LabelPitch, double? BodyPitch, double? BandPitch, double[] ColumnX, double DesignPitch);
    internal sealed record Anchor(int Column, double? Center, double Peak, double Second, int Width,
        double Left, double Right, string Status);
    internal sealed record Motion(double? Pixels, double? Net, bool Reversed, bool HasGap,
        int ValidSteps, int Stationary, int Ambiguous);
    internal sealed record Match(double[] Costs, int Comparable, int Distinct, int? Best, double Margin);
    internal sealed record Frame(Layout Grid, Anchor Border, int? FixedRow, int FixedScore, double CostMs,
        byte[][][] Patches, byte[][] Strips, long Sequence, int Generation, long TimeMs, string Backend = "");
    internal sealed record Comparison(Match[] Parts, Match Combined, double CostMs);

    // Live raw frames stay borrowed only for synchronous extraction. The
    // returned Frame owns its small patches and never references the capture.
    private readonly ref struct Pixels
    {
        public readonly int Width, Height, Stride;
        private readonly ReadOnlySpan<byte> data;
        public Pixels(BgraCapturedFrame frame)
        {
            Width = frame.Width;
            Height = frame.Height;
            Stride = frame.Stride;
            data = frame.RawBytes;
        }
        public Pixels(Bitmap image)
        {
            Width=image.Width;
            Height=image.Height;
            Stride=checked(Width*4);
            var buffer=new byte[checked(Stride*Height)];
            var bits=image.LockBits(new Rectangle(Point.Empty,image.Size),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
            try
            {
                for(int y=0;y<Height;y++)
                    Marshal.Copy(bits.Scan0+y*bits.Stride,buffer,y*Stride,Stride);
            }
            finally {image.UnlockBits(bits);}
            data=buffer;
        }
        public byte Gray(int x,int y)
        {
            var i=Stride*y+4*x;
            return (byte)((data[i]+data[i+1]+data[i+2])/3);
        }
        public bool IsBand(int x,int y)
        {
            int i=Stride*y+4*x, b=data[i],g=data[i+1],r=data[i+2];
            int mx=Math.Max(r,Math.Max(g,b));
            return mx>=130 && mx-Math.Min(r,Math.Min(g,b))>=80;
        }
        public bool Border(int x,int y,SelectionAnchorPolicy policy)
        {
            var i=Stride*y+4*x;
            int b=data[i],g=data[i+1],r=data[i+2];
            var max=Math.Max(r,Math.Max(g,b));
            var min=Math.Min(r,Math.Min(g,b));
            if(max==0 || max<255*policy.MinimumValue || max-min<max*policy.MinimumSaturation) return false;
            var hue=Color.FromArgb(r,g,b).GetHue();
            return hue>=policy.HueMinDegrees && hue<=policy.HueMaxDegrees;
        }
    }

    private static int Round(double v)=>(int)Math.Round(v);
    private static double Median(IEnumerable<double> values)
    {
        var a=values.Order().ToArray();
        return (a[(a.Length-1)/2]+a[a.Length/2])/2;
    }

    // Two vertical landmarks: broad card interiors and short white level captions.
    // Sparse, clipped or nonperiodic regions are not a fitted layout.
    private static Layout MeasureGrid(Pixels p,SelectionAnchorGeometry g,int exclude)
    {
        var bands=new List<(double Y,int Col)>();
        var bodies=new List<(double Y,int Col)>();
        var captions=new List<(double Y,int Col)>();
        var xs=new List<double>();
        double s=g.ScaleY;
        for(int c=1;c<=g.Columns;c++)
        {
            if(c==exclude)continue;
            int cx=g.Center(1,c).X, radius=Round(30*g.ScaleX);
            if(cx-radius<0 || cx+radius>=p.Width)continue;
            var bar=new bool[p.Height];
            var bright=new bool[p.Height];
            var white=new bool[p.Height];
            for(int y=0;y<p.Height;y++)
            {
                int n=0,w=0,saturated=0;
                for(int x=cx-radius;x<=cx+radius;x+=2)
                {
                    byte v=p.Gray(x,y);
                    if(p.IsBand(x,y))saturated++;
                    if(v>68)n++;
                    if(v>175)w++;
                }
                bar[y]=saturated>.90*(radius+1);
                bright[y]=n>0.55*(radius+1);
                white[y]=w>0.10*(radius+1);
            }
            void AddRuns(bool[] mask,double min,double max,double offset,List<(double,int)> target)
            {
                int start=-1,last=-1;
                for(int y=0;y<=mask.Length;y++)
                {
                    if(y<mask.Length && mask[y])
                    {
                        if(start<0)start=y;
                        last=y;
                    }
                    if(start<0 || (y<mask.Length && y-last<=2))continue;
                    int span=last-start+1;
                    if(start>0 && last<mask.Length-1 && span>=min*s && span<=max*s)
                        target.Add(((start+last)*.5-offset*s,c));
                    start=-1;
                }
            }
            AddRuns(bar,7,19,56,bands);
            AddRuns(bright,49,90,3,bodies);
            AddRuns(white,10,22,88,captions);
            // Estimate column centers from both outer edges of the bright rarity bar.
            var centers=new List<double>();
            foreach(var (y,col) in bands.Where(v=>v.Col==c))
            {
                int yy=Round(y+56*s);
                if(yy<0||yy>=p.Height||p.Gray(cx,yy)<80)continue;
                int l=cx,r=cx;
                while(l>0 && p.Gray(l-1,yy)>=80)l--;
                while(r<p.Width-1 && p.Gray(r+1,yy)>=80)r++;
                if(r-l>75*s && r-l<134*s)centers.Add((l+r)*.5);
            }
            xs.Add(centers.Count>0?Median(centers):-1);
        }
        double[] Cluster(List<(double Y,int Col)> points)
        {
            var ordered=points.OrderBy(t=>t.Y).ToArray();
            var rows=new List<double>();
            for(int i=0;i<ordered.Length;)
            {
                int j=i+1;
                while(j<ordered.Length && ordered[j].Y-ordered[i].Y<12*s)j++;
                var group=ordered[i..j];
                if(group.Select(t=>t.Col).Distinct().Count()>=3)rows.Add(Median(group.Select(t=>t.Y)));
                i=j;
            }
            return rows.ToArray();
        }
        double? Fit(double[] centers)
        {
            if(centers.Length<2 || centers.Length>g.Rows)return null;
            double value=Median(centers.Zip(centers.Skip(1),(a,b)=>b-a));
            return Math.Abs(value/g.Step.Y-1)<=.1 &&
                centers.Zip(centers.Skip(1),(a,b)=>Math.Abs(b-a-value)).Max()<=6*s ? value:null;
        }
        var rows=Cluster(bands);
        var bodyPitch=Fit(Cluster(bodies));
        var bandPitch=Fit(rows);
        var labels=Fit(Cluster(captions));
        if(bandPitch is null)
            rows=labels.HasValue?Cluster(captions):Cluster(bodies);
        double? pitch=Fit(rows);
        if(labels.HasValue && Math.Abs(labels.Value-(pitch??labels.Value))>6*s)pitch=null;
        double? phase=null,residual=null;
        if(pitch is double step)
        {
            var phases=rows.Select(y=>Math.IEEERemainder(y-g.FirstCenter.Y,step)).ToArray();
            phase=Median(phases);
            residual=phases.Max(v=>Math.Abs(Math.IEEERemainder(v-phase.Value,step)));
        }
        return new(pitch,phase,residual,xs.Count(x=>x>=0),rows,labels,bodyPitch,bandPitch,xs.ToArray(),g.Step.Y);
    }

    private static Anchor MeasureAnchor(Pixels p,SelectionAnchorGeometry g,int column,SelectionAnchorPolicy policy)
    {
        int h=Round(126*g.ScaleY), cx=g.Center(1,column).X;
        var edges=new int[2][];
        for(int side=0;side<2;side++)
        {
            int sign=side==0?-1:1;
            int a=Round(cx+sign*policy.EdgeBandInner*g.ScaleX),b=Round(cx+sign*policy.EdgeBandOuter*g.ScaleX);
            int left=Math.Max(0,Math.Min(a,b)),right=Math.Min(p.Width-1,Math.Max(a,b));
            var integral=edges[side]=new int[p.Height+1];
            for(int y=0;y<p.Height;y++)
            {
                integral[y+1]=integral[y];
                for(int x=left;x<=right;x++)
                    if(p.Border(x,y,policy)){integral[y+1]++;break;}
            }
        }
        int Hits(int side,int i)=>edges[side][i+h]-edges[side][i];
        int[] scores=Enumerable.Range(0,p.Height-h+1).Select(i=>Hits(0,i)+Hits(1,i)).ToArray();
        int best=scores.Max(), first=Array.IndexOf(scores,best), last=Array.LastIndexOf(scores,best);
        int at=(first+last)/2;
        double second=scores.Where((v,i)=>Math.Abs(i-first)>h*.6).DefaultIfEmpty().Max()/(2d*h);
        double l=Hits(0,at)/(double)h,r=Hits(1,at)/(double)h,peak=best/(2d*h);
        string status=peak<.65?"weak":second>=peak-.12?"multiple":last-first>h*.22?"broad":
            Math.Min(l,r)<.6?"occluded":"unique";
        return new(column,status=="unique"?(first+last+h-1)/2d:null,peak,second,last-first,l,r,status);
    }

    // Nuisance offsets are in design pixels. Order: slot number, portrait, lock, art.
    private static readonly (int X,int Y)[] Landmarks=[(-43,-35),(44,-40),(40,28),(0,0)];
    internal static Frame Measure(Bitmap image,SelectionAnchorGeometry g,int column,SelectionAnchorPolicy policy,
        long sequence,int generation,long timeMs, bool motionOnly = false)
        => Measure(new Pixels(image), g, column, policy, sequence, generation, timeMs, motionOnly,
            motionOnly ? null : SelectionAnchorDetector.FindUnique(image,g,policy,column));

    internal static Frame Measure(CapturedFrame image,SelectionAnchorGeometry g,int column,SelectionAnchorPolicy policy,
        long sequence,int generation,long timeMs, bool motionOnly, SelectionAnchorObservation? selected)
    {
        if (image is BgraCapturedFrame raw)
            return Measure(new Pixels(raw),g,column,policy,sequence,generation,timeMs,motionOnly,selected);
        if (image is BitmapCapturedFrame bitmap)
            return Measure(new Pixels(bitmap.BorrowBitmap),g,column,policy,sequence,generation,timeMs,motionOnly,selected);
        using var copy = image.ToBitmap();
        return Measure(new Pixels(copy),g,column,policy,sequence,generation,timeMs,motionOnly,selected);
    }

    private static Frame Measure(Pixels p,SelectionAnchorGeometry g,int column,SelectionAnchorPolicy policy,
        long sequence,int generation,long timeMs, bool motionOnly, SelectionAnchorObservation? old)
    {
        if(g.Rows!=4 || g.Columns!=9 || column<1 || column>9 || g.ScaleY is <.45 or >5
            || Math.Abs(g.ScaleY-g.ScaleX)>.015 || p.Height<g.Step.Y*3 || p.Width<g.Step.X*8
            || sequence<=0 || generation<0 || timeMs<0)throw new InvalidDataException("invalid frame geometry or identity");
        var start=Stopwatch.GetTimestamp();
        var layout=MeasureGrid(p,g,column);
        var anchor=MeasureAnchor(p,g,column,policy);
        double cost=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var strips=new List<byte[]>();
        var blocks=Landmarks.Select(_=>new List<byte[]>()).ToArray();
        for(int c=1;c<=9;c++)
        {
            if(c==column)continue;
            int cx=g.Center(1,c).X;
            if(cx-48*g.ScaleX<0 || cx+48*g.ScaleX>=p.Width) throw new InvalidDataException("column crop");
            // Per-column horizontal intensity profile, independent of the selection.
            var strip=new byte[p.Height*5];
            for(int y=0;y<p.Height;y++)
            {
                for(int k=0;k<5;k++)
                    strip[y*5+k]=p.Gray(Round(g.FirstCenter.X+(c-1)*g.Step.X+(-48+3*k)*g.ScaleX),y);
            }
            strips.Add(strip);
            if(motionOnly)continue;
            for(int row=0;row<4;row++)
            for(int k=0;k<Landmarks.Length;k++)
            {
                int x=Round(g.FirstCenter.X+(c-1)*g.Step.X+Landmarks[k].X*g.ScaleX);
                int y=Round(g.FirstCenter.Y+row*g.Step.Y+Landmarks[k].Y*g.ScaleY);
                int radius=Round(10*g.ScaleY);
                if(x-radius<0 || x+radius>=p.Width || y-radius<0 || y+radius>=p.Height)
                {blocks[k].Add([]);continue;}
                var patch=new byte[(2*radius+1)*(2*radius+1)];
                int at=0;
                for(int j=y-radius;j<=y+radius;j++)
                for(int i=x-radius;i<=x+radius;i++)patch[at++]=p.Gray(i,j);
                blocks[k].Add(patch);
            }
        }
        return new(layout,anchor,old?.Row,old?.BestScore ?? 0,cost,blocks.Select(b=>b.ToArray()).ToArray(),
            strips.ToArray(),sequence,generation,timeMs);
    }

    private static double Distance(byte[] from,byte[] to)
    {
        if(from.Length!=to.Length || from.Length==0)return double.PositiveInfinity;
        int n=(int)Math.Sqrt(from.Length),best=int.MaxValue;
        for(int dy=-2;dy<=2;dy++)
        for(int dx=-2;dx<=2;dx++)
        {
            int sum=0;
            for(int y=2;y<n-2;y++)
            for(int x=2;x<n-2;x++)
                sum+=Math.Abs(from[(y+dy)*n+x+dx]-to[y*n+x]);
            best=Math.Min(best,sum);
        }
        return best/(double)((n-4)*(n-4));
    }

    private static Match CompareRegion(byte[][] a,byte[][] b)
    {
        double[] sums=new double[3];
        int count=0,distinct=0;
        Span<int> supportingColumns=stackalloc int[3];
        supportingColumns.Clear();
        Span<double> scores=stackalloc double[3];
        for(int col=0;col<8;col++)
        for(int row=0;row<2;row++)
        {
            int slot=col*4+row;
            for(int k=0;k<3;k++)scores[k]=Distance(a[slot+k],b[slot]);
            if(!double.IsFinite(scores[0]+scores[1]+scores[2]))continue;
            for(int k=0;k<3;k++)
                if(scores[k]+2<Math.Min(scores[(k+1)%3],scores[(k+2)%3]))
                    supportingColumns[k]|=1<<col;
            if(Math.Max(Distance(a[slot],a[slot+1]),Distance(a[slot+1],a[slot+2]))>=8)distinct++;
            for(int k=0;k<3;k++)sums[k]+=scores[k];
            count++;
        }
        if(count==0)return new([],0,0,null,0);
        for(int k=0;k<3;k++)sums[k]/=count;
        var rank=sums.Order().ToArray();
        double gap=rank[1]-rank[0];
        int best=Array.IndexOf(sums,rank[0]);
        // Two changing cells of the same column are still a single local change.
        bool distributed=System.Numerics.BitOperations.PopCount((uint)supportingColumns[best])>=2;
        return new(sums,count,distinct,count>=8 && distinct>=2 && distributed && gap>2 && rank[0]<32
            ? best:null,gap);
    }

    internal static Comparison Compare(Frame before,Frame after)
    {
        if(before.Generation!=after.Generation || before.Backend!=after.Backend || before.Sequence>=after.Sequence ||
           before.TimeMs>=after.TimeMs || before.Border.Column!=after.Border.Column ||
           before.Grid.DesignPitch!=after.Grid.DesignPitch)throw new InvalidDataException("incompatible pair");
        long start=Stopwatch.GetTimestamp();
        var parts=before.Patches.Zip(after.Patches,CompareRegion).ToArray();
        var informative=parts.Where(p=>p.Best.HasValue).ToArray();
        Match combined = new([],0,0,null,0);
        if (informative.Length > 0)
        {
            var unique=informative.Select(p=>p.Best).Distinct().ToArray();
            combined = new(Enumerable.Range(0,3).Select(k=>informative.Average(p=>p.Costs[k])).ToArray(),
                informative.Sum(p=>p.Comparable),informative.Sum(p=>p.Distinct),unique.Length==1?unique[0]:null,
                informative.Min(p=>p.Margin));
        }
        return new(parts,combined,Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    // Match the same five samples on every other scanline for each candidate
    // displacement. Pack the two parities once instead of striding for every offset.
    private static byte[] PackRows(byte[] strip)
    {
        var packed = new byte[strip.Length];
        int dest = 0;
        for (int parity = 0; parity < 2; parity++)
        for (int i = parity * 5; i < strip.Length; i += 10, dest += 5)
            strip.AsSpan(i, 5).CopyTo(packed.AsSpan(dest));
        return packed;
    }

    internal static int AbsoluteDifference(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length) throw new ArgumentException("unequal sample lengths");
        int i = 0, sum = 0;
        if (Sse2.IsSupported)
        {
            var totals = Vector128<ulong>.Zero;
            for (; i <= a.Length - 16; i += 16)
            {
                var left = Vector128.Create(a[i..]);
                var right = Vector128.Create(b[i..]);
                totals = Sse2.Add(totals, Sse2.SumAbsoluteDifferences(left, right).AsUInt64());
            }
            sum = (int)(totals.GetElement(0) + totals.GetElement(1));
        }
        for (; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return sum;
    }

    // Track small steps, never bridge a temporal hole by assuming the requested direction.
    internal static Motion Track(IReadOnlyList<Frame> frames, Action<int, double>? onStep = null)
    {
        double total=0;
        int direction=0,stationary=0,valid=0,ambiguous=0;
        bool reverse=false,gap=false;
        for(int i=1;i<frames.Count;i++)
        {
            var a=frames[i-1];var b=frames[i];
            if(b.Generation!=a.Generation || b.Backend!=a.Backend || b.Sequence-a.Sequence!=1 || b.TimeMs<=a.TimeMs
                || b.TimeMs-a.TimeMs>NavigationMotion202.MaxGapMs || b.Border.Column!=a.Border.Column
                || a.Strips[0].Length!=b.Strips[0].Length || a.Grid.DesignPitch!=b.Grid.DesignPitch)
            {gap=true;continue;}
            double pitch=a.Grid.Pitch??b.Grid.Pitch??a.Grid.DesignPitch;
            int range=Round(.77*pitch);
            var joint=new double[2*range+1];
            for(int c=0;c<a.Strips.Length;c++)
            {
                var u=PackRows(a.Strips[c]);var v=PackRows(b.Strips[c]);
                int height = u.Length / 5;
                int Start(int y) => 5 * ((y & 1) * ((height + 1) / 2) + y / 2);
                for(int d=-range;d<=range;d++)
                {
                    int n = 5 * ((height - Math.Abs(d) + 1) / 2);
                    int sum = AbsoluteDifference(u.AsSpan(Start(Math.Max(0,d)), n),
                        v.AsSpan(Start(Math.Max(0,-d)), n));
                    joint[d+range]+=sum/(double)n/a.Strips.Length;
                }
            }
            var min=joint.Min();
            int at=Array.IndexOf(joint,min);
            if(min>28 || joint.Where((_,k)=>Math.Abs(k-at)>pitch*.12).Any(t=>t<=min+1))
            {ambiguous++;continue;}
            double step=at-range;
            valid++;
            total+=step;
            onStep?.Invoke(i,total);
            if(Math.Abs(step)<=pitch*.02){stationary++;continue;}
            if(direction!=0 && Math.Sign(step)!=direction)reverse=true;
            direction=Math.Sign(step);
        }
        double? net=frames.Count>1 && !gap ? frames[0].Border.Center-frames[^1].Border.Center : null;
        return new(gap || ambiguous>0 || valid==0?null:total,net,reverse,gap,valid,stationary,ambiguous);
    }
}

internal sealed record GridEvidence202(double? Pitch, double? Offset, double? Residual,
    double? BorderShift, int? ContentRows, bool ContentConflict, double[] Costs, int?[]? RegionRows = null,
    double[][]? MeanCosts = null, int? DistributedRows = null)
{
    // Before spending a second detent, check that the two overlapping rows
    // can distinguish all possible outcomes even if the animation is missed.
    // Reserve the matching tolerance on both sides of every comparison.
    internal static bool CanSeparateSteps(Frame origin)
    {
        Span<int> columns = stackalloc int[3];
        columns.Clear();
        foreach (var region in origin.Patches)
        for (int col = 0; col < 8; col++)
        for (int row = 0; row < 2; row++)
        {
            int index = 4 * col + row;
            for (int k = 0; k < 3; k++)
            {
                var left = region[index+k];
                var right = region[index+(k+1)%3];
                if (left.Length != 0 && right.Length != 0 && Math.Abs(Mean(left)-Mean(right)) >= 16)
                    columns[k] |= 1 << col;
            }
        }
        foreach (int mask in columns)
            if (System.Numerics.BitOperations.PopCount((uint)mask) < 2) return false;
        return true;
    }

    private static double Mean(byte[] patch)
    {
        int sum = 0;
        foreach (byte value in patch) sum += value;
        return (double)sum / patch.Length;
    }
    internal static bool Aligned(Frame frame) =>
        frame.Border.Center is double center && frame.Grid.Pitch is double pitch && pitch > 0 &&
        frame.Grid.Offset is double phase && frame.Grid.Residual is double residual &&
        double.IsFinite(center + phase + residual + pitch) &&
        Math.Abs(phase) <= pitch * .04 && residual <= pitch * .04;

    internal static GridEvidence202 MeasurePair(Frame before, Frame after) => MeasurePair(before, after, out _);

    internal static GridEvidence202 MeasurePair(Frame before, Frame after, out Comparison comparison)
    {
        comparison = Compare(before, after);
        var grid = after.Grid;
        bool alignedStart = Aligned(before);
        // Compare candidate rows against each alternative independently. The columns
        // that distinguish no movement from one row need not distinguish one from two.
        var means = new double[comparison.Parts.Length][];
        int[,] alternatives = new int[3,3];
        for (int i=0; i<means.Length; i++)
            means[i] = MeanDistances(before.Patches[i], after.Patches[i], alternatives);
        int? overlap = null;
        for (int k = 0; k < 3; k++)
        {
            if (!comparison.Parts.Any(p => p.Best == k) || means.Any(c => c.Length != 3 || c[k] >= 8)) continue;
            bool separated = true;
            for (int other = 0; other < 3; other++)
                if (k != other && System.Numerics.BitOperations.PopCount((uint)alternatives[k,other]) < 2)
                    separated = false;
            if (!separated) continue;
            if (overlap.HasValue) { overlap = null; break; }
            overlap = k;
        }
        return new(alignedStart ? grid.Pitch : null, grid.Offset, grid.Residual,
            before.Border.Center - after.Border.Center, comparison.Combined.Best,
            comparison.Combined.Best is null && comparison.Parts.Any(p => p.Best.HasValue),
            comparison.Combined.Costs, comparison.Parts.Select(p => p.Best).ToArray(),
            means, overlap);
    }
    // A repeated icon can be a better pixel match at its original raster phase.
    // Check whether its mean brightness can actually separate the hypotheses.
    private static double[] MeanDistances(byte[][] before, byte[][] after, int[,] alternatives)
    {
        var sums = new double[3];
        int count = 0;
        Span<double> costs = stackalloc double[3];
        Span<double> shapes = stackalloc double[3];
        for (int col = 0; col < 8; col++)
        for (int row = 0; row < 2; row++)
        {
            int i = 4 * col + row;
            if (after[i].Length == 0 || before[i].Length == 0 || before[i+1].Length == 0 ||
                before[i+2].Length == 0) continue;
            var value = Mean(after[i]);
            for (int k = 0; k < 3; k++) sums[k] += costs[k] = Math.Abs(Mean(before[i+k]) - value);
            // Equal amounts of bright ink can form different slot digits. Compare
            // their spatial distribution without rewarding an exact raster phase.
            for (int k = 0; k < 3; k++) shapes[k] = BlockDistance(before[i+k], after[i]);
            for (int k = 0; k < 3; k++)
            for (int other = 0; other < 3; other++)
                if (costs[k] < 8 && (costs[other] - costs[k] >= 8 ||
                    shapes[k] < 8 && shapes[other] - shapes[k] >= 8))
                    alternatives[k,other] |= 1 << col;
            count++;
        }
        return count >= 8 ? sums.Select(x => x / count).ToArray() : [];

        static double BlockDistance(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return double.PositiveInfinity;
            int side = (int)Math.Sqrt(a.Length), total = 0;
            for (int y = 0; y < 3; y++)
            for (int x = 0; x < 3; x++)
            {
                int delta = 0;
                for (int j = side*y/3; j < side*(y+1)/3; j++)
                for (int k = side*x/3; k < side*(x+1)/3; k++)
                    delta += a[j*side+k] - b[j*side+k];
                total += Math.Abs(delta);
            }
            return (double)total / a.Length;
        }
    }

    // No vote counting. A distinct opposing region vetoes motion recovery.
    internal bool SupportsMotion()
    {
        if (RegionRows is not { Length: 4 } || MeanCosts?.Length != 4) return false;
        bool supported = false, indistinguishable = true;
        for (int i = 0; i < RegionRows.Length; i++)
        {
            var costs = MeanCosts[i];
            if (costs.Length != 3 || costs.Any(n => !double.IsFinite(n) || n < 0)) return false;
            double alternative = Math.Min(costs[0], costs[2]);
            if (costs[1] - alternative >= 8) return false;
            if (RegionRows[i] == 1 && alternative - costs[1] >= 8) supported = true;
            indistinguishable &= costs.Max() < 8;
        }
        return supported || indistinguishable;
    }

    internal static NavigationObservation202 Observe(long sequence, int generation, long ms, bool fresh,
        bool stable, GridEvidence202? vision, int baselineRow, int baselineColumn, int? row, int? column,
        bool allowTwo, int? pendingOffset, bool moved, NavigationMotion202? motion, long? prior)
    {
        NavigationObservation202 Input(NavigationCandidate202 candidate, string reason, int pixels = 0) =>
            new(sequence, generation, ms, candidate,
                fresh, stable, true, true, pixels, Reason: reason);
        if (!fresh || vision is not { Pitch: double pitch, Offset: double offset,
            Residual: double residual, BorderShift: double shift } v || row is null)
            return Input(NavigationCandidate202.Unknown, "missing_measurement");
        int rows = baselineRow - row.Value;
        if (column != baselineColumn || rows is < 0 or > 2 || rows == 2 && !allowTwo ||
            rows > 0 && (pendingOffset is null || pendingOffset <= rows))
            return Input(NavigationCandidate202.Conflict, "anchor_or_coverage_conflict");
        if (pitch <= 0 || !double.IsFinite(pitch + residual + offset + shift) ||
            !stable || Math.Abs(offset) > .04 * pitch || residual > .04 * pitch ||
            Math.Abs(shift / pitch - rows) > .08)
            return Input(NavigationCandidate202.Partial, "await_alignment");
        if (motion?.Status == "reversed" || motion?.Track?.Pixels < -pitch * NavigationMotion202.RowTolerance)
            return Input(NavigationCandidate202.Rebound, "trajectory_reversed");
        if (motion?.Status is "one_row" or "grid_track" && rows != 1)
            return Input(NavigationCandidate202.Conflict, "trajectory_disagrees");
        if (v.ContentConflict || v.ContentRows is null || v.ContentRows != rows)
        {
            if (rows == 1 && motion?.CanConfirm(v, ms, prior) == true)
                return Input(NavigationCandidate202.OneRow, "motion_cross_check", (int)Math.Round(shift));
            if (rows > 0 && v.ContentRows == null && v.DistributedRows == rows)
                return Input(rows == 1 ? NavigationCandidate202.OneRow : NavigationCandidate202.TwoRows,
                    "distributed_overlap", (int)Math.Round(shift));
            return v.ContentRows.HasValue
                ? Input(NavigationCandidate202.Conflict, "content_disagrees")
                : Input(NavigationCandidate202.Unknown, "content_not_unique");
        }
        if (rows == 0 && moved) return Input(NavigationCandidate202.Rebound, "returned_to_origin");
        return Input(rows switch
        {
            0 => NavigationCandidate202.NoMove,
            1 => NavigationCandidate202.OneRow,
            _ => NavigationCandidate202.TwoRows
        }, "measured", (int)Math.Round(shift));
    }
}
