using Apfs.Core;
using Apfs.Reader;
using Apfs.Reader.Images;
using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;
using Revision=Apfs.Reader.Transactions.ExistingVolume.Revision;

namespace Apfs.Tests;

internal static partial class Suite
{
    const int HoleBefore=17,HoleAfter=19,HolePages=HoleBefore+1+HoleAfter;
    const int HoleLength=HolePages*Bs-13;
    const string HoleFile="holes.bin";

    // Independent of the editor. Stretch the one-block data stream of
    // a clean test volume with a hole on each side. The same live page,
    // physical reference and allocation maps must describe the result.
    static byte[] HoleSource(Action<byte[]>? alter=null,int pages=HolePages)
    {
        Require(pages>HoleBefore+1 && pages<=1024,"bounded hole sample");
        var fixture=new VolumeTransaction(4,[new(2,HoleFile,ExistingBody(23,Bs))]);
        var data=fixture.Snapshot(PublicationStage.Clean);
        var source=new ExistingVolume(data);
        ulong root=source.Volume.RootId;
        int block=source.Metadata.Single(i=>ReadUInt64LittleEndian(data.AsSpan(i*Bs+8))==root);
        var rows=source.Catalog.Records.ToList();
        var old=rows.Single(r=>ExistingKey(r)==((3UL<<60)|16));
        var value=new byte[old.Value.Length+12];
        old.Value.AsSpan(0,104).CopyTo(value);
        old.Value.AsSpan(104).CopyTo(value.AsSpan(108));
        WriteUInt64LittleEndian(value.AsSpan(48),0x8200);
        WriteUInt16LittleEndian(value.AsSpan(92),3);
        WriteUInt16LittleEndian(value.AsSpan(94),checked((ushort)(value.Length-108)));
        value[104]=13;value[105]=0x28;value[106]=8;
        WriteUInt64LittleEndian(value.AsSpan(^48),(ulong)pages*Bs-13);
        WriteUInt64LittleEndian(value.AsSpan(^40),(ulong)pages*Bs);
        WriteUInt64LittleEndian(value.AsSpan(^8),(ulong)(pages-1)*Bs);
        alter?.Invoke(value);
        rows[rows.IndexOf(old)]=old with{Value=value};

        var extent=rows.Single(r=>ExistingKey(r)==((8UL<<60)|16));
        WriteUInt64LittleEndian(extent.Key.AsSpan(8),HoleBefore*Bs);
        void Hole(int first,int count)
        {
            var key=extent.Key.ToArray();
            WriteUInt64LittleEndian(key.AsSpan(8),(ulong)first*Bs);
            var hole=new byte[24];
            WriteUInt64LittleEndian(hole,(ulong)count*Bs);
            rows.Add(new(key,hole));
        }
        Hole(0,HoleBefore);
        Hole(HoleBefore+1,pages-HoleBefore-1);
        var tree=ImageTree.Plan(ImageTreeKind.Catalog,rows,source.Catalog.LongestKey,
            source.Catalog.LongestValue,names:source.Names);
        Require(source.CatalogPages==1 && tree.PageCount==1,"single sparse file leaf");
        tree.Encode(source.Checkpoint.Xid,[root])[root].CopyTo(data,block*Bs);
        return data;
    }

    static byte[] HoleBody(int pages=HolePages)
    {
        var bytes=new byte[pages*Bs-13];
        ExistingBody(23,Bs).CopyTo(bytes,HoleBefore*Bs);
        return bytes;
    }

    public static void ExistingHoles()
    {
        Require(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"offline hole test");
        int before=count;
        using var folder=new InputPath(ExistingScratch("holes-"));
        string Save(string name,byte[] data)
        {
            string path=Path.Combine(folder.Folder,name+".apfs");
            WriteSeed(path,data);
            return CopyHash(path);
        }
        var data=HoleSource();
        var body=HoleBody();
        var source=new ExistingVolume(data);
        Require(source.DataPages==1 && Contents(source.View,HoleFile).SequenceEqual(body),"sparse input");
        var digests=new List<string>{Save("source",data)};
        var file=new ExistingVolume.Location(16,2,HoleFile);
        void Commit(string tag,Revision edit,byte[]? expected,int pages,int payload,int retired,
            string name=HoleFile)
        {
            var transaction=new Revision.Publication(edit);
            Require(edit.PayloadPages.Length==payload && edit.RetiredData.Length==retired &&
                edit.PayloadPages.All(p=>p>0) && edit.RetiredData.All(p=>p>0) &&
                transaction.Verified.DataPages==pages,"physical pages for "+tag);
            foreach(var stage in Enum.GetValues<PublicationStage>())
            {
                var bytes=transaction.Snapshot(stage);
                using var buffer=new BufferSource(bytes);
                var tree=Open(buffer);
                bool final=stage>=PublicationStage.Checkpoint;
                if(!final)Require(Contents(tree,HoleFile).SequenceEqual(body),"old content for "+tag);
                else if(expected==null)Require(tree.Find(HoleFile)==null,"deleted sparse file");
                else Require(tree.Find(name)?.ObjectId==16 && Contents(tree,name).SequenceEqual(expected) &&
                    (name==HoleFile || tree.Find(HoleFile)==null),"final content for "+tag);
                if(stage!=PublicationStage.Clean)continue;
                var box=new Container(buffer);
                var prior=box.Inspect(box.Checkpoints[1]);
                Require(Contents(prior.Read(prior.Volumes.Single()),HoleFile).SequenceEqual(body),
                    "retained sparse stream for "+tag);
                digests.Add(Save(tag,bytes));
            }
        }

        byte[] patched=body.ToArray();
        byte[] change=[73,74,75];
        change.CopyTo(patched,5*Bs-1);
        Commit("patch",Revision.Patch(source,16,5*Bs-1,change,ExistingStamp),patched,3,2,0);
        Commit("zero",Revision.Patch(source,16,HoleLength-1,[0],ExistingStamp),body,1,0,0);
        byte[] span=body.ToArray(),replacement=ExistingBody(47,Bs+2);
        replacement.CopyTo(span,HoleBefore*Bs-1);
        Commit("span",Revision.Patch(source,16,HoleBefore*Bs-1,replacement,ExistingStamp),span,3,3,1);
        byte[] dense=ExistingBody(51,HoleLength);
        Commit("dense",new(source,16,dense,ExistingStamp),dense,HolePages,HolePages,1);
        byte[] trim=body[..(2*Bs+31)];
        Commit("trim",new(source,16,trim,ExistingStamp),trim,0,0,1);
        Commit("empty",new(source,16,[],ExistingStamp),[],0,0,1);
        Commit("moved",Revision.Move(source,file,2,"a.bin",ExistingStamp),body,1,0,0,"a.bin");
        Commit("deleted",Revision.Delete(source,file,ExistingStamp),null,0,0,1);

        void Deny(Action<byte[]> alter)=>Reject<InvalidDataException>(()=>
            Revision.Patch(new(HoleSource(alter)),16,4,[5],ExistingStamp),"malformed sparse inode");
        Deny(value=>value[105]=32);
        Deny(value=>WriteUInt64LittleEndian(value.AsSpan(48),0x8000));
        Deny(value=>WriteUInt64LittleEndian(value.AsSpan(^8),(HolePages-2)*Bs));
        Deny(value=>WriteUInt64LittleEndian(value.AsSpan(^8),1));
        Deny(value=>WriteUInt64LittleEndian(value.AsSpan(^8),0));
        Require(CopyHash(Path.Combine(folder.Folder,"source.apfs"))==digests[0] &&
            data.SequenceEqual(HoleSource()) && digests.Count==9,"unchanged sparse input");
        Console.WriteLine($"HOLES  {Path.GetFileName(folder.Folder)} {string.Join(' ',digests)}");
        Console.WriteLine($"PASS  {count-before} native hole checks");
    }
}
