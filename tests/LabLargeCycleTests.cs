using Apfs.Core;
using Apfs.Mount;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabLargeCycleTests(string root)
    {
        int before=count;
        string project=Environment.CurrentDirectory,artifacts=Path.Combine(project,"artifacts");
        Require((root=="artifacts" || root==artifacts) && typeof(Suite).Assembly.Location.StartsWith(
            Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),
            "local test assembly only");
        using var pin=new InputPath(artifacts);
        string scratch=Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName;
        using var scratchPin=new InputPath(scratch);
        CycleCases.LargeCycles(Path.Combine(scratch,"fresh-apfs-"+Guid.NewGuid().ToString("N")));
        Console.WriteLine($"PASS  {count-before} large single-chunk checkpoint checks");
    }

    static partial class CycleCases
    {
        static LabCycleOrigin LargeOrigin(int mib)=>LabCycleOrigin.ForLarge(mib,
            new("ef818a74-9bb6-4fab-836a-8882776986dd"),new("54062864-1c98-45d9-af0f-fc3c780d0816"),
            $"大卷 {mib}",TimeAt(1));

        internal static void LargeCycles(string folder)
        {
            foreach(int invalid in new[]{0,4,16,32,63,65,127,129,256,int.MaxValue})
                Reject<InvalidDataException>(()=>LargeOrigin(invalid),"explicit large-profile boundary");
            foreach(int mib in new[]{64,128})
            {
                var ordinary=LabCycleOrigin.Fixture(mib);
                var enabled=LargeOrigin(mib);
                Reject<InvalidDataException>(()=>LabCycle.BlankSha256(mib),"legacy blank restriction");
                Reject<InvalidDataException>(()=>LabCycle.Start(mib,[]),"legacy size restriction");
                Reject<InvalidDataException>(()=>LabCycle.StartContinuous(ordinary,[]),"continuous alone does not opt in");
                Reject<InvalidDataException>(()=>new LabCycle(ordinary,[new(2,"a",[])]),"legacy positional entries");
                foreach(var invalid in new[]{enabled with{MiB=192-mib},enabled with{MiB=4},
                    enabled with{Label="a:b"},enabled with{Container=enabled.Volume},enabled with{Created=0}})
                    Reject<InvalidDataException>(()=>LabCycle.Start(invalid,[]),"changed size or invalid identity");
            }

            if(!CreateCycleDirectory(folder,0))throw new IOException("Cannot create a new large cycle test folder.");
            using var pin=new InputPath(folder);
            Console.WriteLine("FRESH  "+Path.GetFileName(folder));
            LargeRun(pin,64,199,40);
            LargeRun(pin,128,343,76);
        }

        // Expected addresses come from the two blank FreshImage layouts,
        // independent of the transaction writer's ring and run calculations.
        static void LargeRun(InputPath pin,int mib,int first,int groups)
        {
            var origin=LargeOrigin(mib);
            int blocks=mib*256,limit=blocks-blocks/100,last=groups+2;
            int head=4120*(mib/64),middle=(limit-first-head)/5;
            var rows=new LabCycleRevision[last][];
            rows[0]=[];
            var stamps=new ulong[last+1];
            stamps[1]=origin.Created;
            LabCycle? cycle=null;
            byte[]? previous=null;
            int priorEnd=first;
            for(int xid=2;xid<=last;xid++)
            {
                // Six unequal allocations fill the main area to the exact
                // reserve. A seventh can reuse only the first run, not the
                // newer deferred blocks visible in earlier checkpoints.
                int pages=xid switch
                {
                    2=>head,
                    <=6=>middle,
                    7=>limit-priorEnd,
                    8=>head-1,
                    _=>xid==last?head:14+xid%19
                };
                var entries=rows[xid-1]=Sized(xid,pages);
                if(xid==2)entries[0]=entries[0] with{Name="inbox"};
                else entries[0]=Item(16,2,"archive",null,3);
                if(xid>4)rows[xid-4]=[];
                if(xid==7 || xid==8)NoRun(cycle!,xid==7?pages+1:head+1);
                cycle=cycle!=null?cycle.Next(entries):mib==64?
                    LabCycle.Start(origin,entries):LabCycle.StartContinuous(origin,entries);
                if(previous==null)
                {
                    previous=cycle.Snapshot(LabCycleStage.Blank);
                    Require(Hash(previous)==LabCycle.BlankSha256(origin),"canonical large blank digest");
                    Observe(previous,rows,1);
                }
                stamps[xid]=TimeAt(xid);
                Require(cycle.ExpectedSize==(long)mib<<20 && cycle.Origin==origin && cycle.Generation==xid &&
                    cycle.Modified==stamps[xid] && cycle.RetainedFrameCount==Math.Min(6,xid),"bound large origin");
                var image=cycle.Snapshot(LabCycleStage.Clean);
                var (start,end)=CurrentRun(image);
                Require(end==start+pages && end<=limit && start==(xid==8?first:priorEnd) &&
                    !SourceClaims(previous).AsSpan(start,pages).Contains(true),"safe placement across all source views");
                priorEnd=end;
                var (map,data,slot,cib)=Rings(image);
                int poolMap=first-30,pool=first-14;
                Require(map==1+(xid-1)%4*2 && data==9+(xid-1)%groups*4 &&
                    slot==poolMap+(xid-1)%16 && cib==pool+(xid-1)%3*2 &&
                    I32(image,108)==groups*4 && I32(image,132)==xid%groups*4,"descriptor, data, slot and CIB wraps");
                Require(previous.AsSpan((first-6)*B,B).SequenceEqual(image.AsSpan((first-6)*B,B)),
                    "shared snapshot tree never recycled");
                int body=entries[1].Data!.Length;
                Require(!image.AsSpan(start*B+body,(pages-7)*B-body).ContainsAnyExcept((byte)0),"zero data tail");
                Observe(image,rows,xid);
                CheckOrigin(image,origin,stamps);
                if(xid==groups+1)
                {
                    // The first ephemeral group is being reused. Both old
                    // views must remain selectable before NX publication.
                    PriorReads(cycle.Snapshot(LabCycleStage.Map),rows,xid-1);
                    Observe(cycle.Snapshot(LabCycleStage.Checkpoint),rows,xid);
                    Require(ReplayPlan(cycle,previous).AsSpan().SequenceEqual(image),"post-wrap staged publication");
                    var plan=cycle.Plan();
                    previous[^1]^=1;
                    Reject<InvalidDataException>(()=>cycle.VerifyPlan(previous,plan),"wrong unused suffix");
                    previous[^1]^=1;
                    Reject<InvalidDataException>(()=>cycle.VerifyPlan(previous,plan.Reverse().ToArray()),"out of order");
                }
                previous=image;
            }
            string name=$"large-{mib}-{last}.apfs";
            Require(cycle!.FinalSha256==Hash(previous!),"large final image digest");
            Evidence(pin.Folder,name,previous!,rows[^1]);
            using var handle=pin.OpenFile(name,true)!;
            using var stream=new FileStream(handle,FileAccess.Read);
            Require(stream.Length==cycle.ExpectedSize && Convert.ToHexString(SHA256.HashData(stream))==cycle.FinalSha256,
                "fresh evidence readback");
            Console.WriteLine($"CYCLE  {mib} MiB XID {last}, retained {last-2}..{last}");
        }
    }
}
