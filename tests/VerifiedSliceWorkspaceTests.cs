using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void VerifiedWorkspace(string root)
    {
        const string sha="F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7";
        const string path=@"\读取测试\分段数据.bin";
        const string created=@"\kept.bin";
        byte[] image=new byte[4<<20];
        using(var file=new ImageSource(Path.GetFullPath(Path.Combine(root,"sample","DemoTimeline.apfs"))))
        {
            Require(file.Length==image.Length,"synthetic timeline size");
            file.Read(0,image);
        }
        Require(Convert.ToHexString(SHA256.HashData(image))==sha,"synthetic partition pin");
        static Catalog Select(ISource source)
        {
            var selection=new Container(source).OpenBest();
            var catalog=selection.Read(selection.Volumes.Single());
            Require(selection.CheckSpace(catalog).Consistent && !catalog.NeedsAttention,"current synthetic workspace view");
            return catalog;
        }
        // Negative control. The APFS descriptors and all metadata stay intact.
        // A forced checkpoint check alone cannot catch a changed extent byte.
        var control=Select(new BufferSource(image));
        var original=Contents(control,path);
        var extent=control.Find(path)!.Data!.Mapping!.Parts[0];
        int flip=checked((int)extent.Physical+17);
        Require(extent.Logical==0 && extent.Physical!=0 && extent.Count>17 && original[17]==image[flip],
            "known ordinary file byte");
        image[flip]^=1;
        control.Verify(true);
        Require(Contents(control,path)[17]!=original[17] && !control.Faulted,"data-only change invisible to checkpoint verification");
        image[flip]^=1;

        string dir=Path.GetFullPath(Path.Combine(root,"scratch"));
        Directory.CreateDirectory(dir);
        Require((File.GetAttributes(dir)&FileAttributes.ReparsePoint)==0,"ordinary local scratch");
        string journal=Path.Combine(dir,"verified-"+Guid.NewGuid().ToString("N")+".apfswork");
        WorkspaceLog Log(VerifiedSlice view,bool create)=>new(
            new FileStream(journal,create?FileMode.CreateNew:FileMode.Open,FileAccess.ReadWrite,FileShare.None),
            view.Sha256,create);
        long generation,stored;
        var src=new ProbePartition(image);
        using var index=new MemoryStream();
        string pin;
        using(var view=VerifiedSlice.OpenIndexed(src,image.Length,index,FixtureBinding,sha))
        using(var log=Log(view,true))
        {
            pin=view.IndexSha256!;
            var catalog=Select(view);
            view.Invalidated+=catalog.Invalidate;
            int stops=0;
            catalog.Invalidated+=_=>stops++;
            var tree=new WorkspaceTree(catalog,log,()=>1L<<30);
            var keep=tree.Create(created,false,WorkspaceTree.Normal);
            tree.Write(keep,0,[2,3,5,7]);
            generation=log.Generation;
            stored=log.FileBytes;
            var node=tree.Find(path)!;
            catalog.Verify(true);
            int before=src.Reads;
            // After copying the prefix from the original bytes, replace only
            // a suffix byte before the read-modify-write fetches the suffix.
            src.After=()=>{src.After=null;image[flip]^=1;};
            Reject<IOException>(()=>tree.Write(node,8,[0x80,0x81]),"refuse mixed original and changed payload");
            Require(src.Reads==before+2 && image[flip]!=original[17] && stops==1 && catalog.Faulted &&
                log.Generation==generation && log.FileBytes==stored && node.Info.Data!.BlockCount==0,
                "no new page or commit after bad suffix");
            Reject<IOException>(()=>VerifiedSlice.Open(src,image.Length,sha),"old digest refuses changed reopen");
            image[flip]^=1;
            Reject<WorkspaceRefused>(()=>tree.Write(keep,0,[9]),"no later writes on failed view");
            Require(log.Generation==generation,"earlier commit unchanged");
        }
        using(var fresh=VerifiedSlice.Restore(src,image.Length,index,FixtureBinding,pin,sha))
        using(var log=Log(fresh,false))
        {
            var replay=new WorkspaceTree(Select(fresh),log,()=>1L<<30);
            var kept=new byte[4];
            var data=new byte[original.Length];
            Require(log.Generation==generation && log.FileBytes==stored && log.RecoveredTailBytes==0 &&
                replay.Read(replay.Find(created)!,0,kept)==4 && kept is [2,3,5,7] &&
                replay.Read(replay.Find(path)!,0,data)==data.Length && original.AsSpan().SequenceEqual(data),
                "reopen preserves earlier commit and every original byte");
        }
        Console.WriteLine($"PASS  synthetic APFS body-only change, refused partial overlay, replay generation {generation}, log {stored} bytes");
    }
}
