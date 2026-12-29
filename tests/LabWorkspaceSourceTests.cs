using Apfs.Reader.Transactions;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabWorkspaceSourceTests(string output)
    {
        int before=count;
        string project=Environment.CurrentDirectory,artifacts=Path.Combine(project,"artifacts");
        Require((output=="artifacts" || output==artifacts) && DriverLabLocation.Allowed(project) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"local extraction tests only");
        using var art=new InputPath(artifacts);
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName);
        string folder=CycleCases.CreateWorkspaceDirectory();
        using var pin=new InputPath(folder);
        Console.WriteLine("SOURCE  "+folder);
        const ulong T=FreshTime;
        var body=new byte[2*65536+17];
        new Random(780).NextBytes(body);
        var origin=LabCycleOrigin.Fixture(4);
        var file=new LabCycleRevision(16,2,"before.bin",[3,4],T,T+100,T+200,T+300);
        var dir=new LabCycleRevision(72,2,"目录",null,T+400,T+500,T+600,T+700);
        var empty=new LabCycleRevision(95,2,"empty",[],T+800,T+900,T+1000,T+1100);
        var first=LabCycle.StartVolume(origin,[file,dir,file with{Id=38,Name="removed"}]);
        var moved=file with{Parent=72,Name="相片.raw",Data=body};
        var plan=first.Next([dir,empty,moved]);
        var image=plan.Snapshot(LabCycleStage.Clean);
        string Digest()=>Convert.ToHexString(SHA256.HashData(image));
        Require(image.Length==4<<20 && plan.FinalSha256==Digest(),"independent native source hash");
        using var source=new BufferSource(image);
        var box=new Container(source);
        var view=box.OpenBest();
        var catalog=view.Read(view.Volumes.Single());
        ChunkItem[] Extract()=>ReopenEntries.Extract(view,catalog);
        Reject<InvalidDataException>(()=>Extract(),"missing space review");
        view.CheckSpace(catalog);
        Require(view.Checkpoint.Xid==3 && !catalog.Historical && catalog.SpaceReview!.Consistent,"native XID 3");
        Reject<OperationCanceledException>(()=>ReopenEntries.Extract(view,catalog,new CancellationToken(true)),
            "cancel before extraction");
        Reject<InvalidDataException>(()=>ReopenEntries.Extract(box.OpenBest(),catalog),"different selection, identical source");
        var older=box.Inspect(box.Checkpoints.Single(c=>c.Xid==2));
        var historical=older.Read(older.Volumes.Single());
        older.CheckSpace(historical);
        Reject<InvalidDataException>(()=>ReopenEntries.Extract(older,historical),"historical checkpoint");
        var rows=Extract();
        Require(rows.Select(x=>x.Id).SequenceEqual(new ulong[]{16,72,95}),"real sparse IDs in canonical order");
        foreach(var expected in new[]{moved,dir,empty})
        {
            var row=rows.Single(r=>r.Id==expected.Id);
            Require(row.Name==expected.Name && row.Parent==expected.Parent && row.Length==(expected.Data?.Length??0) &&
                (row.Read==null)==(expected.Data==null) && row.Created==expected.Created &&
                row.Modified==expected.Modified && row.Changed==expected.Changed && row.Accessed==expected.Accessed,
                "original names, types, parents, lengths and four timestamps");
        }
        var part=new byte[8];
        Require(rows[0].Read!(65534,part)==8 && body.AsSpan(65534,8).SequenceEqual(part) && rows[2].Read!(0,[])==0,
            "pinned exact range and empty file");
        Reject<ArgumentOutOfRangeException>(()=>rows[0].Read!(body.Length-1,part),"past EOF");
        Require(!part.AsSpan().ContainsAnyExcept((byte)0),"failed range clears buffer");

        using var seed=Fresh(4,[],(_,_,_)=>throw new Exception("unexpected blank read"));
        var blank=InspectFresh(seed);
        var header=new byte[4096];
        seed.Read(0,header);
        string binding=Convert.ToHexString(SHA256.HashData(header));
        string path=Path.Combine(folder,"copy.apfswork");
        WorkspaceReceipt receipt;
        using(var guard=WorkspaceFileGuard.Open(path,true))
        using(var log=new WorkspaceLog(guard.Stream,binding,true))
            receipt=ImportFixture(blank,binding,log,guard,LabCycle.PayloadPages(4),rows);
        using(var guard=WorkspaceFileGuard.Open(path,false))
        using(var log=new WorkspaceLog(guard.Stream,binding,false))
        {
            var replay=new WorkspaceTree(blank,log,guard.AvailableBytes);
            replay.Bind(new BlankVolumeAdmission(LabCycle.PayloadPages(4)));
            Require(receipt==WorkspaceReceipt.Capture(log,guard.Stream,binding) && receipt.Generation==1 &&
                receipt.Bytes<256*1024 && replay.Root.Children!.Count==2 && replay.Find(@"\before.bin")==null &&
                replay.Find(@"\removed")==null && replay.Find(@"\empty") is {Length:0,Folder:false},
                "single replayed revision with no stale entries");
            var item=replay.Find(@"\目录\相片.raw")!;
            var actual=new byte[body.Length];
            ulong stamp=(ulong)DateTime.UnixEpoch.ToFileTimeUtc()+T/100;
            Require(item.Info.Creation==stamp && item.Info.Write==stamp+1 && item.Info.Change==stamp+2 &&
                item.Info.Access==stamp+3 && item.Parent!.Info.Access==stamp+7 &&
                replay.Read(item,0,actual)==actual.Length && actual.SequenceEqual(body),"exact replayed content and dates");
        }
        Require(Digest()==plan.FinalSha256,"source unchanged after import");

        static void Refuse(LabCycle plan,string reason)
        {
            using var source=new BufferSource(plan.Snapshot(LabCycleStage.Clean));
            var view=new Container(source).OpenBest();
            var catalog=view.Read(view.Volumes.Single());
            view.CheckSpace(catalog);
            Require(!catalog.NeedsAttention && catalog.SpaceReview!.Consistent,"otherwise readable "+reason);
            Reject<InvalidDataException>(()=>ReopenEntries.Extract(view,catalog),reason);
        }
        Refuse(LabCycle.StartVolume(origin,[file with{Changed=T+1}]),"sub-tick timestamp");
        Refuse(LabCycle.StartVolume(origin,[file with{Name="$RECYCLE.BIN"}]),"reserved Windows root name");
        var initial=new Container(seed).OpenBest();
        var notEdited=initial.Read(initial.Volumes.Single());
        initial.CheckSpace(notEdited);
        Reject<InvalidDataException>(()=>ReopenEntries.Extract(initial,notEdited),"original blank");

        // Exercise visible exceptional metadata on otherwise authenticated,
        // independent test catalogs. These are policy probes, not disk images.
        void Unsupported(Action<Entry> inject,string reason)
        {
            var candidate=view.Read(view.Volumes.Single());
            view.CheckSpace(candidate);
            inject(candidate.Find(@"\目录\相片.raw")!);
            Reject<InvalidDataException>(()=>ReopenEntries.Extract(view,candidate),reason);
        }
        Unsupported(e=>e.Attributes=[new MacAttribute(MacAttribute.ResourceName,1,new Inline([1],"test"),null)],"resource fork");
        Unsupported(e=>e.NameSet=[e,e],"additional link");
        Unsupported(e=>e.IdentityNotice="alias","uncertain identity");
        Unsupported(e=>((ExtentData)e.Data!).CheckValue=AllocationCheck.Shared,"shared extent");

        // No large disk fixture. Only overlays and their small payloads exist.
        using(var large=ChunkVolume.Create(192,origin.Container,origin.Volume,origin.Label,origin.Created))
        using(var next=large.Next(T+10000,rows))
        {
            var chosen=new Container(next.View).OpenBest();
            var observed=chosen.Read(chosen.Volumes.Single());
            chosen.CheckSpace(observed);
            var copy=ReopenEntries.Extract(chosen,observed);
            Require(copy.Length==rows.Length && copy[0].Read!(65535,part)==8 && body.AsSpan(65535,8).SequenceEqual(part),
                "multi-chunk native source in memory");
        }
        catalog.Invalidate(new IOException("synthetic source loss"));
        Reject<InvalidDataException>(()=>rows[0].Read!(0,part),"provider stops on invalidation");
        Require(!part.AsSpan().ContainsAnyExcept((byte)0),"faulted source clears output");
        Console.WriteLine($"PASS  {count-before} workspace source checks, source={Digest()}, log={receipt.Bytes}");
    }
}
