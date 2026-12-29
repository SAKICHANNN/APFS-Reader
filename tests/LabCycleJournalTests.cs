using Apfs.Mount;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabCycleJournalTests(string root)
    {
        int start=count;
        CycleCases.Journal();
        Console.WriteLine($"PASS  {count-start} standalone recovery journal checks");
    }

    static partial class CycleCases
    {
        internal static void Journal()
        {
            var origin=LabCycleOrigin.Fixture(4) with{Label="恢复 · 重启",Created=TimeAt(1)+31};
            var rows=new LabCycleRevision[8][];
            rows[0]=[];
            LabCycle? cycle=null;
            string? firstDigest=null;
            for(int g=2;g<=8;g++)
            {
                rows[g-1]=Sized(g,g==7?100:150);
                cycle=cycle==null?LabCycle.Start(origin,rows[g-1]):cycle.Next(rows[g-1]);
                if(g is not (2 or 5 or 8))continue;
                var prior=cycle.Snapshot(LabCycleStage.Blank);
                var final=cycle.Snapshot(LabCycleStage.Clean);
                var plan=cycle.Plan();
                byte[] journal=LabCycleJournal.Encode(cycle);
                string trust=Hash(journal);
                firstDigest??=trust;
                Require(journal.Length==88+prior.Length+plan.Sum(b=>b.Pages.Count)*(40+B) &&
                    journal.AsSpan().SequenceEqual(LabCycleJournal.Encode(cycle)),"bounded deterministic journal");
                Console.WriteLine($"JOURNAL  {g} {journal.Length} {trust}");
                LabCycleRecovery CheckCut(byte[] cut)
                {
                    var expected=cycle.Recover(prior,plan,cut,cycle.PreviousSha256,cycle.FinalSha256);
                    string hash=Hash(cut);
                    var got=LabCycleJournal.Recover(journal,trust.ToLowerInvariant(),cut);
                    Require(got.State==expected.State && got.LastComplete==expected.LastComplete &&
                        got.Next==expected.Next && got.Sectors.SequenceEqual(expected.Sectors),"same sector evidence");
                    Require(got.ObservedSha256==hash && got.PreviousSha256==cycle.PreviousSha256 &&
                        got.FinalSha256==cycle.FinalSha256 && got.Rollback.AsSpan().SequenceEqual(prior) &&
                        got.Forward.AsSpan().SequenceEqual(final),"both trusted endpoints");
                    Require(hash==Hash(cut) && trust==Hash(journal) && got.Forward!=got.Rollback &&
                        got.Forward!=cut && got.Rollback!=cut,"independent result and unchanged evidence");
                    return got;
                }
                foreach(var stage in Enum.GetValues<LabCycleStage>())CheckCut(cycle.Snapshot(stage));
                var mixed=cycle.Snapshot(LabCycleStage.Retired);
                var payload=plan.Single(b=>b.Stage==LabCycleStage.Payload).Pages;
                for(int i=payload.Count-1;i>=0;i-=3)
                {
                    var page=payload[i];
                    foreach(int at in new[]{0,1024,3584})
                        page.After.Span.Slice(at,512).CopyTo(mixed.AsSpan(page.Block*B+at,512));
                }
                var result=CheckCut(mixed);
                Require(result is {State:LabRecoveryState.TornBatch,Next:LabCycleStage.Payload},"unordered mixed payload");
                Observe(result.Rollback,rows,g-1);
                Observe(result.Forward,rows,g);
                result.Rollback[0]^=1;
                result.Forward[^1]^=1;
                CheckCut(mixed);
                var outside=mixed.ToArray();
                outside[^1]^=1;
                Reject<InvalidDataException>(()=>LabCycleJournal.Recover(journal,trust,outside),"unknown observed byte");
                var early=mixed.ToArray();
                final.AsSpan(0,B).CopyTo(early);
                Reject<InvalidDataException>(()=>LabCycleJournal.Recover(journal,trust,early),"missing barrier");
                if(g==5)BadJournal(journal,prior,final);
                if(g==8)
                {
                    int first=CurrentRun(final).Start;
                    Require(first==91 && !SourceClaims(prior)[first] &&
                        prior.AsSpan(first*B,B).ContainsAnyExcept((byte)0),"real reuse after retirement");
                    Reject<InvalidDataException>(()=>LabCycleJournal.Recover(journal,firstDigest,mixed),"stale external trust anchor");
                    var reused=cycle.Snapshot(LabCycleStage.Objects);
                    prior.AsSpan(first*B,512).CopyTo(reused.AsSpan(first*B,512));
                    Reject<InvalidDataException>(()=>LabCycleJournal.Recover(journal,trust,reused),"old sector after reuse");
                }
            }
            // No LabCycle object or page list crosses this boundary.
            var package=DetachedJournal();
            var recovered=LabCycleJournal.Recover(package.Record,package.Trust,package.Observed);
            Require(recovered.State==LabRecoveryState.BetweenBatches && recovered.LastComplete==LabCycleStage.Map &&
                recovered.Next==LabCycleStage.Checkpoint && Hash(recovered.Rollback)==package.Prior &&
                Hash(recovered.Forward)==package.Final && recovered.Forward.Length==16<<20,"independent 16 MiB restart");
        }

        static (byte[] Record,string Trust,byte[] Observed,string Prior,string Final) DetachedJournal()
        {
            var p=LabCycle.Start(16,[Item(16,2,"zeros",new byte[3*B])]);
            var record=LabCycleJournal.Encode(p);
            Require(p.Plan()[1].Pages.Count==0,"no changed payload");
            return (record,Hash(record),p.Snapshot(LabCycleStage.Map),p.PreviousSha256,p.FinalSha256);
        }

        static void BadJournal(byte[] record,byte[] old,byte[] final)
        {
            const int header=88,row=40+B;
            int first=header+old.Length;
            string trusted=Hash(record);
            foreach(string bad in new[]{"",trusted[..^1],trusted+"0",new string('z',64),Hash(old)})
                Reject<InvalidDataException>(()=>LabCycleJournal.Recover(record,bad,old),"invalid or unrelated digest");
            Reject<InvalidDataException>(()=>LabCycleJournal.Recover(record,trusted,old.AsSpan(1)),"incomplete target");
            var damaged=record.ToArray();
            damaged[^1]^=1;
            Reject<InvalidDataException>(()=>LabCycleJournal.Recover(damaged,trusted,final),"damaged journal");
            // Supply synthetic hashes for deliberately malformed records ONLY
            // to exercise checks beyond the independent digest gate.
            void Invalid(byte[] bytes,string why)
                =>Reject<InvalidDataException>(()=>LabCycleJournal.Recover(bytes,Hash(bytes),old),why);
            void Word(int offset,int value,string why)
            {
                var copy=record.ToArray();
                WriteInt32LittleEndian(copy.AsSpan(offset),value);
                Invalid(copy,why);
            }
            Invalid(record[..^1],"truncated row");
            Invalid([..record,0],"unrecognized trailer");
            Invalid(damaged,"incorrect final digest");
            foreach(int n in new[]{0,24,56,header+old.Length-1,first+8})
            {
                var copy=record.ToArray();
                copy[n]^=1;
                Invalid(copy,"bad version, endpoint, source or preimage");
            }
            Word(8,6,"wrong transaction");
            Word(12,int.MaxValue,"unbounded predecessor");
            Word(16,int.MaxValue,"unbounded page count");
            Word(20,512,"invalid geometry");
            Word(first,-1,"unknown phase");
            Word(first+4,int.MaxValue,"out of bounds");
            Word(first+row+4,I32(record,first+4),"duplicate across phases");
            var swapped=record.ToArray();
            record.AsSpan(first+row,row).CopyTo(swapped.AsSpan(first+2*row,row));
            record.AsSpan(first+2*row,row).CopyTo(swapped.AsSpan(first+row,row));
            Invalid(swapped,"unordered payload");
            int objects=first;
            while(I32(record,objects)!=(int)LabCycleStage.Objects)objects+=row;
            // Sorted, same target SHA and exact before hashes, but a forged
            // durability boundary between the payload and metadata.
            Word(objects-row,(int)LabCycleStage.Objects,"shifted stage boundary");
            var noOp=record.ToArray();
            int block=I32(record,first+row+4);
            old.AsSpan(block*B,B).CopyTo(noOp.AsSpan(first+row+40,B));
            Invalid(noOp,"unchanged page");
        }
    }
}
