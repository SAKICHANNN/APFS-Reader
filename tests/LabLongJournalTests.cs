using Apfs.Mount;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabLongJournalTests(string root)
    {
        int before=count;
        CycleCases.LongJournals();
        Console.WriteLine($"PASS  {count-before} opt-in journal checks");
    }

    static partial class CycleCases
    {
        internal static void LongJournals()
        {
            // Golden record from the original v1 encoder, including all bytes
            // of the initial image, seven phases and both full digests.
            var origin=LabCycleOrigin.Fixture(4);
            var original=LabCycle.Start(origin with{Label="恢复 · 重启",Created=TimeAt(1)+31},Sized(2,150));
            Require(Hash(LabCycleJournal.Encode(original))==
                "31E62359BEC0F3100E24EB74EB94E247E329D807C31FBFD97E9EEFE03C6EDA6A","stable v1 wire bytes");
            var capped=LabCycle.Start(4,LongRows(4,2));
            for(int g=3;g<=64;g++)capped=capped.Next(LongRows(4,g));
            Reject<InvalidDataException>(()=>capped.Next(LongRows(4,65)),"normal sessions still capped");
            byte[] oldRecord=LabCycleJournal.Encode(capped);
            Require(capped.FinalSha256==LongDigest64 && oldRecord.AsSpan(0,8).SequenceEqual("APFSCJ01"u8),
                "original v1 cap");
            BadJournal(oldRecord,capped.Snapshot(LabCycleStage.Blank),capped.Snapshot(LabCycleStage.Clean));

            const int last=65+Period;
            var history=new LabCycleRevision[last][];
            history[0]=[];
            LabCycle? cycle=null;
            byte[]? firstLong=null,firstImage=null;
            for(int xid=2;xid<=last;xid++)
            {
                var rows=history[xid-1]=LongRows(4,xid);
                if(xid>=6)history[xid-5]=[]; // keep the union of the two endpoint windows
                cycle=cycle==null?LabCycle.StartContinuous(origin,rows):cycle.Next(rows);
                if(xid is not (2 or 64 or 65 or 66 or 257 or last))continue;
                var packet=LabCycleJournal.Encode(cycle);
                string trust=Hash(packet);
                var before=cycle.Snapshot(LabCycleStage.Blank);
                var after=cycle.Snapshot(LabCycleStage.Clean);
                var plan=cycle.Plan();
                Require(I32(packet,8)==xid && packet.AsSpan(0,8).SequenceEqual(xid<=64?"APFSCJ01"u8:"APFSCJ02"u8) &&
                    packet.Length==88+before.Length+(40+B)*plan.Sum(batch=>batch.Pages.Count) &&
                    packet.AsSpan().SequenceEqual(LabCycleJournal.Encode(cycle)),"canonical fixed-width version and row count");
                if(xid<=64)
                {
                    if(xid==64)Require(packet.AsSpan().SequenceEqual(oldRecord),"same short record with either policy");
                    var legacy=LabCycleJournal.Recover(packet,trust,before);
                    Require(legacy.State==LabRecoveryState.NotStarted && legacy.FinalSha256==cycle.FinalSha256,
                        "default recovery still accepts v1");
                }
                else Reject<InvalidDataException>(()=>LabCycleJournal.Recover(packet,trust,after),
                    "v2 cannot be accepted implicitly");

                LabCycleRecovery Check(byte[] image)
                {
                    var known=cycle.Recover(before,plan,image,cycle.PreviousSha256,cycle.FinalSha256);
                    var result=LabCycleJournal.RecoverContinuous(packet,trust.ToLowerInvariant(),image);
                    Require(result.State==known.State && result.LastComplete==known.LastComplete &&
                        result.Next==known.Next && result.Sectors.SequenceEqual(known.Sectors) &&
                        result.PreviousSha256==cycle.PreviousSha256 && result.FinalSha256==cycle.FinalSha256 &&
                        result.Rollback.AsSpan().SequenceEqual(before) && result.Forward.AsSpan().SequenceEqual(after) &&
                        Hash(image)==result.ObservedSha256 && Hash(packet)==trust,"standalone recovery agrees with transaction");
                    return result;
                }
                foreach(var stage in Enum.GetValues<LabCycleStage>())Check(cycle.Snapshot(stage));
                var torn=cycle.Snapshot(LabCycleStage.Retired);
                var payload=plan.Single(batch=>batch.Stage==LabCycleStage.Payload).Pages;
                foreach(var page in payload.Reverse())
                    page.After.Span[..512].CopyTo(torn.AsSpan(page.Block*B,512));
                var mixed=Check(torn);
                Require(mixed is {State:LabRecoveryState.TornBatch,Next:LabCycleStage.Payload},"torn payload after retirement");
                Observe(mixed.Rollback,history,xid-1);
                Observe(mixed.Forward,history,xid);
                if(xid==65)
                {
                    firstImage=after;
                    firstLong=packet;
                    RejectLongHeaders(packet,before,oldRecord);
                }
                if(xid==last)
                {
                    Require(Rings(after)==Rings(firstImage!) && !after.AsSpan().SequenceEqual(firstImage),
                        "same physical slots one full revolution later");
                    Reject<InvalidDataException>(()=>LabCycleJournal.RecoverContinuous(firstLong!,trust,torn),
                        "older transaction at identical slots");
                    Reject<InvalidDataException>(()=>LabCycleJournal.RecoverContinuous(packet,trust,firstImage!),
                        "older observed image at identical slots");
                    var unordered=torn.ToArray();
                    after.AsSpan(0,B).CopyTo(unordered);
                    Reject<InvalidDataException>(()=>LabCycleJournal.RecoverContinuous(packet,trust,unordered),
                        "barrier still enforced after ring wrap");
                }
                Console.WriteLine($"LONGJOURNAL  XID {xid}  {packet.Length}  {trust}");
            }
        }

        static void RejectLongHeaders(byte[] packet,byte[] old,byte[] legacy)
        {
            // Only synthetic malformed records get fresh hashes so the parser
            // is tested beyond the independent trust gate.
            void Bad(byte[] data,string why)
            {
                string digest=Hash(data);
                Reject<InvalidDataException>(()=>LabCycleJournal.RecoverContinuous(data,digest,old),why);
            }
            var downgraded=packet.ToArray();
            "APFSCJ01"u8.CopyTo(downgraded);
            Bad(downgraded,"v1 outside its XID range");
            Reject<InvalidDataException>(()=>LabCycleJournal.Recover(downgraded,Hash(downgraded),old),
                "legacy decoder rejects the downgrade");
            WriteInt32LittleEndian(downgraded.AsSpan(8),64);
            Bad(downgraded,"downgrade and relabel");
            var promoted=legacy.ToArray();
            "APFSCJ02"u8.CopyTo(promoted);
            Bad(promoted,"v2 below its XID range");
            WriteInt32LittleEndian(promoted.AsSpan(8),65);
            Bad(promoted,"promotion and relabel");
            var unknown=packet.ToArray();
            "APFSCJ03"u8.CopyTo(unknown);
            Bad(unknown,"no fallback for unknown version");
            foreach(var (offset,value) in new[]{(8,int.MinValue),(8,-1),(8,0),(8,64),(8,66),(8,int.MaxValue),
                (12,int.MaxValue),(16,int.MaxValue),(16,-1),(20,512)})
            {
                var bad=packet.ToArray();
                WriteInt32LittleEndian(bad.AsSpan(offset),value);
                long allocated=GC.GetAllocatedBytesForCurrentThread();
                Bad(bad,"invalid long header");
                Require(GC.GetAllocatedBytesForCurrentThread()-allocated<packet.Length+(1<<20),
                    "reject forged sizes and generations before endpoint allocation");
            }
            var oversized=new byte[88+old.Length+(old.Length/B+1)*(40+B)];
            long start=GC.GetAllocatedBytesForCurrentThread();
            Bad(oversized,"row count cannot exceed observed blocks");
            Require(GC.GetAllocatedBytesForCurrentThread()-start<1<<20,"size gate precedes record freezing");
            var corrupt=packet.ToArray();
            corrupt[^1]^=1;
            Reject<InvalidDataException>(()=>LabCycleJournal.RecoverContinuous(corrupt,Hash(packet),old),"v2 trust binding");
            Bad(corrupt,"v2 final digest");
        }
    }
}
