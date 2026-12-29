using Apfs.Core;
using Apfs.Mount;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabCycleLongevityTests(string root)
    {
        int before=count;
        string project=Environment.CurrentDirectory,artifacts=Path.Combine(project,"artifacts");
        Require((root=="artifacts" || root==artifacts) && typeof(Suite).Assembly.Location.StartsWith(
            Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),
            "local test assembly only");
        using var pin=new InputPath(artifacts);
        string scratch=Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName;
        using var scratchPin=new InputPath(scratch);
        CycleCases.Longevity(Path.Combine(scratch,"fresh-apfs-"+Guid.NewGuid().ToString("N")));
        Console.WriteLine($"PASS  {count-before} long-session checkpoint checks");
    }

    static partial class CycleCases
    {
        internal static void Longevity(string folder)
        {
            Require(LabCycle.NextGeneration(int.MaxValue-1,true)==int.MaxValue,"last representable generation");
            Reject<InvalidDataException>(()=>LabCycle.NextGeneration(int.MaxValue,true),"no signed XID wrap");
            Reject<InvalidDataException>(()=>LabCycle.NextGeneration(0,true),"no XID zero");
            Reject<InvalidDataException>(()=>LabCycle.StartContinuous(LabCycleOrigin.Fixture(64),[]),"same geometries");
            var lastTime=LabCycle.StartContinuous(LabCycleOrigin.Fixture(4),[],long.MaxValue-2);
            Reject<InvalidDataException>(()=>lastTime.Next([]),"unrepresentable next timestamp");

            // The old entry point still ends at 64. These digests predate
            // the bounded history and use the same variable-length bodies.
            var capped=LabCycle.Start(4,LongRows(4,2));
            for(int xid=3;xid<=64;xid++)capped=capped.Next(LongRows(4,xid));
            Reject<InvalidDataException>(()=>capped.Next(LongRows(4,65)),"default cap preserved");
            Require(capped.FinalSha256==LongDigest64,"unchanged short session");
            LongRun(16,80,null);
            if(!CreateCycleDirectory(folder,0))throw new IOException("Cannot create a new cycle test directory.");
            using var pin=new InputPath(folder);
            Console.WriteLine("FRESH  "+Path.GetFileName(folder));
            LongRun(4,5+2*Period,folder);
        }

        const string LongDigest64="2A14C6CB08957379811E9F62082EF864094FEC237E26BA8FADF674FEBD0497CC";
        const int Period=624; // LCM of 4 descriptors, 13 data groups, 16 IP slots and 3 CIB pairs
        static LabCycleRevision[] LongRows(int mib,int xid)=>Sized(xid,(mib==4?10:55)+(xid*13+xid/7*5)%17);

        // Read positions from the NX, checkpoint map and spaceman rather
        // than deriving them from a generation number.
        static (int Map,int Data,int Slot,int Cib) Rings(byte[] image)
        {
            int map=checked((int)U64(image,112)+I32(image,136));
            int data=checked((int)U64(image,map*B+72));
            int sp=checked((int)U64(image,map*B+112)*B);
            int slot=checked((int)U64(image,sp+168)+U16(image,sp+I32(image,sp+328)));
            int cib=checked((int)U64(image,sp+I32(image,sp+80)));
            return (map,data,slot,cib);
        }

        static void LongRun(int mib,int last,string? folder)
        {
            var rows=new LabCycleRevision[last][];
            rows[0]=[];
            var positions=new HashSet<(int,int,int,int)>();
            IReadOnlyList<LabCycleBatch>? early=null;
            (int,int,int,int) ringsAtFive=default;
            var seen=new bool[mib*256];
            int reused=0;
            LabCycle? plan=null;
            byte[]? previous=null;
            for(int xid=2;xid<=last;xid++)
            {
                var entries=rows[xid-1]=LongRows(mib,xid);
                if(xid>4)rows[xid-4]=[]; // release bodies beyond the visible window
                plan=plan==null?LabCycle.StartContinuous(LabCycleOrigin.Fixture(mib),entries):plan.Next(entries);
                previous??=plan.Snapshot(LabCycleStage.Blank);
                Require(plan.Generation==xid && plan.RetainedFrameCount==Math.Min(6,xid) &&
                    plan.NextObjectId==26 && plan.Modified==TimeAt(xid),"bounded history and advancing clocks");
                var image=plan.Snapshot(LabCycleStage.Clean);
                Observe(image,rows,xid); // all selectable trees, stable IDs, dates, extents and bytes
                var (start,end)=CurrentRun(image);
                Require(!SourceClaims(previous).AsSpan(start,end-start).Contains(true) &&
                    Protected(previous).All(n=>previous.AsSpan(n*B,B).SequenceEqual(image.AsSpan(n*B,B))),
                    "no overlap with deferred or retained allocations");
                if(seen.AsSpan(start,end-start).Contains(true))reused++;
                seen.AsSpan(start,end-start).Fill(true);
                int length=entries[1].Data!.Length;
                Require(!image.AsSpan(start*B+length,(B-length%B)%B).ContainsAnyExcept((byte)0),"clean last page");
                Require(positions.Add(Rings(image))==(xid<2+Period),"joint ring period");
                if(mib==4 && xid is 2 or 18 or 64)
                    Require(plan.FinalSha256==(xid switch
                    {
                        2=>"99835D28040CFCF65670BDF1C504C5FC07FE43EB736E1B5FBAE2FFA4BDB41CEE",
                        18=>"FCBE04CCA6DAA41E683A8DFAEAE4AE1498B3C6FBA7D3D1FE4E705A65C9A1D6DF",
                        _=>LongDigest64
                    }),"opt-in does not alter the original short-session bytes");
                if(xid==5){early=plan.Plan();ringsAtFive=Rings(image);}
                if(xid==65 || xid>5 && (xid-5)%Period==0)
                {
                    Require(ReplayPlan(plan,previous).AsSpan().SequenceEqual(image),"ordered post-cap publication");
                    var batches=plan.Plan();
                    var cut=plan.Recover(previous,batches,plan.Snapshot(LabCycleStage.Map),
                        plan.PreviousSha256,plan.FinalSha256);
                    Require(cut.State==LabRecoveryState.BetweenBatches && cut.Next==LabCycleStage.Checkpoint &&
                        cut.Rollback.AsSpan().SequenceEqual(previous) && cut.Forward.AsSpan().SequenceEqual(image),
                        "oldest deferred claims survive both recovery directions");
                    if(xid>Period)
                    {
                        var stale=early!.Select(b=>b with{Generation=xid}).ToArray();
                        Require(Rings(image)==ringsAtFive && positions.Count==Period,"same physical slots, new XID");
                        Reject<InvalidDataException>(()=>plan.VerifyPlan(previous,stale),"relabelled prior lap");
                        NoRun(plan,1024-16-91);
                        Evidence(folder!,$"long-{xid}.apfs",image,entries);
                    }
                }
                previous=image;
            }
            Require(reused>=(mib==4?1000:5),"actual main block reuse");
            Console.WriteLine($"CYCLE  {mib} MiB XID {last}, {positions.Count} ring combinations, {reused} reused runs");
        }
    }
}
