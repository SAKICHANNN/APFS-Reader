using Apfs.Reader.Images;
using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Transactions;

internal sealed partial class ReopenSource
{
    const int Block=4096;
    const ulong Mask=(1UL<<60)-1;
    static ulong Word(byte[] page,int offset)=>ReadUInt64LittleEndian(page.AsSpan(offset));

    // The data slot is derived only from the independently supplied size
    // and generation, never from block addresses in the selected image.
    (int Start,int Width,int Snapshot,int Descriptor) Geometry()
    {
        int mib=checked((int)(proof.Bytes>>20));
        if(mib<=128)
        {
            var g=SingleChunkLayout.For(mib);
            int width=VolumeTransaction.PayloadPages(mib)+16;
            return (g.First+(proof.Xid-2)%6*width,width,g.Snapshot,g.Map(proof.Xid)+1);
        }
        var chunks=ChunkLayout.For(mib);
        return (chunks.VolumeStart(proof.Xid),chunks.VolumeWidth,chunks.Snapshot,chunks.Nx(proof.Xid));
    }

    ulong InspectLayout(CancellationToken cancel)
    {
        var (start,width,snapshot,descriptor)=Geometry();
        var cp=Selection.Checkpoint;
        var v=Catalog.Volume;
        Need(cp.Block==descriptor && v.SnapshotTree==snapshot && v.Block>=start+4 && v.Block+3<=start+width &&
            v.ObjectMap==v.Block-1 && cp.ObjectMap==v.Block+2 && v.AllocatedBlocks==(ulong)(v.Block-start+1),
            "unexpected volume slot or metadata positions");
        byte[] Page(long block)
        {
            cancel.ThrowIfCancellationRequested();
            var page=new byte[Block];
            volumeData.Read(checked(block*Block),page);
            Need(Bytes.Valid(page),"invalid metadata page");
            return page;
        }
        var primary=Page(0);
        var selected=Page(descriptor);
        Need(Word(primary,16)==cp.Xid && Word(primary,96)==cp.Xid+1 &&
            primary.AsSpan(8,976).SequenceEqual(selected.AsSpan(8,976)) &&
            primary.AsSpan(992).SequenceEqual(selected.AsSpan(992)) &&
            Word(selected,984)<ulong.MaxValue && Word(primary,984)==Word(selected,984)+1,
            "clean block zero does not match the latest checkpoint");
        var header=Page(v.Block);
        var root=FreshWorkspace.Describe(Catalog.Root);
        ulong modified=Word(header,256),next=Word(header,176);
        Need(root is {Id:2,Parent:1,Name:"",Folder:true} && root.Created==root.Accessed &&
            root.Modified==root.Changed && root.Modified>=root.Created && root.Modified<=modified &&
            modified<=long.MaxValue-2 && Word(header,304)==root.Created && Word(header,312)==1 &&
            Word(header,352)==modified+1 && Word(header,360)==cp.Xid && Word(header,64)==modified+2 &&
            Bytes.CString(header.AsSpan(272,32))=="APFS Reader image lab" &&
            Bytes.CString(header.AsSpan(320,32))=="APFS Reader" && next is >=16 and <=Mask,
            "wrong publication type or root metadata");
        Need(entries.All(entry=>entry.Id<next),"file ID above the allocation high water mark");
        var items=entries.Select(row=>new FreshItem(row.Id,row.Parent,row.Name,row.Read==null,row.Length,
            row.Created,row.Modified,row.Changed,row.Accessed)).ToArray();
        var recipe=Canonical(items,start,root);
        int cursor=start+checked((int)recipe.DataBlocks);
        var stats=Catalog.Stats;
        Need(cursor+items.Length<=start+width-16,"over quota");
        // Compare every byte of the expected current directory and physical
        // reference trees, including private-dir, xfields and hidden records.
        var catalog=ImageTree.Plan(ImageTreeKind.Catalog,recipe.Records);
        var refs=ImageTree.Plan(ImageTreeKind.ExtentRef,recipe.Extents);
        ulong high=Word(primary,88);
        Need(high>=1030+(ulong)catalog.PageCount-1 && catalog.PageCount==stats.TreePages &&
            stats.Mappings==stats.TreePages && cursor+catalog.PageCount==v.ExtentTree &&
            v.ExtentTree+refs.PageCount+stats.IndexPages==v.ObjectMap,"wrong catalog bounds");
        void Compare(ImageTree tree,ulong[] ids)
        {
            var expected=tree.Encode(cp.Xid,ids);
            foreach(ulong id in ids)
                Need(Page(cursor++).AsSpan().SequenceEqual(expected[id]),"noncanonical tree record");
        }
        Compare(catalog,Enumerable.Range(0,catalog.PageCount).Select(i=>i==0?1027UL:high-(ulong)(catalog.PageCount-i)).ToArray());
        Compare(refs,Enumerable.Range(cursor,refs.PageCount).Select(i=>(ulong)i).ToArray());
        return modified; // Preserve the exact checked APSB nanoseconds.
    }

    // FreshCatalog takes dense IDs. Restore the independently seen original
    // IDs after planning, including the private stream and extent owners.
    static FreshCatalog Canonical(FreshItem[] items,int first,FreshItem root)
    {
        var ranks=items.Select((item,i)=>(item.Id,Rank:16UL+(ulong)i)).ToDictionary(x=>x.Id,x=>x.Rank);
        var dense=items.Select(item=>item with{Id=ranks[item.Id],Parent=item.Parent==2?2:ranks[item.Parent]});
        var recipe=FreshCatalog.Build(dense,(ulong)first,root.Created);
        ulong Id(ulong rank)=>rank<16?rank:items[checked((int)(rank-16))].Id;
        void Restore(byte[] bytes,int at)=>WriteUInt64LittleEndian(bytes.AsSpan(at),Id(Word(bytes,at)));
        foreach(var row in recipe.Records)
        {
            ulong tag=Word(row.Key,0);
            ulong id=Id(tag&Mask);
            WriteUInt64LittleEndian(row.Key,(tag&~Mask)|id);
            if(tag>>60==3)
            {
                Restore(row.Value,0);
                Restore(row.Value,8);
                if(id==2)
                {
                    WriteUInt64LittleEndian(row.Value.AsSpan(24),root.Modified);
                    WriteUInt64LittleEndian(row.Value.AsSpan(32),root.Changed);
                }
            }
            else if(tag>>60==9)Restore(row.Value,0);
        }
        foreach(var row in recipe.Extents)Restore(row.Value,8);
        return recipe;
    }
}
