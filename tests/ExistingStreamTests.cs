using Apfs.Reader.Images;
using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    const ulong ExistingStamp=1_900_000_000_000_000_000;
    static ulong ExistingKey(ImageTreeRecord row)=>ReadUInt64LittleEndian(row.Key);
    static bool ExistingSame(ImageTreeRecord a,ImageTreeRecord b)=>
        a.Key.AsSpan().SequenceEqual(b.Key) && a.Value.AsSpan().SequenceEqual(b.Value);

    public static void ExistingStreamTests()
    {
        const int B=4096;
        int start=count;
        foreach(bool fold in new[]{false,true})
        {
            var bytes=ExistingFixture(fold);
            PatchExisting(bytes);
            var source=new ExistingVolume(bytes);
            var rows=source.Catalog.Records;
            bool Stable(ImageTreeRecord r)=>ExistingKey(r) is not
                (0x3000000000000014 or 0x6000000000000014 or 0x8000000000000014);
            foreach(int n in new[]{0,1,16,4095,4096,4097,82*B+33})
            {
                var body=new byte[n];
                var change=new ExistingVolume.Revision(source,20,body,ExistingStamp);
                int width=(n+B-1)/B;
                Require(change.PayloadPages.SequenceEqual(Enumerable.Range(205,width)) &&
                    change.RetiredData.SequenceEqual(new[]{95}),"hardlink shares one retirement");
                var next=change.PlanCatalog().Records;
                var unchanged=next.Where(Stable).ToArray();
                Require(unchanged.Length==rows.Count(Stable) &&
                    unchanged.Zip(rows.Where(Stable)).All(x=>ExistingSame(x.First,x.Second)),
                    "other records including both siblings unchanged");
                var inode=next.Single(r=>ExistingKey(r)==0x3000000000000014).Value;
                Require(ReadUInt32LittleEndian(inode.AsSpan(64))==3 &&
                    ReadUInt32LittleEndian(inode.AsSpan(56))==2 &&
                    ReadUInt64LittleEndian(inode.AsSpan(24))==ExistingStamp &&
                    ReadUInt64LittleEndian(inode.AsSpan(32))==ExistingStamp,
                    "generation, timestamps and link count");
                var extents=next.Where(r=>ExistingKey(r)==0x8000000000000014).ToArray();
                var refs=change.PlanReferences().Records;
                Require(!refs.Any(r=>ExistingKey(r)==0x200000000000005f) &&
                    refs.Length==(n==0?8:9),"old owner removed");
                if(n==0)
                {
                    Require(inode.Length==108 && extents.Length==0 &&
                        !next.Any(r=>ExistingKey(r)==0x6000000000000014),"no stream or extent when empty");
                }
                else
                {
                    Require(inode.Length==152 && ReadUInt64LittleEndian(inode.AsSpan(112))==(ulong)n &&
                        ReadUInt64LittleEndian(inode.AsSpan(120))==(ulong)(width*B) &&
                        ReadUInt64LittleEndian(inode.AsSpan(136))==(ulong)n+16 &&
                        extents.Length==1 && ReadUInt64LittleEndian(extents[0].Value.AsSpan(8))==205 &&
                        ReadUInt64LittleEndian(refs[^1].Value)==(1UL<<60)+(ulong)width &&
                        ReadUInt64LittleEndian(refs[^1].Value.AsSpan(8))==20,"new dense stream and reference");
                }
            }
            foreach(ulong id in new ulong[]{18,25,26,29})
            {
                var change=new ExistingVolume.Revision(source,id,[1,2,3],ExistingStamp);
                Require(change.RetiredData.Length==0 && change.PayloadPages.SequenceEqual(new[]{205}) &&
                    change.PlanCatalog().Records.Length==131 && change.PlanReferences().Records.Length==10,
                    "populate existing empty file with original spelling");
            }
            foreach(ulong id in new ulong[]{0,2,3,16,17,19,21,23,24,30,32,34,36,37,39,42,43,45,63,64,65,66,ulong.MaxValue})
                Reject<InvalidDataException>(()=>new ExistingVolume.Revision(source,id,[1],ExistingStamp),
                    "internal, missing, directory, hidden, device, link or extended inode");
            Reject<InvalidDataException>(()=>new ExistingVolume.Revision(source,20,new byte[819*B+1],ExistingStamp),
                "refuse oversized stream");
            Reject<InvalidDataException>(()=>new ExistingVolume.Revision(source,20,[1],1),"backdated");
            Reject<OperationCanceledException>(()=>new ExistingVolume.Revision(source,20,[1],ExistingStamp,new(true)),
                "cancel before work");
            Require(source.Catalog.Records.Zip(rows).All(x=>ExistingSame(x.First,x.Second)) &&
                ExistingFixture(fold).AsSpan().SequenceEqual(bytes),"failed or completed plans never touch source");
        }
        LargeExistingPatch();
        var synthetic=new VolumeTransaction(4,[new(2,"a",new byte[8193]),new(2,"b",[])]);
        var input=new ExistingVolume(synthetic.Snapshot(PublicationStage.Clean));
        var edit=new ExistingVolume.Revision(input,16,[1],ExistingStamp);
        Require(edit.RetiredData.Length==3 && edit.PayloadPages.Length==1 &&
            edit.PlanReferences().Records.Length==1,"independent geometry and multi-block retirement");
        Console.WriteLine($"PASS  {count-start} detached stream checks");
    }
}
