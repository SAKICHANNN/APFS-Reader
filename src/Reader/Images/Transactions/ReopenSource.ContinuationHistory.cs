using Apfs.Core;
using Apfs.Reader.Images;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Transactions;

internal sealed partial class ReopenSource
{
    // The image is already pinned and independently authenticated by Open.
    // Recover only inputs to the native writer. Recompute every allocation,
    // ID high water mark, retirement, counter and checksum from the blank.
    // The caller must still compare every reconstructed byte to this lease.
    VolumeTransaction ReplayPredecessor(VolumeOrigin origin,VolumeRevision[] latest,CancellationToken cancel)
    {
        if(proof.Xid==2)return VolumeTransaction.StartVolume(origin,latest,publicationTime);
        var box=new Container(file,cancel);
        var g=SingleChunkLayout.For(origin.MiB);
        Need(box.Log.IsEmpty && box.BlockSize==Block && box.Uuid==origin.Container &&
            box.Capacity==proof.Bytes && box.Latest.Xid==(ulong)proof.Xid && box.Checkpoints.Count==3,
            "unexpected history window");
        VolumeTransaction? prior=null;
        for(int xid=2;xid<proof.Xid;xid++)
        {
            cancel.ThrowIfCancellationRequested();
            int age=proof.Xid-xid;
            int width=VolumeTransaction.PayloadPages(origin.MiB)+16;
            int start=checked(g.First+(xid-2)*width),limit=checked(start+width);
            Need(g.InMainArea(start,width),"history slot outside the native layout");
            Catalog history;
            if(age<box.Checkpoints.Count)
            {
                var cp=box.Checkpoints[age];
                Need(cp.Xid==(ulong)xid && cp.Block==g.Map(xid)+1 && cp.VolumeIds is [1026],
                    "unexpected historical checkpoint");
                var view=box.Inspect(cp,cancel);
                Need(view.Historical && view.Log.IsEmpty && view.Volumes.Count==1,
                    "missing historical volume");
                history=view.Read(view.Volumes.Single(),cancel);
                Need(view.CheckSpace(history,cancel) is
                    {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} review &&
                    review.Checkpoint==cp.Xid,"inconsistent historical allocation");
            }
            else history=ReadRetiredSlot(g,xid,start,limit,cancel);

            var v=history.Volume;
            Need(history.Historical && !history.Partial && history.Log.IsEmpty &&
                history.Allocations is {Complete:true,Conflicts:0,Shared:0,Unchecked:0} &&
                WorkspaceProjection.Matches(origin,box,history) && v.Xid==(ulong)xid &&
                v.Block>=start+4 && v.Block+3<=limit && v.AllocatedBlocks==(ulong)(v.Block-start+1),
                "historical volume identity or allocation");
            var header=new byte[Block];
            file.Read(v.Block*Block,header);
            Need(Bytes.Valid(header) && Word(header,16)==(ulong)xid,"historical volume header");
            var rows=ReadRevision(history,origin.MiB,cancel);
            ulong modified=Word(header,256); // Exact APSB nanoseconds, including sub-tick remainders.
            prior=prior==null?VolumeTransaction.StartVolume(origin,rows,modified):prior.Next(rows,modified);
            Need(prior.Generation==xid && prior.NextObjectId==Word(header,176),"historical inode high water");
        }
        cancel.ThrowIfCancellationRequested();
        return prior!.Next(latest,publicationTime);
    }

    static VolumeRevision[] ReadRevision(Catalog history,int mib,CancellationToken cancel)
    {
        history.Verify(true,cancel);
        var rows=new List<VolumeRevision>();
        int remaining=VolumeTransaction.PayloadPages(mib);
        foreach(var entry in history.Root.Descendants())
        {
            cancel.ThrowIfCancellationRequested();
            var item=FreshWorkspace.Describe(entry);
            Need(rows.Count<1536 && remaining>=1 && item.Length>=0 && item.Length<=(long)(remaining-1)*Block,
                "historical namespace exceeds the native slot");
            remaining-=1+checked((int)((item.Length+Block-1)/Block));
            byte[]? body=null;
            if(!item.Folder)
            {
                Need(item.Length==0?entry.Data is Inline && entry.Allocation==AllocationCheck.NoExternalData:
                    entry.Allocation==AllocationCheck.Matched && entry.Data is ExtentData {Parts:[var run]} &&
                    run.Logical==0 && run.Physical>0 && run.Count==(item.Length+Block-1)/Block*Block,
                    "noncanonical historical file");
                body=new byte[checked((int)item.Length)];
                for(int at=0;at<body.Length;at+=65536)
                {
                    cancel.ThrowIfCancellationRequested();
                    history.ReadCancellable(entry,at,body.AsSpan(at,Math.Min(65536,body.Length-at)),cancel);
                }
            }
            rows.Add(new(item.Id,item.Parent,item.Name,body,item.Created,item.Modified,item.Changed,item.Accessed));
        }
        history.Verify(true,cancel);
        return rows.ToArray();
    }

    // Descriptor retirement clears the old NX and reuses the CIB. Before
    // the first main-slot wrap, the old catalog and payload still occupy
    // their original fixed slot. No old free-list entry supplies an address.
    // A slot can only supply an untrusted replay proposal, never a selectable
    // checkpoint, a writable image, or authority to reuse a single block.
    Catalog ReadRetiredSlot(SingleChunkLayout g,int xid,int start,int limit,CancellationToken cancel)=>
        ReadRetiredSlot(g.Blocks,g.Snapshot,xid,start,limit,cancel);

    Catalog ReadRetiredSlot(int blockCount,int snapshot,int xid,int start,int limit,CancellationToken cancel)
    {
        Need(blockCount*(long)Block==file.Length && start>snapshot && snapshot>0 && limit<=blockCount &&
            start<=limit-7 && xid>=2,"invalid retired volume range");
        var slot=new HistoricalSlot(file,start,limit);
        VolumeHeader? header=null;
        // A retired slot can now be over 160 MiB. Keep lookups bounded to
        // one such slot and scan in windows, including the final legal header.
        const int batch=256;
        var buffer=new byte[Math.Min(limit-start-6,batch)*Block];
        try
        {
            for(int first=start+4;first+3<=limit;first+=batch)
            {
                cancel.ThrowIfCancellationRequested();
                int pages=Math.Min(limit-first-2,batch);
                slot.Read((long)first*Block,buffer.AsSpan(0,pages*Block));
                for(int i=0;i<pages;i++)
                {
                    var page=buffer.AsSpan(i*Block,Block);
                    if(!page.Slice(32,4).SequenceEqual("APSB"u8) ||
                        ReadUInt64LittleEndian(page[8..])!=1026 ||
                        ReadUInt64LittleEndian(page[16..])!=(ulong)xid || !Bytes.Valid(page))continue;
                    Need(header==null,"ambiguous retired volume header");
                    Blocks.Verify(page,13,(ulong)xid,1026);
                    header=VolumeHeader.Parse(page.ToArray(),first+i);
                }
            }
        }
        finally{Array.Clear(buffer);}
        if(header is not {RootId:1027,Flags:1,Incompatible:8,Role:0,Unsupported:null,Snapshots:0,
            QuotaBlocks:0,ReservedBlocks:0,SnapshotTreeType:0x40000002,ExtentTreeType:0x40000002} v ||
            v.GroupId!=Guid.Empty || v.Uuid!=proof.VolumeId || v.Name!=proof.Label ||
            v.ObjectMap!=v.Block-1 || v.ExtentTree<=start || v.ExtentTree>=v.ObjectMap-1 ||
            v.SnapshotTree!=snapshot || v.AllocatedBlocks!=(ulong)(v.Block-start+1))
            throw new InvalidDataException("无法从保留的旧数据区完整核对历史卷。");
        var blocks=new Blocks(slot,Block,blockCount);
        var log=new ScanLog();
        var map=new ObjectMap(blocks,v.ObjectMap,v.Xid,log,cancel,null);
        var refs=PhysicalIndex.Open(blocks,v,log,cancel,null);
        return FileTree.Read(blocks,map,v,log,cancel,null,true,VerifyLease,refs);

        void VerifyLease(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Need(!disposed && file.SameFile,"lease changed during history replay");
        }
    }

    // Keep APFS logical offsets but deny reads outside this one slot,
    // even when a formerly live object has a valid checksum and a bad pointer.
    sealed class HistoricalSlot(ISource source,int start,int limit):ISource
    {
        public long Length=>source.Length;
        public void Read(long offset,Span<byte> destination)
        {
            Need(offset>=(long)start*Block && offset<=(long)limit*Block-destination.Length,
                "retired object outside its fixed slot");
            source.Read(offset,destination);
        }
        public void Dispose(){}
    }
}
