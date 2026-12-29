using Apfs.Core;
using Apfs.Export;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void SpaceConflicts(byte[] original)
    {
        // Keep the manager and every group's free count exactly correct.
        // Only looking at the actual file allocations reveals these swaps.
        var changed=original.ToArray();
        static void Swap(byte[] data,int used,int empty)
        {
            var bitmap=data.AsSpan(78*4096,4096);
            Require(SpaceReader.Count(bitmap,used,used+1)==1 && SpaceReader.Count(bitmap,empty,empty+1)==0,
                "known allocation fixture bits");
            bitmap[used/8]^=(byte)(1<<(used%8));
            bitmap[empty/8]^=(byte)(1<<(empty%8));
        }
        Swap(changed,93,1000);
        Swap(changed,96,1001);
        using var src=new BufferSource(changed);
        var view=new Container(src).OpenBest();
        var cat=view.Read(view.Volumes.Single());
        var file=cat.Root.Descendants().First(e=>e.ObjectId==17);
        var holder=cat.Root.Descendants().First(e=>e.ObjectId==30);
        var extra=holder.Attributes.Single(a=>a.Data?.Mapping!=null);
        var before=cat.Stats;
        Require(file.Readable && extra.Readable && cat.SpaceReview==null,"allocation check is opt-in");
        using var stop=new CancellationTokenSource();
        src.ReadTrace=(offset,_)=>{if(offset==78*4096)stop.Cancel();};
        Reject<OperationCanceledException>(()=>view.CheckSpace(cat,stop.Token),"cancel after reading a conflicting bitmap");
        Require(cat.SpaceReview==null && file.Readable && extra.Readable && cat.Stats==before,"cancel is atomic");
        src.ReadTrace=null;
        var result=view.CheckSpace(cat);
        Console.WriteLine("SPACE substituted "+result);
        Require(result is {Consistent:false,Complete:true,CountMismatches:0,FreeReservedBlocks:0,FreeIndexBlocks:0,
            BlockedStreams:2,BlockedAttributes:1,BlockedFiles:1,ComparedStreams:9} &&
            result.ReportedFreeBytes==result.CountedFreeBytes,"distinguish unallocated stream and extra");
        Require(!file.Readable && !extra.Readable && file.Allocation==AllocationCheck.Conflict &&
            extra.Allocation==AllocationCheck.Conflict && holder.Readable && file.Problem!=null && extra.Problem!=null,
            "block only affected streams");
        Require(cat.NeedsAttention && cat.Partial && cat.ExplorerFreeBytes==null &&
            cat.Stats.Unavailable==before.Unavailable+1 && cat.Stats.ReadableFiles==before.ReadableFiles-1 &&
            cat.Stats.VisibleBytes==before.VisibleBytes-file.Length,"update readable totals and hide contradictory free space");
        long reads=src.Reads;
        Reject<IOException>(()=>cat.Read(file,0,new byte[1]),"refuse unallocated file");
        Reject<IOException>(()=>cat.Read(holder,0,new byte[1],extra),"refuse unallocated extra");
        Require(src.Reads==reads && !cat.Faulted,"no IO for excluded streams");
        var plan=new CopyPlan(cat,[file]);
        Require(plan.Files==0 && plan.Unavailable==1,"copy excludes denied stream");
        var again=view.CheckSpace(cat);
        Require(again==result && cat.Stats.ReadableFiles==before.ReadableFiles-1,"repeat keeps same decisions");
        var unrelated=view.Read(view.Volumes.Single());
        Require(unrelated.SpaceReview==null && unrelated.Stats==before && !file.Readable,"decision remains tied to checked catalog");
        Swap(changed,94,1002);
        Reject<IOException>(()=>view.CheckSpace(cat),"same checkpoint, revised allocation bytes");
        Require(cat.Faulted && !file.Readable && cat.SpaceReview==result,"inconsistent replay cannot loosen previous restrictions");
        Console.WriteLine("PASS  preserve totals, isolate data and attributes, atomic cancellation and changed-map stop");
    }

    static void DetachedSpace(string directory)
    {
        SpaceIndexCases(File.ReadAllBytes(Path.Combine(directory,"Demo.apfs")));
        using var src=new ImageSource(Path.Combine(directory,"Gaps.apfs"));
        var cat=Open(src);
        var loose=cat.Detached.Items.First(d=>d.Id==101);
        var visible=cat.Find("相片/A.txt")!;
        var data=loose.Data;
        byte[] bits=Enumerable.Repeat((byte)255,4096).ToArray();
        int block=(int)(data.Parts[0].Physical/4096);
        bits[block/8]^=(byte)(1<<(block%8));
        var targets=new SpaceTargets(cat,1,default);
        targets.Prepare();
        targets.Inspect(0,bits,1);
        int initial=cat.DetachedSummary.Eligible;
        var check=targets.Finish(new SpaceReview(1,4096,4096,4096,0,1,1,1,0,0,null),"fixture");
        Require(check.Review is {BlockedStreams:1,BlockedCandidates:1,BlockedFiles:0},"attribute conflict to detached record");
        cat.Access.Publish(cat,check,default);
        Require(cat.DetachedSummary.Eligible==initial-1 && cat.Detached.Find(loose.Parent,loose.Name,loose.Length)==null &&
            cat.Detached.DeclineReason(loose.Parent,loose.Name,loose.Length)!=null && visible.Readable,"only conflicting detached record denied");
        Reject<ArgumentException>(()=>cat.ReadDetached(loose,0,new byte[1]),"cannot use stale detached handle");
    }
}
