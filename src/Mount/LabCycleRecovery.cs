using System.Security.Cryptography;

namespace Apfs.Mount;

internal enum LabRecoveryState { NotStarted,BetweenBatches,TornBatch,Complete }
internal sealed record LabSectorCount(LabCycleStage Stage,int After,int Changed);
internal sealed record LabCycleRecovery(LabRecoveryState State,LabCycleStage LastComplete,LabCycleStage? Next,
    IReadOnlyList<LabSectorCount> Sectors,string ObservedSha256,
    byte[] Rollback,string PreviousSha256,byte[] Forward,string FinalSha256);

internal static partial class LabRecoveryProbe
{
    const int B=4096;

    static string Digest(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes));

    static void Need(bool ok,string reason)
    {
        if(!ok)throw new InvalidDataException("APFS cycle: "+reason);
    }

    static void CheckProfile(LabCycle cycle)
    {
        ArgumentNullException.ThrowIfNull(cycle);
        Need(cycle.ExpectedSize is (4<<20) or (16<<20) && cycle.Generation>=2,"unsupported recovery profile");
    }

    // Both snapshots include the engine's historical frame validation. Only
    // detached snapshots and a private plan enter the journal or sector matcher.
    static (byte[] Before,byte[] After,IReadOnlyList<LabCycleBatch> Batches) Canonical(LabCycle cycle)
    {
        var before=cycle.Snapshot(LabCycleStage.Blank);
        var after=cycle.Snapshot(LabCycleStage.Clean);
        var batches=cycle.Plan();
        cycle.VerifyPlan(before,batches);
        Need(before.Length==cycle.ExpectedSize && after.Length==before.Length &&
            Digest(before)==cycle.PreviousSha256 && Digest(after)==cycle.FinalSha256,"recovery endpoint binding");
        return (before,after,batches);
    }

    // Memory lab only. The transaction object and its exact predecessor are
    // trusted. A cut may leave ANY subset of 512-byte sectors from ONE batch
    // durable, with complete barriers before it and no later changes. Each
    // sector must equal its entire old or new value. Identical sectors carry
    // no evidence, including empty batches. This proves byte compatibility,
    // never that a particular flush, acknowledgement or failure took place.
    internal static LabCycleRecovery Recover(this LabCycle cycle,ReadOnlySpan<byte> previous,
        IReadOnlyList<LabCycleBatch> plan,
        ReadOnlySpan<byte> observed,string previousSha256,string finalSha256)
    {
        CheckProfile(cycle);
        Need(previous.Length==cycle.ExpectedSize && observed.Length==previous.Length && plan!=null,"recovery input size or plan");
        Need(cycle.PreviousSha256.Equals(previousSha256,StringComparison.OrdinalIgnoreCase) &&
            cycle.FinalSha256.Equals(finalSha256,StringComparison.OrdinalIgnoreCase),"recovery digest binding");
        cycle.VerifyPlan(previous,plan!);

        // A caller may mutate its own arrays after VerifyPlan. Do not consult
        // that plan or the supplied predecessor again.
        var (before,after,batches)=Canonical(cycle);
        var phases=new LabCycleStage[before.Length/B];
        foreach(var batch in batches)
        foreach(var page in batch.Pages)
        {
            Need((uint)page.Block<(uint)phases.Length && phases[page.Block]==LabCycleStage.Blank,
                "invalid canonical recovery page");
            phases[page.Block]=batch.Stage;
        }
        return MatchSectors(before,after,observed,cycle.PreviousSha256,cycle.FinalSha256,phases);
    }

    static LabCycleRecovery MatchSectors(ReadOnlySpan<byte> beforeImage,ReadOnlySpan<byte> afterImage,
        ReadOnlySpan<byte> observed,string previousHash,string finalHash,ReadOnlySpan<LabCycleStage> phases)
    {
        const int sector=512;
        Need(observed.Length==beforeImage.Length && observed.Length==afterImage.Length && observed.Length%B==0,
            "recovery endpoint geometry");
        var rollback=observed.ToArray();
        string observedSha256=Digest(rollback);
        var forward=rollback.ToArray();
        int[] after=new int[1+(int)LabCycleStage.Clean],changed=new int[after.Length];
        for(int block=0;block<observed.Length/B;block++)
        {
            int offset=block*B;
            var before=beforeImage.Slice(offset,B);
            var target=afterImage.Slice(offset,B);
            var actual=rollback.AsSpan(offset,B);
            if(before.SequenceEqual(target))
            {
                Need(actual.SequenceEqual(before),"unplanned page change");
                continue;
            }
            int stage=(int)phases[block];
            Need(stage>0 && stage<changed.Length,"unknown recovery phase");
            for(int i=0;i<B;i+=sector)
            {
                var old=before.Slice(i,sector);
                var next=target.Slice(i,sector);
                var part=actual.Slice(i,sector);
                if(old.SequenceEqual(next))
                {
                    Need(part.SequenceEqual(old),"unplanned sector change");
                    continue;
                }
                changed[stage]++;
                if(part.SequenceEqual(old))
                    next.CopyTo(forward.AsSpan(offset+i,sector));
                else
                {
                    Need(part.SequenceEqual(next),"unknown or sub-sector mixture");
                    after[stage]++;
                    old.CopyTo(part);
                }
            }
        }

        var evidence=new List<LabSectorCount>();
        LabCycleStage last=LabCycleStage.Blank;
        LabCycleStage? pending=null;
        bool torn=false;
        for(int i=1;i<changed.Length;i++)
        {
            var stage=(LabCycleStage)i;
            evidence.Add(new(stage,after[i],changed[i]));
            if(changed[i]==0)continue;
            if(pending!=null)Need(after[i]==0,"change after incomplete barrier");
            else if(after[i]==changed[i])last=stage;
            else
            {
                pending=stage;
                torn=after[i]!=0;
            }
        }

        var state=pending==null?LabRecoveryState.Complete:torn?LabRecoveryState.TornBatch:
            last==LabCycleStage.Blank?LabRecoveryState.NotStarted:LabRecoveryState.BetweenBatches;
        string prior=Digest(rollback),final=Digest(forward);
        Need(prior==previousHash && final==finalHash &&
            rollback.AsSpan().SequenceEqual(beforeImage) && forward.AsSpan().SequenceEqual(afterImage),"recovery reconstruction");
        return new(state,last,pending,evidence.AsReadOnly(),observedSha256,rollback,prior,forward,final);
    }
}
