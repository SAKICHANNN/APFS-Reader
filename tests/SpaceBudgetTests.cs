using static System.Buffers.Binary.BinaryPrimitives;
using Apfs.Core;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void SpaceBudgetCases(byte[] demo)
    {
        const long budget=512L*MiB,large=24_000_000_000_000L,cross=1L<<32;
        const long maxChunks=262_144,chunkBytes=8L*Bs*Bs;
        static (Selection View,Catalog Cat) Load(TallSpace src,bool trial=true)
        {
            var view=new Container(src).OpenBest();
            var cat=view.Read(view.Volumes.Single());
            int calls=src.Calls;
            Require(!view.Space.Plan.Supported && view.Space.Plan.CanTryWithinBudget==trial,
                "opt-in independent of default plan "+view.Space.Plan);
            Reject<NotSupportedException>(()=>view.CheckSpace(cat),"dense estimate stops the default review");
            if(!trial)Reject<NotSupportedException>(()=>view.CheckSpaceWithinBudget(cat),"trial limits");
            Require(src.Calls==calls && cat.SpaceReview==null && !cat.Faulted,"plan refusal without source reads");
            src.AllocationBytes=src.BitmapBytes=0;
            return (view,cat);
        }

        foreach(long length in new[]{16L<<40,large,32_000_000_000_000L,maxChunks*chunkBytes})
        {
            using var src=new TallSpace(demo,length,30000);
            var (view,cat)=Load(src);
            var r=view.CheckSpaceWithinBudget(cat);
            Require(r.Consistent && r.Chunks==src.Chunks && r.Maps==src.Chunks-src.EmptyChunks &&
                r.MetadataBytes==src.AllocationBytes && r.Maps*Bs==src.BitmapBytes &&
                r.MetadataBytes==(src.RequiredPages+r.Maps)*Bs && r.MetadataBytes<=budget &&
                src.Largest<=MiB && view.Space.Plan.MaximumBytes>budget && !view.Space.Plan.Supported,
                "exact sparse review accounting "+r);
            Console.WriteLine($"SPACE trial {length} B, {r.Chunks} chunks, {r.Maps} maps, {r.MetadataBytes} B");
        }
        using(var tooMany=new TallSpace(demo,(maxChunks+1)*chunkBytes,30000))Load(tooMany,false);
        using(var malformed=new TallSpace(demo,large,30000))
        {
            malformed.DamageManagerLayout();
            Load(malformed,false);
        }
        using(var broken=new TallSpace(demo,large,30000))
        {
            WriteInt64LittleEndian(broken.FirstTable.AsSpan(40),broken.Base);
            FixtureChecksum(broken.FirstTable);
            var (view,cat)=Load(broken);
            var rejected=view.CheckSpaceWithinBudget(cat);
            Require(rejected is {Complete:false,Consistent:false,CountedFreeBytes:null,Failure:not null} &&
                rejected.MetadataBytes==broken.AllocationBytes && broken.BitmapBytes==0 &&
                cat.Partial && !cat.Faulted,"invalid allocation link cannot become a complete trial");
        }

        foreach(int extra in new[]{0,1,int.MaxValue})
        {
            using var src=new TallSpace(demo,large,30000);
            int fit=(int)(budget/Bs)-src.RequiredPages-(src.Chunks-src.EmptyChunks);
            src.DeclareMaps(extra==int.MaxValue?src.EmptyChunks:fit+extra);
            var (view,cat)=Load(src);
            if(extra==0)
            {
                var r=view.CheckSpaceWithinBudget(cat);
                Require(r.Consistent && src.AllocationBytes==budget && r.MetadataBytes==budget &&
                    src.BitmapBytes==budget-src.RequiredPages*Bs && src.Largest<=MiB,"exactly 512 MiB must fit");
            }
            else
            {
                Reject<SpaceBudgetExceededException>(()=>view.CheckSpaceWithinBudget(cat),"dense or one-page excess");
                Require(src.AllocationBytes==src.RequiredPages*Bs && src.BitmapBytes==0 &&
                    cat.SpaceReview==null && !cat.Partial && !cat.Faulted,"refuse before any bitmap without publication");
            }
            Console.WriteLine($"SPACE {large} B, maps {(extra==int.MaxValue?"dense":$"limit+{extra}")}, "+
                $"metadata {src.AllocationBytes} B, bitmap reads {src.BitmapBytes} B");
        }

        // A source change after the last index page must take precedence
        // over the nonfatal "budget exceeded" message.
        using(var changed=new TallSpace(demo,large,30000))
        {
            changed.DeclareMaps(130_000,allocated:false);
            var (view,cat)=Load(changed);
            int flips=0;
            var progress=new OnLocalProgress(p=>{
                if(p.Step=="检查块组索引" && p.Count==p.Total)
                {
                    changed.ChangeContainerIdentity();
                    flips++;
                }
            });
            Reject<InvalidDataException>(()=>view.CheckSpaceWithinBudget(cat,progress:progress),
                "changed checkpoint overrides ordinary budget refusal");
            Require(flips==1 && cat.Faulted && changed.BitmapBytes==0 && cat.SpaceReview==null,
                "changed view is stopped without a verdict or any bitmap reads");
        }

        foreach(bool conflict in new[]{false,true})
        {
            using var src=new TallSpace(demo,large,30000);
            src.MoveDemoFile(cross,conflict);
            var (view,cat)=Load(src);
            var file=cat.Root.Descendants().Single(e=>e.ObjectId==47);
            var before=cat.Stats;
            using var stop=new CancellationTokenSource();
            var progress=new OnLocalProgress(p=>{if(p.Step=="核对分配位图" && p.Count==0)stop.Cancel();});
            Reject<OperationCanceledException>(()=>view.CheckSpaceWithinBudget(cat,stop.Token,progress),"cancel after indexes");
            Require(src.BitmapBytes==0 && src.AllocationBytes==src.RequiredPages*Bs &&
                cat.SpaceReview==null && cat.Stats==before && file.Readable && !cat.Faulted,"no trial publication on cancel");
            src.AllocationBytes=0;
            var r=view.CheckSpaceWithinBudget(cat);
            Require(r.Complete && r.MetadataBytes==src.AllocationBytes && r.Consistent==!conflict &&
                r.CountedFreeBytes==r.ReportedFreeBytes && r.CountMismatches==0 && r.FreeIndexBlocks==0 &&
                r.BlockedFiles==(conflict?1:0) && r.BlockedStreams==(conflict?1:0) && file.Readable==!conflict,
                "retry and enforce one stream across uint rollover "+r);
            byte[] data=new byte[Bs+8];
            if(!conflict)
            {
                cat.Read(file,Bs-4,data);
                Require(data.Select((value,i)=>value==(cross*Bs-4+i)%247).All(ok=>ok),"64-bit data read after trial");
                continue;
            }
            int calls=src.Calls;
            Reject<IOException>(()=>cat.Read(file,Bs-4,data),"denied data crossing uint rollover");
            Reject<NotSupportedException>(()=>view.CheckSpace(cat),"default gate remains closed after trial");
            Require(src.Calls==calls && cat.SpaceReview==r && !file.Readable,"no read or weakening after refusal");
            using var late=new CancellationTokenSource();
            var afterMaps=new OnLocalProgress(p=>{
                if(p.Step=="核对分配位图" && p.Count==r.Maps)late.Cancel();
            });
            src.BitmapBytes=0;
            Reject<OperationCanceledException>(()=>view.CheckSpaceWithinBudget(cat,late.Token,afterMaps),
                "cancel after last bitmap before publication");
            Require(src.BitmapBytes==r.Maps*Bs && ReferenceEquals(cat.SpaceReview,r) && !file.Readable && !cat.Faulted,
                "cancelled replay preserves the original decision");
            // Same manager, newly explicit empty maps. This cannot describe
            // the same completed review and must not clear the denial.
            src.DeclareMaps(130_000,allocated:false);
            src.BitmapBytes=0;
            Reject<IOException>(()=>view.CheckSpaceWithinBudget(cat),"changed allocation index now exceeds budget");
            Require(cat.Faulted && cat.SpaceReview==r && !file.Readable && src.BitmapBytes==0,
                "changed over-budget source keeps earlier restrictions");
        }
        Console.WriteLine("PASS  sparse allocation trials, exact budget, dense refusal, rollover, cancellation and replay");
    }
}
