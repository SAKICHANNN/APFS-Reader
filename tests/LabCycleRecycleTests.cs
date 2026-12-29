using Apfs.Core;
using Apfs.Mount;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabCycleRecycleTests(string root)
    {
        int before=count;
        string project=Environment.CurrentDirectory,artifacts=Path.Combine(project,"artifacts");
        Require((root=="artifacts" || root==artifacts) && typeof(Suite).Assembly.Location.StartsWith(
            Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),
            "local test assembly only");
        using var pin=new InputPath(artifacts);
        string scratch=Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName;
        using var scratchPin=new InputPath(scratch);
        string folder=Path.Combine(scratch,"fresh-apfs-"+Guid.NewGuid().ToString("N"));
        CycleCases.Recycle(folder);
        Console.WriteLine($"PASS  {count-before} bounded main allocation checks");
    }

    static partial class CycleCases
    {
        internal static void Recycle(string folder)
        {
            if(!CreateCycleDirectory(folder,0))throw new IOException("Cannot create a new recycle test folder.");
            using var pin=new InputPath(folder);
            Console.WriteLine("FRESH  "+Path.GetFileName(folder));
            Require(new LabCycle(4,Version(2)).FinalSha256==
                "4FFB434D41A92864ECDBB4DDF7AA28D764CC853BD98CDDCCF9EEC4CEAEEDC4A3","original short layout");
            Recycle(4,150,100,folder);
            Recycle(16,650,550,folder);
            LegacyRecycle();
            InteriorGap();
            LargeMappings();
        }

        // Derive the physical bitmap locations from source NX and spaceman
        // pointers. Do not use the writer's ring or allocation formulas.
        static bool[] SourceClaims(byte[] image,bool latestOnly=false)
        {
            using var source=new BufferSource(image);
            var box=new Container(source);
            var claims=new bool[image.Length/B];
            foreach(var cp in box.Checkpoints)
            {
                if(latestOnly && cp.Xid!=box.Latest.Xid)continue;
                int map=checked(((int)cp.Block-1)*B);
                int sm=checked((int)U64(image,map+112)*B);
                int cib=checked((int)U64(image,sm+I32(image,sm+80))*B);
                int bits=checked((int)U64(image,cib+64)*B);
                for(int i=0;i<claims.Length;i++)
                    claims[i]|=(image[bits+i/8]&(1<<(i%8)))!=0;
            }
            return claims;
        }

        static (int Start,int End) CurrentRun(byte[] image)
        {
            using var source=new BufferSource(image);
            var cp=new Container(source).Latest;
            int end=checked((int)cp.ObjectMap+1);
            int header=end-3;
            int volumeBlocks=checked((int)U64(image,header*B+88));
            return (header-volumeBlocks+1,end); // one shared snapshot tree
        }

        // A single nonempty stream, one-page fs, ref and two object-map
        // trees, two map headers and an APSB. Use sparse inode numbers so
        // relocation must also preserve the stream and extent owners.
        static LabCycleRevision[] Sized(int xid,int total)
        {
            int tail=xid==2?1:100+xid;
            var data=new byte[(total-7)*B-tail];
            for(int i=0;i<data.Length;i++)data[i]=(byte)(1+(i*29+xid)%251);
            return [Item(16,2,"archive",null),Item(21,16,"current.bin",data,xid),Item(25,2,"empty",[])];
        }

        static void NoRun(LabCycle old,int total)
        {
            string digest=old.FinalSha256;
            try{old.Next(Sized(old.Generation+1,total));throw new Exception("unexpected allocation");}
            catch(InvalidDataException e)
            {
                Require(e.Message.Contains($"no safe contiguous run of {total} main blocks",StringComparison.Ordinal),
                    "exact refusal for the complete run");
            }
            Require(Hash(old.Snapshot(LabCycleStage.Clean))==digest,"refusal did not change source");
        }

        static void Recycle(int mib,int large,int small,string folder)
        {
            const int first=91;
            int blocks=mib*256,limit=blocks-Math.Max(16,blocks/100);
            var rows=new LabCycleRevision[64][];
            rows[0]=[];
            LabCycle? plan=null;
            int recycled=0;
            byte[]? previous=null;
            for(int xid=2;xid<=64;xid++)
            {
                int slot=(xid-2)%6;
                int pages=slot==5?small:large;
                rows[xid-1]=Sized(xid,pages);
                if(xid>4)rows[xid-4]=[]; // only three generations are selectable
                if(xid==7)
                {
                    var used=SourceClaims(previous!);
                    int requested=limit-(first+5*large)+1;
                    Require(used.AsSpan(first,5*large).IndexOf(false)<0 &&
                        !SourceClaims(previous!,true).AsSpan(first,requested).Contains(true),
                        "latest alone would reuse an older pending run");
                    NoRun(plan!,requested);
                }
                if(xid==8)
                {
                    var used=SourceClaims(previous!);
                    int free=used[first..limit].Count(x=>!x);
                    Require(free>large && free<2*large && !used.AsSpan(first,large).Contains(true) &&
                        used.AsSpan(first+large,4*large+small).IndexOf(false)<0,"two disjoint free runs");
                    NoRun(plan!,large+1);
                    NoRun(plan!,free+1);
                }
                plan=plan==null?LabCycle.Start(mib,rows[xid-1]):plan.Next(rows[xid-1]);
                previous??=plan.Snapshot(LabCycleStage.Blank);
                var image=plan.Snapshot(LabCycleStage.Clean);
                var (start,end)=CurrentRun(image);
                Require(start==first+slot*large && end==start+pages && end<=limit &&
                    !SourceClaims(previous).AsSpan(start,pages).Contains(true),"safe placement over six slots "+xid);
                var data=rows[xid-1][1].Data!;
                int padding=start*B+data.Length,length=(pages-7)*B-data.Length;
                Require(!image.AsSpan(padding,length).ContainsAnyExcept((byte)0),"zero final page padding "+xid);
                if(xid>=8)
                {
                    Require(previous.AsSpan(padding,length).ContainsAnyExcept((byte)0) &&
                        !previous.AsSpan(start*B,pages*B).SequenceEqual(image.AsSpan(start*B,pages*B)),
                        "actually reclaimed nonzero data, including old tail");
                    recycled++;
                }
                Observe(image,rows,xid); // all retained trees, times, allocation, raw extents and file bytes
                if(xid is 8 or 64)
                {
                    var batches=plan.Plan();
                    var protectedPages=Protected(previous);
                    Require(!batches.SelectMany(batch=>batch.Pages).Any(p=>protectedPages.Contains(p.Block)) &&
                        ReplayPlan(plan,previous).AsSpan().SequenceEqual(image),"independent plan and live pages");
                    var changed=previous.ToArray();
                    changed[start*B]^=1;
                    Reject<InvalidDataException>(()=>plan.VerifyPlan(changed,batches),"stale free block preimage");
                    foreach(var stage in new[]{LabCycleStage.Payload,LabCycleStage.Objects,LabCycleStage.Space,LabCycleStage.Map})
                        PriorReads(plan.Snapshot(stage),rows,xid-1);
                    Observe(plan.Snapshot(LabCycleStage.Checkpoint),rows,xid);
                    Evidence(folder,$"reuse-{mib}-{xid}.apfs",image,rows[xid-1]);
                }
                previous=image;
            }
            Require(recycled==57,"all 57 reused runs verified");
            Reject<InvalidDataException>(()=>plan!.Next(rows[^1]),"unchanged generation cap");
            Require(plan!.FinalSha256==Hash(previous!),"failed advance preserved final image");
        }

        static void PriorReads(byte[] image,LabCycleRevision[][] rows,int previous)
        {
            using var source=new BufferSource(image);
            var box=new Container(source);
            Require(box.Latest.Xid==(ulong)previous && box.Checkpoints.Count==2,"old views after retirement");
            foreach(var cp in box.Checkpoints)
            {
                var view=box.Inspect(cp);
                var catalog=view.Read(view.Volumes.Single());
                Require(view.CheckSpace(catalog) is {Complete:true,Consistent:true} &&
                    Contents(catalog,@"\archive\current.bin").SequenceEqual(rows[cp.Xid-1][1].Data!),
                    "old body during reuse "+cp.Xid);
            }
        }

        static void LegacyRecycle()
        {
            LabCycle? plan=null;
            for(int xid=2;xid<=8;xid++)
            {
                byte[] data=xid==8?new byte[143*B]:Sized(xid,xid==7?100:150)[1].Data!;
                LabCycleEntry[] rows=[new(2,"legacy",data)];
                plan=plan==null?new LabCycle(4,rows):plan.Advance(rows);
            }
            var image=plan!.Snapshot(LabCycleStage.Clean);
            Require(CurrentRun(image)==(91,241) && !image.AsSpan(91*B,143*B).ContainsAnyExcept((byte)0),
                "legacy zero stream wipes prior bytes");
            var payload=plan.Plan().Single(b=>b.Stage==LabCycleStage.Payload);
            Require(payload.Pages.Count==143 && payload.Pages.All(p=>!p.After.Span.ContainsAnyExcept((byte)0)),
                "all stale pages explicitly cleared");
        }

        static void InteriorGap()
        {
            // After wrap the old append position has 100 free blocks, then
            // a protected interval. The first safe 140-block run is beyond it.
            int[] lengths=[60,140,80,60,60,180,180,180,60,140];
            int[] offsets=[0,60,200,280,340,400,580,0,180,760];
            var rows=new LabCycleRevision[lengths.Length+1][];
            rows[0]=[];
            LabCycle? plan=null;
            for(int i=0;i<lengths.Length;i++)
            {
                var revision=rows[i+1]=Sized(i+2,lengths[i]);
                plan=plan==null?LabCycle.Start(4,revision):plan.Next(revision);
                var image=plan.Snapshot(LabCycleStage.Clean);
                int at=91+offsets[i];
                Require(CurrentRun(image)==(at,at+lengths[i]),"whole-run fit after wrap");
                if(i==lengths.Length-1)Observe(image,rows,i+2);
            }
        }

        static void LargeMappings()
        {
            // Many small streams and long names force both physical trees
            // and the virtual catalog past a single leaf during relocation.
            string prefix=new('x',90);
            var many=Enumerable.Range(0,1300).Select(i=>
                Item(20UL+(ulong)i,2,$"{prefix}-{i:D4}",[(byte)(i%251),3],3)).ToArray();
            LabCycleRevision[][] rows=[[],[Item(16,2,"before",[1])],many];
            var first=LabCycle.Start(16,rows[1]);
            var current=first.Next(many);
            var bytes=current.Snapshot(LabCycleStage.Clean);
            using var source=new BufferSource(bytes);
            var view=new Container(source).OpenBest();
            var volume=view.Read(view.Volumes.Single()).Volume;
            int map=checked((int)U64(bytes,checked((int)volume.ObjectMap*B+48))*B);
            int refs=checked((int)U64(bytes,checked((int)volume.Block*B+144))*B);
            Require(CurrentRun(bytes).Start==CurrentRun(first.Snapshot(LabCycleStage.Clean)).End &&
                U16(bytes,map+34)>0 && U16(bytes,refs+34)>0,"relocated multi-page OMAP and extent refs");
            Observe(bytes,rows,3);
        }
    }
}
