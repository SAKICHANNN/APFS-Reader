using Apfs.Core;
using Apfs.Reader;
using System.Security.Cryptography;
using System.Text;
namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class VersionStop(CancellationTokenSource stop,string label):IProgress<ScanProgress>
    {
        public void Report(ScanProgress status){if(status.Step.StartsWith(label,StringComparison.Ordinal))stop.Cancel();}
    }
    static void VersionCases(string dir)
    {
        var fixture=Path.Combine(dir,"DemoTimeline.apfs");
        using var src=new BufferSource(File.ReadAllBytes(fixture));
        using var session=new Session(src,"fixture","fixture");
        var view=session.Inspect(session.Layout.Single());
        var v=view.Selection.Volumes.Single();
        var tree=session.Read(v);
        Require(view.Container.Checkpoints.Select(c=>c.Xid).SequenceEqual(new ulong[]{20,16}),"timeline checkpoints");
        Require(!tree.Partial && !tree.Historical,"healthy latest timeline");
        Reject<ArgumentException>(()=>session.CompareVersions(),"self-comparison refused");
        Reject<InvalidDataException>(()=>session.CompareVersions(1),"missing checkpoint");
        Reject<InvalidDataException>(()=>session.CompareVersions(16,2),"missing snapshot");
        foreach(var list in new VolumeHeader[][]{[],[v with {Id=90}],[v with {Uuid=Guid.NewGuid()}],
            [v with {Incompatible=v.Incompatible^1}],[v,v with {Id=99}],[v,v with {Uuid=Guid.NewGuid()}]})
            Reject<InvalidDataException>(()=>Session.RequireSameVolume(list,v),"volume identity or UUID ambiguous");
        using(var stop=new CancellationTokenSource())
        {
            Reject<OperationCanceledException>(()=>session.CompareVersions(16,null,stop.Token,
                new VersionStop(stop,"对照目录")),"cancelled comparison");
        }
        List<long> payload=[];
        src.ReadTrace=(offset,n)=>{if(offset>=102*4096)payload.Add(offset);};
        var pair=session.CompareVersions(16);
        var diff=pair.Diff;
        Require(payload.Count==0,"directory-only comparison never reads content");
        Require(diff.Totals is {OnlyReference:2,OnlyCurrent:9,ChangedFields:2,SameFields:4,Inconclusive:0,
            ReferenceCount:8,CurrentCount:15,Count:17,WithWarnings:0,Attention:13},"version counts "+diff.Totals);
        Require(pair.Reference is {Historical:true,VolumeXid:16,Partial:false} && pair.Current.VolumeXid==20 &&
            session.Active==view && session.Catalog==tree && !session.Failed,"active view unchanged");
        var journal=diff.Rows.Single(r=>r.Current?.ObjectId==41);
        var schedule=diff.Rows.Single(r=>r.Current?.ObjectId==42);
        Require(journal.Fields==(VersionFields.Length|VersionFields.MappedRanges) &&
            schedule.Fields==VersionFields.MappedRanges && journal.CanHash && schedule.CanHash,"file field changes");
        Reject<ArgumentException>(()=>session.CompareFile(pair,diff.Rows.First(r=>r.Current==null)),"one-sided path");
        var compare=session.CompareFile(pair,journal);
        Require(!compare.Same && payload.SequenceEqual(new long[]{103*4096,131*4096,103*4096,131*4096}),
            "two fresh reads of both sides");
        Require(session.CompareFile(pair,schedule).Same,"physical ranges do not establish changes in bytes");
        Require(session.CompareFile(pair,diff.Rows.Single(r=>r.Current?.ObjectId==40)).Same,"matching payloads");
        var other=session.CompareVersions(16);
        Reject<ArgumentException>(()=>session.CompareFile(other,journal),"foreign row");
        using(var stop=new CancellationTokenSource())
        {
            Reject<OperationCanceledException>(()=>session.CompareFile(pair,journal,stop.Token,
                new VersionStop(stop,"复核")),"cancelled file comparison");
            Reject<OperationCanceledException>(()=>session.OpenReference(pair,stop.Token),"cancelled reference activation");
            Require(!session.Failed && session.Catalog==tree,"cancellation preserves current tree");
        }
        using(var second=Session.Image(fixture))
        {
            var alt=second.Inspect(second.Layout.Single());
            second.Read(alt.Selection.Volumes.Single());
            Reject<InvalidOperationException>(()=>second.OpenReference(pair),"foreign review");
        }
        session.CheckSpace();
        Reject<InvalidOperationException>(()=>session.OpenReference(pair),"space review invalidates result");
        var fresh=session.CompareVersions(16);
        var chosen=fresh.Diff.Rows.Single(r=>r.Reference?.ObjectId==111).Reference!;
        var earlier=session.OpenReference(fresh);
        Require(earlier.Find(chosen.Path)==chosen && earlier.Historical && session.Active?.Selection.Checkpoint.Xid==16 &&
            Encoding.UTF8.GetString(Contents(earlier,chosen.Path)).Contains("存储卡"),"open exact historical path");
        Reject<InvalidOperationException>(()=>session.CompareFile(pair,journal),"stale review");
        var inverse=session.CompareVersions(20);
        Require(inverse.Diff.Totals is {OnlyReference:9,OnlyCurrent:2,ChangedFields:2,SameFields:4} &&
            !session.OpenReference(inverse).Historical,"reverse comparison");
        VersionFailures(fixture);
        VersionNames();
        Console.WriteLine("PASS  checkpoint comparison, explicit selection, metadata and file hash separation");
    }

    static void VersionFailures(string fixture)
    {
        foreach(var failure in new[]{"tree","medium","reference","current","later"})
        {
            using var src=new BufferSource(File.ReadAllBytes(fixture));
            using var session=new Session(src,"fixture","fixture");
            var view=session.Inspect(session.Layout.Single());
            var cat=session.Read(view.Selection.Volumes.Single());
            if(failure=="tree")
            {
                src.ChangeByteForTest(99*4096+75);
                Reject<InvalidDataException>(()=>session.CompareVersions(16),"bad reference page");
                Require(!session.Failed && cat==session.Catalog && cat.ComputeHash(cat.Find("欢迎使用.txt")!).Length==64,
                    "unusable earlier tree isolated");
                continue;
            }
            var pair=session.CompareVersions(16);
            if(failure=="medium")
            {
                src.ChangeByteForTest(7*4096+10);
                Reject<InvalidDataException>(()=>session.OpenReference(pair),"medium changed before activation");
            }
            else if(failure=="later")
            {
                var item=pair.Diff.Rows.Single(r=>r.Current?.ObjectId==42);
                session.CompareFile(pair,item);
                session.CompareFile(pair,item);
                Require(pair.CheckedFiles==1 && pair.DifferentFiles==0,"repeat does not inflate counts");
                src.ChangeByteForTest(104*4096+2);
                Reject<IOException>(()=>session.CompareFile(pair,item),"changed between two internally stable checks");
            }
            else
            {
                int count=0,addr=(failure=="current"?131:103)*4096;
                src.ReadTrace=(off,n)=>{if(off==addr && ++count==2)src.ChangeByteForTest(addr+1);};
                Reject<IOException>(()=>session.CompareFile(pair,pair.Diff.Rows.Single(r=>r.Current?.ObjectId==41)),
                    "changing "+failure+" content");
                Require(count==2,"read changing bytes twice");
            }
            Require(session.Failed && cat.Faulted,"invalidated "+failure);
            Reject<IOException>(()=>session.OpenReference(pair),"activation after failure");
        }
    }

    static void VersionNames()
    {
        static Entry Item(Entry? parent,string alias,string name,ulong id=40,EntryKind kind=EntryKind.File)=>
            new(parent,alias,name,id,kind,kind==EntryKind.File?1:0,null,null,
                kind==EntryKind.File?new Inline([1],"test"):null,null);
        Entry left=Item(null,"","",2,EntryKind.Folder),right=Item(null,"","",2,EntryKind.Folder);
        Entry x=Item(left,"a","a",3,EntryKind.Folder),y=Item(right,"a","a",3,EntryKind.Folder);
        x.Populate([Item(x,"b","b")]);
        y.Populate([Item(y,"b","b")]);
        var attrL=Item(left,"mac","mac");var attrR=Item(right,"mac","mac");
        attrL.Attributes=[new("foo",1,new Inline([1],"attr"),null)];
        attrR.Attributes=[new("bar",1,new Inline([1],"attr"),null)];
        var unknown=Item(right,"zzz","zzz",70,EntryKind.Ambiguous);
        left.Populate([x,attrL,Item(left,"中文","相同原名"),Item(left,"AA","AA"),Item(left,"é","\u0065\u0301"),
            Item(left,"zzz","zzz"),Item(left,"a~005Cb",@"a\b"),Item(left,"same","same")]);
        right.Populate([y,attrR,Item(right,"中文~1","相同原名"),Item(right,"aa","aa"),Item(right,"é","é"),
            unknown,Item(right,"same","same",100)]);
        var result=VersionDiff.Run(left,right);
        Require(result.Totals is {OnlyReference:3,OnlyCurrent:2,Inconclusive:1,ChangedFields:2,SameFields:3},
            "ordinal names vs aliases "+result.Totals);
        Require(result.Rows.Single(r=>r.Current==attrR).Fields==VersionFields.Attributes,"attribute names compared");
        Require(result.Rows.Single(r=>r.Current?.ObjectId==100).Fields==VersionFields.ObjectId,"same path different oid");
        y.MissingBranches=2;
        Require(VersionDiff.Run(left,right).Rows.Count(r=>(r.Warnings&VersionWarnings.CurrentGap)!=0)==2,
            "localized missing branch warnings");
    }

    static void SnapshotPairs(string path)
    {
        using var session=Session.Image(path);
        var view=session.Inspect(session.Layout.Single());
        var v=view.Selection.Volumes.Single();
        var names=view.Selection.GetSnapshots(v);
        var first=names.Single(x=>x.Name=="Snapshot 0");
        var last=names.Single(x=>x.Name=="Snapshot 511");
        var live=session.Read(v);
        Require(session.ComparableSnapshots().Count==512,"all snapshots available for ordinary tree");
        var comparison=session.CompareVersions(fromSnapshot:first.Xid);
        Require(comparison.Diff.Rows.Single(r=>r.Reference?.Name=="file").Result==VersionResult.OnlyReference &&
            session.Catalog==live,"named snapshot to live tree");
        session.OpenReference(comparison);
        var choices=session.ComparableSnapshots();
        Require(choices.Count==511 && choices.All(c=>c.Xid!=first.Xid),"exclude selected snapshot");
        Reject<ArgumentException>(()=>session.CompareVersions(fromSnapshot:first.Xid),"snapshot self comparison");
        var snap=session.CompareVersions(fromSnapshot:last.Xid);
        var row=snap.Diff.Rows.Single(r=>r.Current?.Name=="file");
        var hashes=session.CompareFile(snap,row);
        Require(row.Result==VersionResult.ChangedFields && hashes.CurrentSha256==Convert.ToHexStringLower(SHA256.HashData("Snapshot 0\n"u8)) &&
            hashes.ReferenceSha256==Convert.ToHexStringLower(SHA256.HashData("Snapshot 511\n"u8)) && !hashes.Same,
            "named snapshots with distinct contents");
        var ordinary=session.CompareVersions();
        Require(ordinary.Diff.Rows.Single(r=>r.Current?.Name=="file").Result==VersionResult.OnlyCurrent &&
            session.OpenReference(ordinary).Snapshot==null,"snapshot to ordinary tree");
        using var other=Session.Image(path);
        var second=other.Inspect(other.Layout.Single());
        var current=second.Selection.Volumes.Single();
        var choices2=second.Selection.GetSnapshots(current).Reverse().Take(3).ToArray();
        other.Read(current,choices2[0]);
        var pair=other.CompareVersions(fromSnapshot:choices2[1].Xid);
        other.CompareVersions(fromSnapshot:choices2[2].Xid);
        Reject<InvalidOperationException>(()=>other.OpenReference(pair),"newer observed index invalidates earlier comparison");
        Console.WriteLine("PASS  snapshot 0 vs snapshot 511 and ordinary volume");
    }
}
