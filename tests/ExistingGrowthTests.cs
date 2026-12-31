using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using Layout=Apfs.Reader.Transactions.ExistingVolume.CopyLayout;
using Revision=Apfs.Reader.Transactions.ExistingVolume.Revision;
using Stage=Apfs.Reader.FreshImageFile.ExistingStage;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void GrowthBudget(Layout layout,Revision.Publication change,Revision.Publication second)
    {
        const long unit=Layout.Unit;
        var holes=layout.Holes().ToArray();
        var transfers=change.Transfers();
        Require(holes.SequenceEqual(new[]{(2*unit,148*unit),(151*unit,105*unit)}) &&
            transfers[^1]==(PublicationStage.Clean,0),"initial hole map and drain");
        const long exact=FreshImageFile.ReserveBytes+2*unit;
        var denied=new Layout.Growth(layout);
        Reject<IOException>(()=>denied.Begin(change,exact-1),"one byte short before the first page");
        Require(denied.Holes().SequenceEqual(holes),"no relaxed holes on refusal");
        Reject<InvalidDataException>(()=>denied.Begin(change,exact),"rejected session cannot retry");
        Reject<OperationCanceledException>(()=>new Layout.Growth(layout).Begin(change,exact,new(true)),
            "canceled request");
        Reject<InvalidDataException>(()=>new Layout.Growth(layout).Begin(second,long.MaxValue),
            "must start at the checked generation");

        var wrong=new Layout.Growth(layout);
        wrong.Begin(change,exact);
        Reject<InvalidDataException>(()=>wrong.Accept(transfers[0].Stage,(long)transfers[0].Block*Bs+1),
            "misdirected write");
        Reject<InvalidDataException>(()=>wrong.Accept(transfers[0].Stage,(long)transfers[0].Block*Bs),
            "no retry of a wrong address");
        var partial=new Layout.Growth(layout);
        partial.Begin(change,exact);
        Reject<InvalidDataException>(()=>partial.Complete(change),"omitted writes");
        var healthy=new Layout.Growth(layout);
        healthy.Begin(change,exact);
        Require(healthy.Reserved==2*unit && healthy.Holes().SequenceEqual(holes),
            "reserve exactly the two new bands without releasing them");
        bool first=false;
        foreach(var (stage,block) in transfers[..^1])
        {
            long at=(long)block*Bs;
            healthy.Accept(stage,at);
            if(first || at<2*unit)continue;
            Require(healthy.Holes().First().At==3*unit,"only the first new band released");
            first=true;
        }
        healthy.Complete(change);
        Require(first && healthy.Holes().SequenceEqual(new[]{(4*unit,146*unit),(151*unit,105*unit)}) &&
            layout.Holes().SequenceEqual(holes),"split hole ledger independent of seed");
        healthy.Begin(second,exact);
        Require(healthy.Reserved==unit,"revisit still needs room");
        foreach(var (stage,block) in second.Transfers()[..^1])healthy.Accept(stage,(long)block*Bs);
        healthy.Complete(second);
        Reject<InvalidDataException>(()=>healthy.Begin(change,exact),"stale generation");
    }

    public static void ExistingGrowth()
    {
        Require(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"dedicated checkout");
        using var scratch=new InputPath(Path.GetFullPath(Path.Combine("artifacts","scratch")));
        using var dir=new InputPath(ExistingScratch("copy-growth-"));
        string root=dir.Folder;
        Require(Path.GetDirectoryName(root)==scratch.Folder && !Directory.EnumerateFileSystemEntries(root).Any() &&
            new DriveInfo(root[..3]).AvailableFreeSpace>2L<<30,"new test folder and free space");
        int before=count;
        string path=Path.Combine(root,"base.apfs"),output=Path.Combine(root,"edited.apfs");
        const int marker=600*MiB/Bs;
        const int offset=8*MiB+4093;
        var body=ExistingBody(52,9*MiB+23);
        var patch=ExistingBody(53,4088);
        var edited=body.ToArray();
        patch.CopyTo(edited,offset);
        var g=ChunkLayout.For(1024);
        using var empty=GeneratedBase(g);
        var page=new byte[Bs];page[13]=0xef;
        using var basis=empty.Overlay(new Dictionary<int,byte[]>{{marker,page}});
        var seed=ExistingVolume.InspectGenerated(basis);
        var layout=new Layout(seed);
        Require(seed.Available(marker) && layout.RequiredBytes==3L*Layout.Unit,"seed and free-space marker");
        using(var temp=FreshImageFile.CreateCopy(path,layout))
        {
            var buffer=new byte[Layout.Unit];
            for(long at=0;at<seed.Length;at+=buffer.Length)
            {
                seed.CopyTo(at,buffer);
                temp.Append(buffer);
            }
            using(var view=temp.Seal())Require(new Container(view).Latest.Xid==1,"initial checkpoint");
            temp.Commit();
        }

        ImageResult result;
        using(var owner=new Stage(path,output))
        {
            var source=owner.Binding.Source;
            Require(owner.Binding.Sha256==layout.Digest && owner.Binding.Layout?.Digest==layout.Digest &&
                owner.Transferred==0,"unmodified seed proof");
            var add=new Revision.Publication(Revision.Create(source,[new(2,"Review.bin",body)],ExistingStamp));
            var modify=new Revision.Publication(Revision.Patch(add.Verified,16,offset,patch,ExistingStamp+1000));
            GrowthBudget(owner.Binding.Layout!,add,modify);
            owner.Advance(add);
            long first=owner.Transferred;
            Require(owner.ReservedGrowth==2L*Layout.Unit && first>body.Length && !File.Exists(output),"first expansion");
            owner.Advance(modify);
            Require(owner.ReservedGrowth==Layout.Unit && owner.Transferred-first<128<<10,"small second write");
            long atDrain=owner.Transferred;
            owner.Finish(modify.Verified);
            Require(owner.Transferred==atDrain+Bs && !File.Exists(output),"only primary on drain");
            result=owner.Commit(modify.Verified);
        }
        long actual=Allocated(output);
        Require(CopyHash(path)==layout.Digest && CopyHash(output)==result.Sha256 && result.SourceSha256==layout.Digest &&
            result.Bytes==g.Length && actual>Allocated(path) && actual<=layout.RequiredBytes+2L*Layout.Unit &&
            File.GetAttributes(output).HasFlag(FileAttributes.SparseFile),"sparse size, allocation and hashes");
        using var file=new ImageSource(output);
        var box=new Container(file);
        Require(box.Checkpoints.Select(x=>x.Xid).SequenceEqual(new ulong[]{3,2,1}),"all retained versions");
        foreach(var cp in box.Checkpoints)
        {
            var opened=box.Inspect(cp);
            var tree=opened.Read(opened.Volumes.Single());
            Require(opened.CheckSpace(tree).Consistent && (cp.Xid==1?tree.Find("Review.bin")==null:
                Contents(tree,"Review.bin").SequenceEqual(cp.Xid==2?body:edited)),"correct version");
        }
        var control=new byte[Bs];
        file.Read(marker*(long)Bs,control);
        Require(control.SequenceEqual(page),"preserved free-space bytes");
        Console.WriteLine($"GROWTH  {Path.GetFileName(root)} {actual} {layout.Digest} {result.Sha256}");
        Console.WriteLine($"PASS  {count-before} sparse growth checks");
    }
}
