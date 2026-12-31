using Apfs.Core;
using Apfs.Reader.Images;
using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void CheckRetainedOwnership()
    {
        const int B=4096;
        var body=ExistingBody(12,3*B);
        var seed=new VolumeTransaction(4,[new(2,"a",body),new(2,"b",[8,9])]);
        var prior=seed.Snapshot(PublicationStage.Clean);
        body[B]^=1;
        var edit=new ExistingVolume.Revision(new(prior),16,body,ExistingStamp);
        var change=new ExistingVolume.Revision.Publication(edit);
        var next=change.Verified;
        var valid=change.Snapshot(PublicationStage.Clean);
        ulong root=next.Volume.RootId;
        int block=next.Metadata.Single(i=>ReadUInt64LittleEndian(valid.AsSpan(i*B+8))==root);
        ulong references=(ulong)next.Volume.ExtentTree;
        Require(next.CatalogPages==1 && next.References.PageCount==1 && change.Pages(PublicationStage.Payload).Length==1,
            "one changed page with two retained neighbors");

        foreach(bool transfer in new[]{true,false})
        {
            var corrupt=valid.ToArray();
            void Replace(ImageTree tree,ulong oid,int target)
            {
                var content=tree.Encode(next.Checkpoint.Xid,[oid]);
                content[oid].CopyTo(corrupt,target*B);
            }
            var rows=next.Catalog.Records;
            var left=rows.Single(r=>ExistingKey(r)==0x8000000000000010 && ReadUInt64LittleEndian(r.Key.AsSpan(8))==0);
            var right=transfer?rows.Single(r=>ExistingKey(r)==0x8000000000000011):
                rows.Single(r=>ExistingKey(r)==0x8000000000000010 && ReadUInt64LittleEndian(r.Key.AsSpan(8))==2*B);
            ulong a=ReadUInt64LittleEndian(left.Value.AsSpan(8));
            ulong b=ReadUInt64LittleEndian(right.Value.AsSpan(8));
            WriteUInt64LittleEndian(left.Value.AsSpan(8),b);
            WriteUInt64LittleEndian(right.Value.AsSpan(8),a);
            Replace(ImageTree.Plan(ImageTreeKind.Catalog,rows,next.Catalog.LongestKey,next.Catalog.LongestValue,
                names:next.Names),root,block);
            if(transfer)
            {
                var refs=next.References.Records;
                void Set(ulong start,ulong owner)=>WriteUInt64LittleEndian(
                    refs.Single(r=>ExistingKey(r)==((2UL<<60)|start)).Value.AsSpan(8),owner);
                Set(a,17);Set(b,16);
                Replace(ImageTree.Plan(ImageTreeKind.ExtentRef,refs,next.References.LongestKey,
                    next.References.LongestValue),references,(int)references);
            }

            using var file=new BufferSource(corrupt);
            var box=new Container(file);
            foreach(var cp in box.Checkpoints.Take(2))
            {
                var view=box.Inspect(cp);
                var tree=view.Read(view.Volumes.Single());
                Require(tree.Allocations is {Complete:true,Conflicts:0,Shared:0} &&
                    view.CheckSpace(tree) is {Complete:true,Consistent:true},"each checkpoint balances in isolation");
            }
            Reject<InvalidDataException>(()=>new ExistingVolume(corrupt),
                transfer?"retained page moved to another file":"retained page moved to another logical offset");
        }
    }
}
