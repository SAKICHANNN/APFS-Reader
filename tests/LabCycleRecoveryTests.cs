using Apfs.Mount;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabCycleRecoveryTests(string root)
    {
        int start=count;
        CycleCases.Recovery();
        Console.WriteLine($"PASS  {count-start} in-memory crash recovery checks");
    }

    static partial class CycleCases
    {
        const int Sector=512;

        internal static void Recovery()
        {
            var rows=new LabCycleRevision[8][];
            rows[0]=[];
            LabCycle? cycle=null;
            for(int xid=2;xid<=8;xid++)
            {
                // The seventh transaction must reclaim the old XID 2 run.
                rows[xid-1]=Sized(xid,xid==7?100:150);
                cycle=cycle==null?LabCycle.Start(4,rows[xid-1]):cycle.Next(rows[xid-1]);
                if(xid is 2 or 5 or 8)RecoveryCuts(cycle,rows);
            }

            // First two batches leave no evidence. A zero payload is not
            // permission to replace missing image bytes with zeros.
            var empty=new LabCycle(16,[new(2,"zeros",new byte[B])]);
            var before=empty.Snapshot(LabCycleStage.Blank);
            var plan=empty.Plan();
            var result=empty.Recover(before,plan,empty.Snapshot(LabCycleStage.Payload),
                empty.PreviousSha256.ToLowerInvariant(),empty.FinalSha256.ToLowerInvariant());
            Require(result is {State:LabRecoveryState.NotStarted,LastComplete:LabCycleStage.Blank,Next:LabCycleStage.Objects} &&
                result.Sectors[0].Changed==0 && result.Sectors[1].Changed==0 &&
                result.Rollback.AsSpan().SequenceEqual(before) &&
                result.Forward.AsSpan().SequenceEqual(empty.Snapshot(LabCycleStage.Clean)),"silent barriers and 16 MiB profile");
        }

        static void RecoveryCuts(LabCycle cycle,LabCycleRevision[][] rows)
        {
            int xid=cycle.Generation;
            var plan=cycle.Plan();
            byte[] old=cycle.Snapshot(LabCycleStage.Blank),target=cycle.Snapshot(LabCycleStage.Clean);
            string prior=Hash(old),final=Hash(target);
            // Compute the oracle from consecutive full snapshots, independently
            // of plan page numbers, their phase tags and their before hashes.
            var stages=new Dictionary<LabCycleStage,int[]>();
            var earlier=old;
            foreach(var stage in Enum.GetValues<LabCycleStage>().Skip(1))
            {
                var later=cycle.Snapshot(stage);
                var offsets=new List<int>();
                for(int at=0;at<old.Length;at+=Sector)
                    if(!earlier.AsSpan(at,Sector).SequenceEqual(later.AsSpan(at,Sector)))offsets.Add(at);
                stages.Add(stage,offsets.ToArray());
                earlier=later;
            }
            int[] changed=stages.Values.SelectMany(a=>a).ToArray();
            Require(changed.Distinct().Count()==changed.Length && changed.Length!=0,"disjoint changed sectors");
            var active=stages.Where(pair=>pair.Value.Length!=0).Select(pair=>pair.Key).ToArray();
            Require(active[^1]==LabCycleStage.Clean && (active[0]==LabCycleStage.Retired)==(xid>=4),"observable barriers");

            LabCycleRecovery Examine(byte[] cut,int complete,int partial=0)
            {
                string seen=Hash(cut);
                var result=cycle.Recover(old,plan,cut,prior,final);
                var last=complete==0?LabCycleStage.Blank:active[complete-1];
                LabCycleStage? next=complete==active.Length?null:active[complete];
                var state=partial>0?LabRecoveryState.TornBatch:complete==0?LabRecoveryState.NotStarted:
                    complete==active.Length?LabRecoveryState.Complete:LabRecoveryState.BetweenBatches;
                Require(result.State==state && result.LastComplete==last && result.Next==next &&
                    result.Sectors.SequenceEqual(stages.Select(pair=>new LabSectorCount(pair.Key,
                        pair.Key<=last?pair.Value.Length:pair.Key==next?partial:0,pair.Value.Length))),
                    $"XID {xid} phase evidence after {last} partial {partial}");
                Require(result.ObservedSha256==seen && seen==Hash(cut) && result.PreviousSha256==prior &&
                    result.FinalSha256==final && result.Rollback.AsSpan().SequenceEqual(old) &&
                    result.Forward.AsSpan().SequenceEqual(target),"exact independent endpoints and observed bytes");
                Require(result.Rollback!=result.Forward && result.Rollback!=cut && result.Forward!=cut &&
                    result.Rollback!=old && result.Forward!=old,"fresh buffers");
                return result;
            }
            void Refuse(byte[] cut,string why)
            {
                string digest=Hash(cut);
                Reject<InvalidDataException>(()=>cycle.Recover(old,plan,cut,prior,final),why);
                Require(digest==Hash(cut),"refusal did not change evidence");
            }
            static void SectorCopy(byte[] dest,byte[] source,int offset)
                =>source.AsSpan(offset,Sector).CopyTo(dest.AsSpan(offset,Sector));

            foreach(var stage in Enum.GetValues<LabCycleStage>())
                Examine(cycle.Snapshot(stage),active.Count(s=>s<=stage));
            for(int i=0;i<active.Length;i++)
            {
                var stage=active[i];
                var offsets=stages[stage];
                var cut=cycle.Snapshot((LabCycleStage)((int)stage-1));
                if(offsets.Length>=2)
                {
                    // Later pages first, non-contiguous sectors within pages.
                    int count=0;
                    for(int j=offsets.Length-1;j>0;j-=2)
                    {
                        SectorCopy(cut,target,offsets[j]);
                        count++;
                    }
                    var mixed=Examine(cut,i,count);
                    if(stage==LabCycleStage.Payload)
                    {
                        Observe(mixed.Rollback,rows,xid-1);
                        Observe(mixed.Forward,rows,xid);
                        // Mutating a returned buffer cannot change any input,
                        // the other endpoint, the plan or the next result.
                        mixed.Rollback[0]^=1;
                        Require(mixed.Forward.AsSpan().SequenceEqual(target),"no shared reconstruction storage");
                        mixed.Forward[^1]^=1;
                        Examine(cut,i,count);
                    }
                }
                if(i+1<active.Length)
                {
                    var reordered=cut.ToArray();
                    SectorCopy(reordered,target,stages[active[i+1]][0]);
                    Refuse(reordered,"later sector before completion of "+stage);
                }
                var foreign=cut.ToArray();
                int at=offsets[0];
                foreign[at]=Enumerable.Range(0,256).Select(v=>(byte)v).First(v=>v!=old[at] && v!=target[at]);
                Refuse(foreign,"unknown sector at "+stage);
                var split=cycle.Snapshot((LabCycleStage)((int)stage-1));
                var differences=Enumerable.Range(at,Sector).Where(k=>old[k]!=target[k]).Take(2).ToArray();
                if(differences.Length==2)
                {
                    split[differences[0]]=target[differences[0]];
                    Refuse(split,"sub-sector splice at "+stage);
                }
            }

            var outside=target.ToArray();
            outside[^1]^=1;
            Refuse(outside,"change outside any planned page");
            var padding=old.ToArray();
            padding[B-1]^=1;
            Require(old[B-1]==target[B-1],"known unchanged sector on the primary page");
            Refuse(padding,"change in unchanged sector inside a planned page");
            var early=old.ToArray();
            SectorCopy(early,target,stages[LabCycleStage.Clean][0]);
            Refuse(early,"primary without the rest of the transaction");
            Refuse(old[..^1],"missing zero suffix");
            Refuse([..target,0],"extra suffix");
            if(xid==5)InvalidRecoveryPlan(cycle,old,plan,target);
            if(xid==8)
            {
                int start=CurrentRun(target).Start;
                int tail=start*B+rows[7][1].Data!.Length;
                Require(start==91 && !SourceClaims(old)[start] && old[tail]!=0 && target[tail]==0,
                    "recycled nonzero slack byte");
                int retired=stages[LabCycleStage.Retired][0];
                var stale=cycle.Snapshot(LabCycleStage.Payload);
                SectorCopy(stale,old,retired);
                Refuse(stale,"reclamation before retirement");
                var priorView=cycle.Snapshot(LabCycleStage.Objects);
                SectorCopy(priorView,old,start*B);
                Refuse(priorView,"stale data after publishing reused object pages");
                var cleared=cycle.Snapshot(LabCycleStage.Retired);
                cleared.AsSpan(start*B,Sector).Clear();
                Refuse(cleared,"a retired page cannot be assumed to have been zero");
            }
            Require(Hash(old)==prior && Hash(target)==final && Hash(cycle.Snapshot(LabCycleStage.Blank))==prior &&
                Hash(cycle.Snapshot(LabCycleStage.Clean))==final,"trusted images intact");
            cycle.VerifyPlan(old,plan);
        }

        static void InvalidRecoveryPlan(LabCycle cycle,byte[] old,IReadOnlyList<LabCycleBatch> plan,byte[] target)
        {
            string prior=Hash(old),final=Hash(target);
            void Bad(IReadOnlyList<LabCycleBatch> batches,string why)
                =>Reject<InvalidDataException>(()=>cycle.Recover(old,batches,target,prior,final),why);
            Reject<InvalidDataException>(()=>cycle.Recover(old,plan,target,final,final),"wrong before digest");
            Reject<InvalidDataException>(()=>cycle.Recover(old,plan,old,prior,prior),"wrong target digest");
            var wrong=old.ToArray();
            wrong[^1]^=1;
            Reject<InvalidDataException>(()=>cycle.Recover(wrong,plan,target,Hash(wrong),final),"foreign predecessor digest");
            Reject<InvalidDataException>(()=>cycle.Recover(wrong,plan,target,prior,final),"foreign predecessor bytes");
            Reject<InvalidDataException>(()=>cycle.Recover(old.AsSpan(1),plan,target,prior,final),"truncated predecessor");
            Bad(plan.Skip(1).ToArray(),"missing retirement");
            var swapped=plan.ToArray();
            (swapped[0],swapped[1])=(swapped[1],swapped[0]);
            Bad(swapped,"misordered barriers");
            var page=plan[1].Pages.First();
            var after=page.After.ToArray();
            after[^1]^=1;
            foreach(var broken in new[]{page with{Block=-1},page with{Block=int.MaxValue},page with{Block=0},
                page with{Block=plan[1].Pages[1].Block},page with{BeforeSha256=final},page with{After=after},
                page with{After=page.After[..^1]}})
            {
                var copy=plan.ToArray();
                var pages=copy[1].Pages.ToArray();
                pages[0]=broken;
                copy[1]=copy[1] with{Pages=pages};
                Bad(copy,"invalid payload plan even for a fully matching target");
            }
        }
    }
}
