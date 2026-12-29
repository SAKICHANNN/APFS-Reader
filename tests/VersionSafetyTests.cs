using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void IndexGuards(string dir)
    {
        ThreeVersions(dir);
        FootprintModel();
        PartitionFootprints(dir);
        string sample=Path.Combine(dir,"CrossedIndex.apfs");
        foreach(bool reverse in new[]{false,true})
        {
            using var bytes=new BufferSource(File.ReadAllBytes(sample));
            using var s=new Session(bytes,"fixture","fixture");
            var view=s.Inspect(s.Layout.Single(),reverse?16ul:20ul);
            var initial=s.Read(view.Selection.Volumes.Single());
            if(reverse)Require(initial.IndexProtection==null,"no invented knowledge of unexamined future");
            var pair=s.CompareVersions(reverse?20ul:16ul);
            var row=pair.Diff.Rows.Single(r=>r.Current?.ObjectId==41);
            var early=reverse?row.Current!:row.Reference!;
            var latest=reverse?row.Reference!:row.Current!;
            Require(s.Catalog==initial && !row.CanHash && row.Warnings==
                (reverse?VersionWarnings.CurrentUnavailable:VersionWarnings.ReferenceUnavailable),"only earlier entry denied");
            var protectedTree=reverse?initial:pair.ReferenceTree;
            Require(protectedTree.IndexProtection is {BlockedStreams:1,BlockedFiles:1,BlockedAttributes:0,BlockedCandidates:0,
                ThroughVolumeXid:20} && protectedTree.Stats is {ReadableFiles:4,Unavailable:1} && protectedTree.Partial &&
                early.Allocation==AllocationCheck.IndexOverlap && !early.Readable && latest.Readable &&
                pair.Diff.Totals.WithWarnings==1,"conflicting ranges isolated");
            int touches=0;
            bytes.ReadTrace=(off,n)=>{if(off>=29*4096 && off<30*4096)touches++;};
            Reject<ArgumentException>(()=>s.CompareFile(pair,row),"historical metadata conflict in comparison");
            Reject<IOException>(()=>protectedTree.ComputeHash(early),"cannot hash blocked index as content");
            Reject<IOException>(()=>protectedTree.Read(early,0,new byte[1]),"cannot open blocked stream");
            Reject<InvalidDataException>(()=>early.Data!.Read(bytes,0,new byte[1]),"mapping layer past public gate");
            Require(touches==0,"no file read of later metadata block");
            var other=pair.Diff.Rows.Single(r=>r.Reference?.ObjectId==42);
            Require(s.CompareFile(pair,other).Same && !s.Failed,"unaffected streams remain accessible");
            var opened=s.OpenReference(pair);
            if(reverse)Require(!opened.Partial && opened.IndexProtection==null,"protection stays with older version");
            else Require(opened.Find(early.Path)==early && !early.Readable,"no bypass on switch");
            var previous=s.Preview(view.Partition,16);
            var reload=s.Read(previous,previous.Selection.Volumes.Single());
            Require(reload.IndexProtection?.BlockedFiles==1 && reload.Find(early.Path)?.Readable==false,
                "reselecting the old tree in this session cannot clear protection");
        }
        using(var img=Session.Image(sample))
        {
            var main=img.Inspect(img.Layout.Single(),16);
            var current=img.Read(main.Selection.Volumes.Single());
            using var stop=new CancellationTokenSource();
            Reject<OperationCanceledException>(()=>img.CompareVersions(20,null,stop.Token,
                new VersionStop(stop,"检查旧文件")),"cancel while examining old ranges");
            Require(current.IndexProtection==null && current.Stats.ReadableFiles==5 && !current.Faulted,
                "no partially applied cross-check");
        }
        using(var data=new ImageSource(Path.Combine(dir,"Gaps.apfs")))
        {
            var cat=Open(data);
            var loose=cat.Detached.Items.First(f=>f.Data.Parts.Length!=0);
            int eligible=cat.DetachedSummary.Eligible;
            var marker=new IndexCoverage([loose.Data.Parts[0].Physical/cat.BlockSize],cat.BlockSize,null);
            cat.Access.Protect(cat,marker,cat.Volume.Xid+1,default);
            Require(cat.IndexProtection?.BlockedCandidates==1 && cat.DetachedSummary.Eligible==eligible-1 &&
                cat.Detached.Find(loose.Parent,loose.Name,loose.Length)==null,"exclude detached old metadata");
            Reject<ArgumentException>(()=>cat.ReadDetached(loose,0,new byte[1]),"detached stale token");
        }
        foreach(bool indexFirst in new[]{true,false})
        {
            using var data=new ImageSource(Path.Combine(dir,"AllocationConflicts.apfs"));
            var selection=new Container(data).OpenBest();
            var tree=selection.Read(selection.Volumes.Single());
            var start=tree.Stats;
            var file=tree.Find("欢迎使用.txt")!;
            var x=tree.Volume.Xid;
            var index=new IndexCoverage([130,131],4096,null);
            var then=new IndexCoverage([132],4096,null);
            if(indexFirst)tree.Access.Protect(tree,index,x+2,default);
            var bitmap=selection.CheckSpace(tree);
            if(!indexFirst)tree.Access.Protect(tree,index,x+2,default);
            Require(bitmap.BlockedStreams==4 && tree.IndexProtection?.BlockedStreams==2 &&
                !file.Readable && file.Allocation==AllocationCheck.IndexOverlap,"two decisions and one overlap");
            var all=tree.Root.Descendants().Where(e=>e.Kind==EntryKind.File).ToArray();
            var unique=all.Where(f=>!f.Readable).ToArray();
            Require(tree.Stats.ReadableFiles==start.ReadableFiles-unique.Length &&
                tree.Stats.Unavailable==start.Unavailable+unique.Length &&
                tree.Stats.VisibleBytes==all.Where(f=>f.Readable).Sum(f=>f.Length),"deduplicate blocked streams");
            tree.Access.Protect(tree,then,x+1,default);
            tree.Access.Protect(tree,index,x+2,default);
            var after=tree.Stats;
            selection.CheckSpace(tree);
            Require(tree.Stats==after && tree.IndexProtection is {BlockedStreams:3} &&
                !tree.Find(@"旅行手记\行程表.csv")!.Readable && !file.Readable,"sticky protection across bitmap recheck");
        }
        Console.WriteLine("PASS  cross-version file, detached, dual-policy, cancellation and reverse-order controls");
    }

    static void ThreeVersions(string dir)
    {
        string file=Path.Combine(dir,"CrossedHistory.apfs");
        using var src=new BufferSource(File.ReadAllBytes(file));
        using var session=new Session(src,"versions","versions");
        var view=session.Inspect(session.Layout.Single());
        var active=session.Read(view.Selection.Volumes.Single());
        Require(active.Volume.Xid==22 && active.IndexProtection==null && active.Stats.ReadableFiles==5,"three version fixture");
        var initial=session.CompareVersions(16);
        Require(initial.Reference.Protection==null,"cannot assume coverage of an unopened intermediate tree");
        var middle=session.CompareVersions(20);
        Require(middle.Reference.Protection==null && middle.Reference.VolumeXid==20,"validated intermediate tree");
        Reject<InvalidOperationException>(()=>session.OpenReference(initial),"earlier comparison superseded by middle metadata");
        var guarded=session.CompareVersions(16);
        var item=guarded.Diff.Rows.Single(r=>r.Reference?.ObjectId==41);
        Require(guarded.Reference.Protection is {BlockedStreams:1} && !item.Reference!.Readable && item.Current!.Readable &&
            !item.CanHash && active.IndexProtection==null,"old data range covered only by intermediate metadata");
        var chosen=session.OpenReference(guarded);
        Reject<IOException>(()=>chosen.ComputeHash(item.Reference!),"blocked intermediate index bytes");
        foreach(ulong xid in new ulong[]{20,22,16,22,16})
        {
            var selected=session.Preview(view.Partition,xid);
            var tree=session.Read(selected,selected.Selection.Volumes.Single());
            Require(tree.Find(item.Reference!.Path)?.Readable==(xid!=16),"protection survives orientation and reload");
        }
        using var cancelled=Session.Image(file);
        var first=cancelled.Inspect(cancelled.Layout.Single());
        cancelled.Read(first.Selection.Volumes.Single());
        var report=cancelled.CompareVersions(16);
        using var stop=new CancellationTokenSource();
        Reject<OperationCanceledException>(()=>cancelled.CompareVersions(20,null,stop.Token,
            new VersionStop(stop,"对照目录")),"user cancelled after intermediate index was read");
        Require(!cancelled.ReviewStillApplies(report) && !cancelled.Failed &&
            cancelled.CompareVersions(16).Reference.Protection?.BlockedFiles==1,
            "withdraw stale report after cancellation without forgetting evidence");
        Console.WriteLine("PASS  intermediate index reuse survives later reads and stale results are refused");
    }

    static void AliasGuards(string dir)
    {
        using var source=new ImageSource(Path.Combine(dir,"case_sensitive.img"));
        var tree=Open(source);
        var original=tree.Find("dir/file")!;
        var alias=tree.Find("hardlink")!;
        var attributes=tree.Root.Descendants().SelectMany(e=>e.Attributes).Where(a=>a.Data?.Mapping!=null).ToArray();
        var extra=attributes.First(a=>a.Data!.Mapping!.Allocated>0);
        long first=original.Data!.Mapping!.Parts[0].Physical/tree.BlockSize;
        long attr=extra.Data!.Mapping!.Parts[0].Physical/tree.BlockSize;
        var start=tree.Stats;
        var mark=new IndexCoverage(new[]{first,attr}.Order().ToArray(),tree.BlockSize,null);
        tree.Access.Protect(tree,mark,tree.Volume.Xid+5,default);
        Require(tree.IndexProtection is {BlockedFiles:2,BlockedAttributes:>=1,BlockedStreams:2} &&
            !original.Readable && !alias.Readable && !extra.Readable && tree.Stats.ReadableFiles==start.ReadableFiles-2,
            "all hardlinks and external attributes restricted");
        Console.WriteLine("PASS  all aliases blocked and unrelated streams retained");
    }

    static void MountIndexGuards(string root)
    {
        using var s=Session.Image(Path.Combine(root,"sample","CrossedIndex.apfs"));
        var start=s.Inspect(s.Layout.Single());
        s.Read(start.Selection.Volumes.Single());
        var pair=s.CompareVersions(16);
        s.OpenReference(pair);
        char letter=TemporaryLetter();
        using(var drive=s.Attach(letter,true))
        {
            string blocked=Path.Combine(drive.Root,@"旅行手记\海岸日记.txt");
            Reject<IOException>(()=>File.ReadAllBytes(blocked),"Windows denied stale data at index locations");
            Require(File.ReadAllBytes(Path.Combine(drive.Root,@"旅行手记\行程表.csv")).Length==89,
                "accessible sibling in historical volume");
        }
        Require(DriveLetters.Free(letter) && !s.Failed,"guarded mount released");
        Console.WriteLine("PASS  WinFsp blocks a cross-version conflict and reads an adjacent file");
    }
}
