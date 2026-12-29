using Apfs.Core;
using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

internal sealed partial class ReopenSource
{
    VolumeTransaction AnchoredPredecessor(VolumeOrigin origin,VolumeRevision[] latest,
        string trustedKey,CancellationToken cancel)
    {
        // A candidate key cannot select an object or influence any read
        // address. The three live views and two retired main slots are
        // located independently from the authenticated generation and size.
        var box=new Container(file,cancel);
        var g=SingleChunkLayout.For(origin.MiB);
        Need(box.Log.IsEmpty && box.BlockSize==Block && box.Uuid==origin.Container &&
            box.Capacity==proof.Bytes && box.Latest.Xid==(ulong)proof.Xid && box.Checkpoints.Count==3,
            "unexpected anchored checkpoint window");
        var revisions=new VolumeTransaction.AnchorRevision[5];
        for(int i=0;i<revisions.Length;i++)
        {
            cancel.ThrowIfCancellationRequested();
            int age=4-i,xid=proof.Xid-age;
            var (start,limit)=VolumeTransaction.AnchorSlot(g,xid);
            Catalog catalog;
            if(age>=3)catalog=ReadRetiredSlot(g,xid,start,limit,cancel);
            else
            {
                var cp=box.Checkpoints[age];
                Need(cp.Xid==(ulong)xid && cp.Block==g.Map(xid)+1 && cp.VolumeIds is [1026],
                    "unexpected live descriptor");
                var view=box.Inspect(cp,cancel);
                Need(view.Historical==(age!=0) && view.Log.IsEmpty && view.Volumes.Count==1,
                    "wrong anchored checkpoint selection");
                catalog=view.Read(view.Volumes.Single(),cancel);
                Need(view.CheckSpace(catalog,cancel) is
                    {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} space &&
                    space.Checkpoint==cp.Xid && catalog.Volume.Block+2==cp.ObjectMap,
                    "wrong anchored checkpoint allocation");
                if(age==0)WorkspaceProjection.Healthy(catalog,cp.Xid);
            }
            var v=catalog.Volume;
            var root=FreshWorkspace.Describe(catalog.Root);
            Need(!catalog.Partial && catalog.Log.IsEmpty && catalog.Historical==(age!=0) &&
                catalog.Allocations is {Complete:true,Conflicts:0,Shared:0,Unchecked:0} &&
                WorkspaceProjection.Matches(origin,box,catalog) && v.Xid==(ulong)xid &&
                v.Block>=start+4 && v.Block+3<=limit && v.AllocatedBlocks==(ulong)(v.Block-start+1) &&
                root is {Id:2,Parent:1,Name:"",Folder:true} && root.Created==root.Accessed &&
                root.Modified==root.Changed && root.Modified>=root.Created,
                "anchored history identity or geometry");
            var rows=age==0?latest:ReadRevision(catalog,origin.MiB,cancel);
            revisions[i]=new(rows,checked((int)v.Block),checked((int)catalog.Stats.TreePages),root.Modified);
        }
        cancel.ThrowIfCancellationRequested();
        var prior=VolumeTransaction.FromAnchor(this,origin,proof,trustedKey,revisions,cancel);
        Need(prior.Modified==publicationTime,"anchored volume publication time");
        return prior;
    }

    // Retain the Open admission boundary even for an internal caller of
    // FromAnchor. No general ISource, raw file handle or path can stand in.
    internal void ReadAnchorImage(Span<byte> disk,ReopenReceipt expected,CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        Healthy();
        Need(expected==proof && disk.Length==proof.Bytes && file.SameFile,"anchor source changed");
        for(int at=0;at<disk.Length;at+=1<<20)
        {
            cancel.ThrowIfCancellationRequested();
            file.Read(at,disk.Slice(at,1<<20));
        }
        Need(file.SameFile,"anchor source changed");
        cancel.ThrowIfCancellationRequested();
    }
}
