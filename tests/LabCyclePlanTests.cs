using Apfs.Mount;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabCyclePlanTests(string root)
    {
        int start=count;
        CycleCases.Plans();
        Console.WriteLine($"PASS  {count-start} checkpoint plan checks");
    }

    static partial class CycleCases
    {
        static byte[] ReplayPlan(LabCycle cycle,byte[] previous)
        {
            LabCycleStage[] stages=[LabCycleStage.Retired,LabCycleStage.Payload,LabCycleStage.Objects,
                LabCycleStage.Space,LabCycleStage.Map,LabCycleStage.Checkpoint,LabCycleStage.Clean];
            var batches=cycle.Plan();
            Require(previous.LongLength==cycle.ExpectedSize && cycle.PreviousSha256==Hash(previous) &&
                previous.AsSpan().SequenceEqual(cycle.Snapshot(LabCycleStage.Blank)) &&
                batches.Count==stages.Length,"exact predecessor and batch count");
            cycle.VerifyPlan(previous,batches);
            var image=previous.ToArray();
            var visited=new HashSet<int>();
            for(int i=0;i<stages.Length;i++)
            {
                var batch=batches[i];
                Require(batch.Stage==stages[i] && batch.Generation==cycle.Generation,"flush order and generation");
                int last=-1;
                foreach(var page in batch.Pages)
                {
                    Require(page.Block>last && page.Block<image.Length/B && visited.Add(page.Block) &&
                        page.After.Length==B && (page.Block==0)==(batch.Stage==LabCycleStage.Clean),
                        "ordered, disjoint full pages in bounds");
                    var target=image.AsSpan(page.Block*B,B);
                    Require(Convert.ToHexString(SHA256.HashData(target))==page.BeforeSha256 &&
                        !target.SequenceEqual(page.After.Span),"exact before digest and changed bytes");
                    page.After.Span.CopyTo(target);
                    last=page.Block;
                }
                Require(image.AsSpan().SequenceEqual(cycle.Snapshot(batch.Stage)),
                    $"reconstructed generation {cycle.Generation} stage {batch.Stage}");
            }
            Require(Hash(image)==cycle.FinalSha256 && Hash(previous)==cycle.PreviousSha256 &&
                batches[^1].Pages.Single().Block==0,"complete digest and primary published last");
            return image;
        }

        static void RejectInvalidPlans(LabCycle cycle,byte[] prior)
        {
            var plan=cycle.Plan();
            void RejectPlan(IReadOnlyList<LabCycleBatch> candidate,string why)
                =>Reject<InvalidDataException>(()=>cycle.VerifyPlan(prior,candidate),why);
            void InvalidPage(LabCyclePage replacement,string why)
            {
                var copy=plan.ToArray();
                var pages=copy[1].Pages.ToArray();
                pages[0]=replacement;
                copy[1]=copy[1] with{Pages=pages};
                RejectPlan(copy,why);
            }

            var page=plan[1].Pages[0];
            var stale=prior.ToArray();
            stale[^1]^=1; // an otherwise untouched byte
            Reject<InvalidDataException>(()=>cycle.VerifyPlan(stale,plan),"changed unplanned page");
            Reject<InvalidDataException>(()=>cycle.VerifyPlan(prior.AsSpan(1),plan),"short predecessor");
            Reject<InvalidDataException>(()=>cycle.VerifyPlan(cycle.Snapshot(LabCycleStage.Clean),plan),"duplicate application");
            RejectPlan(plan.Skip(1).ToArray(),"missing retirement barrier");
            var swapped=plan.ToArray();
            (swapped[^1],swapped[^2])=(swapped[^2],swapped[^1]);
            RejectPlan(swapped,"primary before checkpoint");
            var wrong=plan.ToArray();
            wrong[2]=wrong[2] with{Generation=cycle.Generation-1};
            RejectPlan(wrong,"stale generation");
            foreach(int n in new[]{-1,0,prior.Length/B,int.MaxValue,plan[1].Pages[1].Block})
                InvalidPage(page with{Block=n},"foreign or duplicate page "+n);
            InvalidPage(page with{After=page.After[..^1]},"short page");
            InvalidPage(page with{BeforeSha256=new string('0',64)},"wrong before SHA");
            Reject<NotSupportedException>(()=>((IList<LabCycleBatch>)plan)[0]=plan[1],"read-only batches");
            Reject<NotSupportedException>(()=>((IList<LabCyclePage>)plan[1].Pages)[0]=page,"read-only pages");

            // ReadOnlyMemory alone doesn't make arrays immutable. Deliberately
            // mutate its backing store and prove both snapshots and separately
            // returned plans remain intact.
            var detached=cycle.Plan();
            var original=cycle.Snapshot(LabCycleStage.Clean);
            Require(MemoryMarshal.TryGetArray(page.After,out var bytes),"test has detached page storage");
            bytes.AsSpan()[0]^=0x80;
            RejectPlan(plan,"altered after bytes");
            cycle.VerifyPlan(prior,detached);
            Require(original.AsSpan().SequenceEqual(ReplayPlan(cycle,prior)) &&
                original.AsSpan().SequenceEqual(cycle.Snapshot(LabCycleStage.Clean)),"no plan aliases");
        }

        internal static void Plans()
        {
            var cycle=new LabCycle(4,Version(2));
            var prior=cycle.Snapshot(LabCycleStage.Blank);
            for(int xid=2;xid<=18;xid++)
            {
                if(xid>2)cycle=cycle.Advance(Version(xid));
                if(xid==5)RejectInvalidPlans(cycle,prior);
                prior=ReplayPlan(cycle,prior);
            }
            var zero=new LabCycle(4,[new(2,"zero",new byte[B]),new(2,"empty",[])]);
            var batches=zero.Plan();
            Require(batches[0].Pages.Count==0 && batches[1].Pages.Count==0,"unchanged stages retained as empty batches");
            ReplayPlan(zero,zero.Snapshot(LabCycleStage.Blank));
            var large=new LabCycle(16,Items(640));
            ReplayPlan(large,large.Snapshot(LabCycleStage.Blank));
        }
    }
}
