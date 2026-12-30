using System.Security.Cryptography;
using Apfs.Reader.Images;
using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingVolumeTests()
    {
        static string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
        int start=count;
        foreach(bool fold in new[]{false,true})
        {
            const int B=4096;
            var bytes=ExistingFixture(fold);
            string hash=Hash(bytes);
            var inventory=new ExistingVolume(bytes);
            Require(inventory.Checkpoint.Xid==4 && inventory.BlockCount==1024 && inventory.CatalogPages==5 &&
                inventory.Names==(fold?CatalogNames.Unicode9Folded:CatalogNames.Unicode9) &&
                inventory.ContainerPages==3 && inventory.Metadata.SequenceEqual(
                    new[]{88,94,192,193,194,195,196,197,198,202,203,204}) &&
                inventory.Catalog.Records.Length==129 && inventory.References.Records.Length==9 &&
                inventory.DataPages==89 && inventory.Volume.AllocatedBlocks==98,
                "derive complete existing ownership from live structures");
            Reject<InvalidDataException>(()=>new ExistingVolume(bytes.AsSpan(1)),"short input");
            Reject<OperationCanceledException>(()=>new ExistingVolume(bytes,new(true)),"cancel before copy");

            void Changed(int block,int field,ulong value,string reason)
            {
                var trial=bytes.ToArray();
                var p=trial.AsSpan(block*B,B);
                WriteUInt64LittleEndian(p[field..],value);
                FixtureChecksum(p);
                Reject<InvalidDataException>(()=>new ExistingVolume(trial),reason);
            }
            Changed(0,88,1035,"clean header does not match latest descriptor");
            Changed(193,56,88,"object map carries a snapshot index");
            Changed(202,56,fold?8UL:1UL,"incorrect case rule");
            Changed(202,88,99,"unsupported allocation total");
            Changed(202,152,94,"snapshot and extent tree cannot alias");
            Changed(88,4080,1,"nonempty snapshot tree footer");
            Changed(194,4080,4,"object map footer");
            Require(Hash(bytes)==hash,"inventory leaves the input unchanged");
            var copy=inventory.Catalog.Records;
            copy[0].Value[0]^=1;
            bytes.AsSpan().Clear();
            Require(inventory.Catalog.Records[0].Value[0]!=copy[0].Value[0],"catalog does not borrow caller storage");
        }
        var rows=Enumerable.Range(0,260).Select(i=>new VolumeEntry(2,"sample-"+i,[1,2,(byte)i])).ToArray();
        var fixture=new VolumeTransaction(4,rows);
        var generated=new ExistingVolume(fixture.Snapshot(PublicationStage.Clean));
        Require(generated.DataPages==260 && generated.References.PageCount>1 && generated.CatalogPages>1 &&
            generated.Catalog.Records.Length>1000,"dynamic locations and multi-page reference tree");
        Reject<InvalidDataException>(()=>new ExistingVolume(fixture.Snapshot(PublicationStage.Checkpoint)),
            "final header required for inventory");
        var physical=generated.References;
        var ids=Enumerable.Range(0,physical.PageCount).Select(i=>(ulong)(800+i*3)).ToArray();
        var pages=physical.Encode(9,ids);
        int read=0;
        byte[] Load(ulong block){read++;return pages[block];}
        var control=ImageTree.Physical(ImageTreeKind.ExtentRef,ids[0],9,Load,pages.Count);
        Require(read==pages.Count && control.Records.Length==260,"consume exactly the reachable physical pages");
        read=0;
        Reject<InvalidDataException>(()=>ImageTree.Physical(ImageTreeKind.ExtentRef,ids[0],9,Load,pages.Count-1),
            "reject declarations over budget");
        Require(read==1,"reject excess before any children");
        Reject<InvalidDataException>(()=>ImageTree.Physical(ImageTreeKind.Catalog,ids[0],9,Load,pages.Count),
            "no virtual lookup without a map");
        Require(read==1,"no IO for invalid tree kind");
        Console.WriteLine($"PASS  {count-start} existing APFS inventory checks");
    }
}
