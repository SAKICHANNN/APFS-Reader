using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
namespace Apfs.Tests;

internal static partial class Suite
{
    internal static void IndexChecks(string root)
    {
        string tmp=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"index-check",Guid.NewGuid().ToString("N")))).FullName;
        string Sample(string name)=>Path.GetFullPath(Path.Combine(root,"sample",name+".apfs"));
        using var source=new BufferSource(File.ReadAllBytes(Sample("DemoTimeline")));
        using var session=new Session(source,"test","test");
        var view=session.Inspect(session.Layout.Single());
        var c=session.Read(view.Selection.Volumes.Single());
        Require(source.DataReads==0,"initial catalog metadata only");
        var saved=session.SaveIndex(tmp);
        Require(saved.Origin.Version==1 && saved.Path.EndsWith(".apfsindex") && saved.Length==new FileInfo(saved.Path).Length &&
            saved.Sha256==Digest(saved.Path).ToLowerInvariant() && saved.Origin.Container==view.Container.Uuid &&
            saved.Origin.Checkpoint==20 && saved.Totals is {Entries:15,Files:11,Folders:4,WithLayout:11,Issues:0},
            "saved whole visible directory, distinct file digest");
        Require(source.DataReads==0,"saving index did not read any file body");
        var after=source.Reads;
        var index=DirectoryIndex.Open(saved.Path,saved.Sha256.ToUpperInvariant());
        CheckSaved(c,index);
        DamagedIndexes(saved);
        var rootRow=index.Root;
        Require(index.Pinned && index.Length==saved.Length && index.Totals==saved.Totals &&
            !DirectoryIndex.Open(saved.Path).Pinned && !index.Origin.Historical && !index.Origin.Partial,
            "self-check and independent reference are separate");
        var trip=index.Find("/旅行手记")!;
        Require(index.Find(@"\旅行手记\行程表.CSV")?.Parent==trip && index.Browse(trip).All(x=>x.Parent==trip) &&
            index.Browse(rootRow,true,query:"行程表").Single().Parent==trip &&
            index.Browse(rootRow,true,IndexFilter.Documents,"旅行手记/行程表.csv").Count()==1 &&
            index.Browse(rootRow,true,IndexFilter.Folders).Count()==4 && !index.Browse(rootRow,true,IndexFilter.Issues).Any(),
            "offline folder and volume queries");
        Require(index.Find(@"C:\") is null && index.Find(@"\旅行手记\..\欢迎使用.txt")==null &&
            index.Find(@"\\NAS\file")==null && index.Find(@"\旅行手记\行程表.csv:stream")==null,
            "no drive, traversal or named streams");
        string wrong=new string('0',64);
        Reject<InvalidDataException>(()=>DirectoryIndex.Open(saved.Path,wrong),"incorrect trusted digest");
        Reject<ArgumentException>(()=>DirectoryIndex.Open(saved.Path,"xx"),"invalid trusted digest");
        var foreign=DirectoryIndex.Open(saved.Path);
        Reject<ArgumentException>(()=>index.Browse(foreign.Root).Count(),"foreign folder rejected");
        Reject<ArgumentException>(()=>index.Browse(index.Find("欢迎使用.txt")!).Count(),"file is not a folder");
        Require(source.Reads==after,"offline use independent of online session");
        using(var token=new CancellationTokenSource())
        {
            Reject<OperationCanceledException>(()=>session.SaveIndex(tmp,new OnLocalProgress(_=>token.Cancel()),token.Token),
                "cancel before publishing");
            Reject<OperationCanceledException>(()=>DirectoryIndex.Open(saved.Path,null,token.Token),"cancel offline load");
            Require(Directory.GetFiles(tmp).SequenceEqual([saved.Path]),"no stale index after cancellation");
        }
        using(var token=new CancellationTokenSource())
        {
            Reject<OperationCanceledException>(()=>session.SaveIndex(tmp,new OnLocalProgress(p=>
            {
                if(p.Step=="读取离线目录")token.Cancel();
            }),token.Token),"cancel during readback");
            Require(Directory.GetFiles(tmp).SequenceEqual([saved.Path]),"no publication after interrupted readback");
        }
        using(var alternate=new BufferSource(File.ReadAllBytes(Sample("DemoTimeline"))))
        using(var s=new Session(alternate,"offline","offline"))
        {
            var v=s.Inspect(s.Layout.Single());
            s.Read(v.Selection.Volumes.Single());
            bool changed=false;
            Reject<InvalidDataException>(()=>s.SaveIndex(tmp,new OnLocalProgress(_=>
            {
                if(!changed){changed=true;alternate.ChangeByteForTest(32);}
            })),"source change before publication");
            Require(changed && s.Failed && Directory.GetFiles(tmp).SequenceEqual([saved.Path]),"source race failure contained");
        }
        var historical=session.Inspect(session.Layout.Single(),16);
        var past=session.Read(historical.Selection.Volumes.Single());
        var prior=session.SaveIndex(tmp);
        Require(prior.Origin.Historical && prior.Origin.Checkpoint==16 && prior.Path!=saved.Path &&
            prior.Totals.Files==5 && DirectoryIndex.Open(saved.Path,saved.Sha256).Totals.Files==11,"separate prior listing");
        CheckSaved(past,DirectoryIndex.Open(prior.Path,prior.Sha256));
        session.Dispose();
        Require(index.Browse(rootRow,true).Count()==15 && source.DataReads==0,"saved metadata still usable after disconnect");
        Console.WriteLine("PASS  identity, independent pin, directory tree, query, cancellation, changing source and historic catalog");
        IdentityIndex(Sample("IdentityWarnings"),tmp);
        foreach(string fixture in new[]{"Adversarial","Gaps","References","Volumes","AllocationConflicts","Crowded"})
        {
            using var image=new ImageSource(Sample(fixture));
            var selection=new Container(DiskLayout.Read(image).Single().Open(image)).OpenBest();
            Require(selection.Volumes.Count==(fixture is "References" or "Volumes"?2:1),"all fixture volumes");
            foreach(var volume in selection.Volumes)
            {
                var cat=selection.Read(volume);
                var loaded=IndexRoundTrip(cat);
                if(fixture=="Adversarial")Require(loaded.Totals.Aliases==12 && loaded.Totals.Issues>=8,"alias and issue summary");
                if(fixture=="Gaps")Require(loaded.Totals.GapFolders>0 && loaded.Origin.Partial,"partial index retained");
                if(fixture=="Crowded")Require(loaded.Totals.Files==100_000,"wide index");
            }
        }
        var limited=File.ReadAllBytes(Sample("Volumes"));
        var flagged=limited.AsSpan(48*4096,4096);
        flagged[264]&=0xFE;
        FixtureChecksum(flagged);
        using(var restricted=new Session(new BufferSource(limited),"test","test"))
        {
            var sel=restricted.Inspect(restricted.Layout.Single()).Selection;
            var unavailable=sel.Volumes.Single(v=>v.Unsupported!=null);
            Reject<NotSupportedException>(()=>restricted.Read(unavailable),"unavailable volume excluded");
            Reject<InvalidOperationException>(()=>restricted.SaveIndex(tmp),"cannot save without active directory");
            Require(restricted.Read(sel.Volumes.Single(v=>v.Unsupported==null)).Stats.VisibleFiles==11,
                "other volume stays available");
        }
        Console.WriteLine($"PASS  directory index {count:N0} checks");
    }

    internal static DirectoryIndex IndexRoundTrip(Catalog cat)
    {
        using var data=new MemoryStream();
        var timer=Stopwatch.StartNew();
        var results=DirectoryIndex.Write(data,DirectoryIndex.Describe(cat),cat.Root);
        long written=timer.ElapsedMilliseconds;
        string actual=Convert.ToHexStringLower(SHA256.HashData(data.GetBuffer().AsSpan(0,(int)data.Length)));
        Require(results.Digest==actual,"independent full index digest");
        data.Position=0;
        var loaded=DirectoryIndex.Load(data,actual);
        long parsed=timer.ElapsedMilliseconds-written;
        Require(results.Totals==loaded.Totals,"round-trip totals");
        CheckSaved(cat,loaded);
        Console.WriteLine($"PASS  {loaded.Totals.Entries:N0} paths and {loaded.Totals.Issues:N0} issues, {data.Length:N0} B, write {written:N0} ms, load {parsed:N0} ms");
        return loaded;
    }

    static void CheckSaved(Catalog cat,DirectoryIndex index)
    {
        int total=0;
        foreach(var item in cat.Root.Descendants().Prepend(cat.Root))
        {
            var row=index[total++];
            Require(row.VirtualPath==item.Path && row.OriginalName==item.OriginalName && row.ObjectId==item.ObjectId &&
                row.Parent?.ObjectId==item.Parent?.ObjectId && row.Children==item.Children.Count && row.Kind==item.Kind &&
                row.Length==(item.Kind==EntryKind.File?(long?)item.Length:null) && row.Problem==item.Problem &&
                row.IdentityNotice==item.IdentityNotice &&
                row.CreatedUtc==item.CreatedUtc && row.ModifiedUtc==item.ModifiedUtc && row.WithLayout==item.Readable &&
                row.Allocation==item.Allocation && row.Attributes==item.Attributes.Count &&
                row.MissingBranches==item.MissingBranches && row.Compressed==item.UsesCompression &&
                index.Find(item.Path)==row,"metadata, path and identity round-trip");
            if(item.IsFolder)Require(index.Browse(row).Count()==item.Children.Count,"visible child count");
        }
        Require(total-1==index.Totals.Entries && index.Browse(index.Root,true).Count()==total-1 &&
            index.Totals.Files==cat.Stats.VisibleFiles && index.Totals.WithLayout==cat.Stats.ReadableFiles &&
            index.Totals.MissingBranches==cat.Stats.LocatedBranches &&
            cat.Stats.UnreachableFiles==index.Origin.UnreachableFiles && cat.Volume.Uuid==index.Origin.Volume,
            "stable counts, scope and unreachable disclosure");
    }
}
