using Apfs.Core;
using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

internal sealed partial class ReopenSource
{
    // A fixed-slot replay never imports allocation decisions from disk.
    // Historical catalogs only propose rows. Rebuild from a fresh blank and
    // compare the entire result, including padding and unreferenced pages.
    internal sealed class ChunkContinuation:IDisposable
    {
        internal ReopenSource Lease {get;}
        internal ReopenReceipt Receipt=>Lease.proof;
        internal ChunkVolume Previous {get;}
        internal string? InputHistoryKey {get;}

        ChunkContinuation(ReopenSource lease,ChunkVolume previous,string? key)
        {
            Lease=lease;
            Previous=previous;
            InputHistoryKey=key;
        }

        internal static ChunkContinuation Open(ReopenSource source,string? key,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(source.disposed,source);
            var p=source.proof;
            Need(ChunkVolume.SupportsHistory(p.Bytes) && (key==null?
                p.Xid is >=2 and <=ChunkLayout.VolumeSlots+1:
                ChunkVolume.MatchesHistoryKey(key,p.Xid,p.Bytes,p.Sha256)),
                "多块组镜像的大小、检查点、成品摘要或接续凭据不匹配。");
            source.Verify(cancel);
            var previous=key==null?source.ReplayChunks(cancel):source.AnchorChunks(key,cancel);
            try
            {
                Need(previous.Xid==p.Xid && previous.Modified==source.publicationTime &&
                    previous.View.Sha256(cancel).Equals(p.Sha256,StringComparison.OrdinalIgnoreCase),
                    "multi-chunk history does not reproduce the complete image");
                Need(previous.Verify(source.file,cancel:cancel)==previous.Verification,
                    "multi-chunk allocation or history disagrees with the replay");
                source.Verify(cancel);
                return new(source,previous,key);
            }
            catch{previous.Dispose();throw;}
        }
        public void Dispose()=>Previous.Dispose();
    }

    internal ChunkContinuation PrepareChunks(string? key=null,CancellationToken cancel=default)=>
        ChunkContinuation.Open(this,key,cancel);

    internal ChunkPageExtent ChunkBacking(ReopenReceipt expected)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        Healthy();
        Need(proof.Disk==null && proof==expected && file.SameFile && file.Length==proof.Bytes &&
            ChunkVolume.SupportsHistory(proof.Bytes),"multi-chunk backing changed");
        return new(0,proof.Bytes,new HistoricalPayload(this,0,proof.Bytes).Read);
    }

    ChunkVolume AnchorChunks(string key,CancellationToken cancel)
    {
        var g=ChunkLayout.For((int)(proof.Bytes>>20));
        var box=new Container(file,cancel);
        CheckChunkBox(box);
        ulong created=Catalog.Root.Inode!.Created.Word;
        var rows=new ChunkRevision[ChunkLayout.VolumeSlots];
        for(int i=0;i<rows.Length;i++)
        {
            cancel.ThrowIfCancellationRequested();
            rows[i]=ChunkRevisionAt(box,g,proof.Xid-(rows.Length-1-i),created,cancel);
        }
        return ChunkVolume.FromAnchor(this,proof,key,rows,cancel);
    }

    ChunkVolume ReplayChunks(CancellationToken cancel)
    {
        int mib=checked((int)(proof.Bytes>>20));
        ulong created=Catalog.Root.Inode!.Created.Word;
        var box=new Container(file,cancel);
        CheckChunkBox(box);
        var prior=ChunkVolume.Create(mib,proof.ContainerId,proof.VolumeId,proof.Label,created,cancel);
        try
        {
            for(int xid=2;xid<=proof.Xid;xid++)
            {
                cancel.ThrowIfCancellationRequested();
                var proposal=ChunkRevisionAt(box,prior.Layout,xid,created,cancel);
                var next=prior.Next(proposal.Modified,proposal.Rows,cancel:cancel);
                prior.Dispose();
                prior=next;
                Need(next.Xid==xid && next.NextObjectId==proposal.Next,"multi-chunk replay high water");
            }
            return prior;
        }
        catch{prior.Dispose();throw;}
    }

    void CheckChunkBox(Container box)=>Need(box.Log.IsEmpty && box.BlockSize==Block &&
        box.Uuid==proof.ContainerId && box.Capacity==proof.Bytes && Sequential(box,proof.Xid),
        "unexpected multi-chunk history window");

    internal sealed record ChunkRevision(ChunkItem[] Rows,int Header,int TreePages,ulong RootChanged,
        ulong Modified,ulong Next);

    ChunkRevision ChunkRevisionAt(Container box,ChunkLayout g,int xid,ulong created,CancellationToken cancel)
    {
        int age=proof.Xid-xid;
        Need(xid>=2 && age is >=0 and <ChunkLayout.VolumeSlots &&
            g.Length==proof.Bytes,"multi-chunk history index");
        int first=g.VolumeStart(xid),limit=first+g.VolumeWidth;
        Need(g.InMainArea(first,g.VolumeWidth),"multi-chunk history outside bounded region");
        Catalog tree;
        if(age>=ChunkLayout.Retained)
            tree=ReadRetiredSlot(g.Blocks,g.Snapshot,xid,first,limit,cancel);
        else
        {
            var cp=box.Checkpoints[age];
            Need(cp.Xid==(ulong)xid && cp.Block==g.Nx(xid) && cp.VolumeIds is [1026],
                "unexpected multi-chunk checkpoint");
            var view=box.Inspect(cp,cancel);
            Need(view.Historical==(age!=0) && view.Log.IsEmpty && view.Volumes.Count==1,
                "wrong multi-chunk volume selection");
            tree=view.Read(view.Volumes.Single(),cancel);
            Need(view.CheckSpace(tree,cancel) is
                {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} space &&
                space.Checkpoint==cp.Xid && tree.Volume.Block+2==cp.ObjectMap,
                "multi-chunk checkpoint allocation");
            if(age==0)WorkspaceProjection.Healthy(tree,cp.Xid);
        }
        var v=tree.Volume;
        var root=FreshWorkspace.Describe(tree.Root);
        Need(tree.Historical==(age!=0) && !tree.Partial && tree.Log.IsEmpty &&
            tree.Allocations is {Complete:true,Conflicts:0,Shared:0,Unchecked:0} &&
            v.Uuid==proof.VolumeId && v.Name==proof.Label && v.Xid==(ulong)xid &&
            v.Block>=first+4 && v.Block+3<=limit && v.AllocatedBlocks==(ulong)(v.Block-first+1) &&
            v.ObjectMap==v.Block-1 && v.SnapshotTree==g.Snapshot &&
            root is {Id:2,Parent:1,Name:"",Folder:true} && root.Created==created && root.Accessed==created &&
            root.Modified==root.Changed && root.Modified>=created,
            "multi-chunk revision identity or bounds");
        var header=new byte[Block];
        file.Read(v.Block*Block,header);
        Need(Bytes.Valid(header) && Word(header,16)==(ulong)xid,"multi-chunk volume header");
        var rows=HistoricalItems(tree,g,first,cancel);
        return new(rows,checked((int)v.Block),checked((int)tree.Stats.TreePages),root.Modified,
            Word(header,256),Word(header,176));
    }

    ChunkItem[] HistoricalItems(Catalog history,ChunkLayout g,int first,CancellationToken cancel)
    {
        history.Verify(true,cancel);
        var rows=new List<ChunkItem>();
        int remaining=g.VolumeWidth-16,cursor=first;
        foreach(var e in history.Root.Descendants().OrderBy(e=>e.ObjectId))
        {
            cancel.ThrowIfCancellationRequested();
            var item=FreshWorkspace.Describe(e);
            Need(rows.Count<1536 && remaining>=1 && item.Length>=0 && item.Length<=(long)(remaining-1)*Block,
                "multi-chunk historical file outside the data budget");
            int pages=checked((int)((item.Length+Block-1)/Block));
            remaining-=1+pages;
            ChunkPageRead? read=null;
            if(!item.Folder)
            {
                long offset=g.Offset(cursor);
                Need(item.Length==0?e.Data is Inline && e.Allocation==AllocationCheck.NoExternalData:
                    e.Allocation==AllocationCheck.Matched && e.Data is ExtentData {Parts:[var run]} &&
                    run.Logical==0 && run.Physical==offset && run.Count==(long)pages*Block,
                    "noncanonical multi-chunk extent");
                read=new HistoricalPayload(this,offset,item.Length).Read;
            }
            rows.Add(new(item.Id,item.Parent,item.Name,item.Length,read,
                item.Created,item.Modified,item.Changed,item.Accessed));
            cursor+=pages;
        }
        history.Verify(true,cancel);
        return rows.ToArray();
    }

    // Only immutable, lease-bound data extents are retained across revisions.
    // Do not keep the old catalogs or the opening token alive in each body.
    sealed class HistoricalPayload(ReopenSource lease,long start,long length)
    {
        internal int Read(long offset,Span<byte> destination)
        {
            try
            {
                ObjectDisposedException.ThrowIf(lease.disposed,lease);
                Need(offset>=0 && offset<=length-destination.Length,"historical extent position");
                lease.file.Read(checked(start+offset),destination);
                return destination.Length;
            }
            catch{destination.Clear();throw;}
        }
    }
}
