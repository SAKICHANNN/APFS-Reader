using Apfs.Reader.Transactions;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;
using Stage=Apfs.Reader.Transactions.PublicationStage;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingRecordedHistory()
    {
        int start=count;
        const long image=4L<<20,journal=8L<<20;
        long limit=ExistingVolume.RecordedBounds.TotalBytes-ExistingVolume.RecordedBounds.RecordBytes(19);
        bool Fits(int count,long bytes,long used,int pages=19)=>
            ExistingVolume.RecordedBounds.Fits(count,image,bytes,used,pages);
        Require(Fits(128,journal,limit) && !Fits(129,1,0) && !Fits(0,1,0) &&
            !Fits(128,journal+1,0) && !Fits(128,journal,limit+1) &&
            !Fits(1,long.MaxValue,0) && !Fits(1,1,long.MaxValue) && !Fits(1,1,-1) &&
            !Fits(1,1,0,0) && !Fits(1,1,0,int.MaxValue),"shared recovery work and byte limits");
        var seed=HoleSource();
        var current=new ExistingVolume(seed);
        var records=new List<Publication.ChangeRecord>();
        Publication? last=null;
        for(int i=3;i<=12;i++)
        {
            last=new Publication(new(current,16,ExistingBody(i,7*Bs+40+i),ExistingStamp+(ulong)i*1000));
            records.Add(last.Capture());
            current=last.Verified;
        }
        string opening=RecordHash(seed),proposed=current.Digest;
        var pins=records.Select(r=>r.Sha256).ToArray();
        byte[] Get(int index)=>records[index].Bytes;
        var recent=last!;
        var final=recent.Snapshot(Stage.Clean);
        var previous=recent.Snapshot(Stage.Blank);
        var samples=Enum.GetValues<Stage>().Select(stage=>recent.Snapshot(stage)).ToList();
        var torn=recent.Snapshot(Stage.Checkpoint);
        final.AsSpan(0,512).CopyTo(torn);
        samples.Add(torn);
        var payload=recent.Snapshot(Stage.Retired);
        int at=recent.Pages(Stage.Payload)[0]*Bs;
        final.AsSpan(at,512).CopyTo(payload.AsSpan(at));
        samples.Add(payload);
        foreach(var sample in samples)
        {
            var calls=new List<int>();
            var history=Publication.RecoverHistory(sample,opening,proposed,pins,i=>{calls.Add(i);return Get(i);});
            Require(calls.SequenceEqual(Enumerable.Range(0,pins.Length).Reverse()) &&
                history.Transactions==pins.Length && RecordImage(history.First).SequenceEqual(seed),
                "all versions checked in reverse");
            Require(history.Latest.AtOriginal==sample.SequenceEqual(previous) &&
                history.Latest.AtRevised==sample.SequenceEqual(final) &&
                RecordImage(history.Latest.Original).SequenceEqual(previous) &&
                RecordImage(history.Latest.Revised).SequenceEqual(final),"exact last transaction");
        }
        var one=Publication.RecoverHistory(torn,RecordHash(previous),proposed,pins[^1..],_=>Get(pins.Length-1));
        Require(one.Transactions==1 && one.First.Digest==RecordHash(previous),"trusted suffix");
        var input=torn.ToArray();
        var trust=pins.ToArray();
        var detached=Publication.RecoverHistory(input,opening,proposed,trust,i=>
        {
            Array.Clear(input);
            Array.Clear(trust);
            return Get(i);
        });
        Require(detached.First.Digest==opening && detached.Latest.Revised.Digest==proposed,
            "snapshot both caller inputs before loading records");

        int faults=0;
        void Refuse(string why,string[] anchors,Func<int,byte[]> read,string? first=null,string? end=null)
        {
            Reject<InvalidDataException>(()=>Publication.RecoverHistory(torn,first??opening,end??proposed,anchors,read),why);
            faults++;
        }
        Refuse("missing oldest",pins[1..],i=>Get(i+1));
        Refuse("wrong opening",pins,Get,RecordHash(previous));
        Refuse("wrong outcome",pins,Get,end:RecordHash(previous));
        Refuse("malformed anchor",pins,Get,"abc");
        Refuse("empty history",[],Get);
        Refuse("entry count",new string[129],Get);
        Refuse("duplicate",[..pins,pins[^1]],Get);
        Refuse("removed interior item",pins.Where((_,i)=>i!=5).ToArray(),i=>Get(i<5?i:i+1));
        Refuse("different order",pins.Reverse().ToArray(),i=>Get(pins.Length-1-i));
        Refuse("wrong record with valid seal",pins,i=>Get(i==6?5:i));
        Refuse("missing transfer",pins,i=>i==6?Get(i)[..^1]:Get(i));
        Refuse("missing file",pins,i=>i==8?null!:Get(i));
        // An authentic alternate transaction starts at the same previous
        // image. It cannot stand in for a completed, earlier record.
        var fork=new Publication(new(new ExistingVolume(previous),16,ExistingBody(62,222),ExistingStamp+70000)).Capture();
        Refuse("older step only at start",[..pins[..^1],fork.Sha256,pins[^1]],
            i=>i==pins.Length-1?fork.Bytes:Get(Math.Min(i,pins.Length-1)));
        using var stop=new CancellationTokenSource();
        int reads=0;
        Reject<OperationCanceledException>(()=>Publication.RecoverHistory(torn,opening,proposed,pins,i=>
        {
            if(++reads==3)stop.Cancel();
            return Get(i);
        },stop.Token),"cancelled during history read");
        Require(reads==3,"no load after cancellation");
        Reject<IOException>(()=>Publication.RecoverHistory(torn,opening,proposed,pins,
            i=>i==5?throw new IOException():Get(i)),"storage failure");
        foreach(var item in records)Array.Clear(item.Bytes);
        Require(detached.First.Digest==opening && detached.Latest.Revised.Digest==proposed,
            "no borrowed ledger data");
        Console.WriteLine($"HISTORY  {pins.Length} transactions at {samples.Count} cuts, {faults} rejected histories");
        Console.WriteLine($"PASS  {count-start} recorded history checks");
    }
}
