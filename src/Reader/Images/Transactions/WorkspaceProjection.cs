using Apfs.Mount;
using Apfs.Core;
using Apfs.Reader.Images;
using Node=Apfs.Mount.WorkspaceTree.Node;

namespace Apfs.Reader.Transactions;

// Compares the committed manifest against the dispatched tree. No paths,
// file handles or device access are accepted from the caller here.
internal static class WorkspaceProjection
{
    static void Need(bool ok,string reason)
    {
        if(!ok)throw new InvalidDataException("APFS projection: "+reason);
    }

    internal static bool Matches(VolumeOrigin origin,Container box,Catalog catalog)=>
        box.Uuid==origin.Container && catalog.Volume.Uuid==origin.Volume && catalog.Volume.Name==origin.Label &&
        catalog.Root.Inode?.Created.Word==origin.Created;

    internal static void Healthy(Catalog c,ulong xid)
    {
        Need(!c.NeedsAttention && !c.Faulted && c.Snapshot==null && c.Volume.Snapshots==0 && c.Volume.Xid==xid &&
            c.VolumeSpace.Consistent && c.Allocations is {Complete:true,Conflicts:0,Unchecked:0} &&
            c.SpaceReview is {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} space &&
            space.Checkpoint==xid && c.Stats is {PathsToReview:0,DifferentLinkCounts:0,FoldersWithGaps:0,UnreachableFiles:0},
            "incomplete catalog or inconsistent allocation");
        Need(FreshWorkspace.Describe(c.Root).Id==2,"wrong root");
    }

    internal static bool Same(WorkspaceContent a,WorkspaceContent b)
    {
        if(a with{Data=null}!=b with{Data=null})return false;
        if(a.Data==null || b.Data==null)return a.Data==b.Data;
        return a.Data.Length==b.Data.Length && a.Data.SourceLimit==b.Data.SourceLimit &&
            a.Data.PageIndex.SequenceEqual(b.Data.PageIndex);
    }

    // Match actual dispatcher nodes to a separate replay of the same committed
    // manifest. A workspace key is not an APFS ID. In particular BFS source
    // order and the original on-volume inode order are independent.
    internal static List<Node> Compare(WorkspaceTree tree,WorkspaceTree saved,CancellationToken cancel,
        bool allowPending=false,bool allowSourcePending=false)
    {
        var result=new List<Node>();
        var queue=new Queue<(Node,Node)>();
        queue.Enqueue((tree.Root,saved.Root));
        while(queue.TryDequeue(out var pair))
        {
            cancel.ThrowIfCancellationRequested();
            var (a,b)=pair;
            Need(a.Key==b.Key && a.Key==a.Info.Key && a.Parent?.Key==b.Parent?.Key && a.Name==b.Name &&
                a.Folder==b.Folder && a.Children?.Count==b.Children?.Count &&
                // A Windows delete disposition is reversible until Cleanup.
                // During a file flush, save exactly the committed directory.
                // A pending deletion can never pass the final drain.
                (!a.DeletePending || allowPending && (a.Body.Source==null && a.Key>=WorkspaceTree.FirstNew ||
                    allowSourcePending && a.Body.Source!=null && a.Key>1 && a.Key<WorkspaceTree.FirstNew)) &&
                a.Body.Deleting==(a.DeletePending?1:0) && a.Body.Links==1 && b.Body.Links==1 &&
                a.Body.Source==b.Body.Source &&
                (b.Body.Source==null)==(b.Key>=WorkspaceTree.FirstNew) && Same(a.Info,b.Info),
                "pending, foreign, linked or uncommitted node");
            Need(b.Folder?(b.Info.Attributes&~WorkspaceTree.Archive)==WorkspaceTree.Directory:
                b.Info.Attributes is WorkspaceTree.Normal or WorkspaceTree.Archive,"unsupported Windows attributes");
            if(b.Children==null)continue;
            Need(b.Children.Count<=1536-result.Count,"too many entries");
            for(int i=0;i<b.Children.Count;i++)
            {
                var child=a.Children!.Values[i];
                var n=b.Children.Values[i];
                Need(child.Parent==a && a.Children.Keys[i]==child.Name && n.Name.Length<=120 &&
                    WorkspaceManifest.ValidName(n.Name) && n.Name.IsNormalized(),"alias, invalid name or parent");
                result.Add(n);
                queue.Enqueue((child,n));
            }
        }
        return result;
    }

    internal static ulong Time(ulong fileTime,InodeTime? original)
    {
        if(original is {} old && old.Utc is {} date && (ulong)date.ToFileTimeUtc()==fileTime)return old.Word;
        ulong epoch=(ulong)DateTime.UnixEpoch.ToFileTimeUtc();
        Need(fileTime>epoch && fileTime-epoch<=long.MaxValue/100,"unrepresentable timestamp");
        return (fileTime-epoch)*100;
    }

    internal static VolumeRevision[] Describe(WorkspaceTree saved,List<Node> nodes,
        IReadOnlyDictionary<ulong,ulong> ids,long remaining,CancellationToken cancel)
    {
        var entries=new List<VolumeRevision>(nodes.Count);
        foreach(var n in nodes)
        {
            cancel.ThrowIfCancellationRequested();
            byte[]? data=null;
            if(!n.Folder)
            {
                Need(n.Length>=0 && n.Length<=remaining,"payload exceeds image");
                remaining-=n.Length;
                data=new byte[(int)n.Length];
                for(int at=0;at<data.Length;at+=65536)
                {
                    cancel.ThrowIfCancellationRequested();
                    var part=data.AsSpan(at,Math.Min(data.Length-at,65536));
                    Need(saved.Read(n,at,part)==part.Length,"short workspace read");
                }
            }
            // As in FreshWorkspace, the writer owns root times. Preserve the
            // original nanosecond remainder on every unchanged non-root time.
            var old=n.Body.Source?.Inode;
            var i=n.Info;
            entries.Add(new(ids[n.Key],ids[n.Parent!.Key],n.Name,data,Time(i.Creation,old?.Created),
                Time(i.Write,old?.Modified),Time(i.Change,old?.Changed),Time(i.Access,old?.Accessed)));
        }
        return entries.ToArray();
    }

    sealed class Snapshot(byte[] bytes):ISource
    {
        public long Length=>bytes.Length;
        public void Read(long offset,Span<byte> destination)=>bytes.AsSpan(checked((int)offset),destination.Length).CopyTo(destination);
        public void Dispose(){}
    }

    internal static void Verify(VolumeTransaction result,VolumeRevision[] entries,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        using var source=new Snapshot(result.Snapshot(PublicationStage.Clean));
        var box=new Container(source,cancel);
        var view=box.OpenBest(cancel);
        var catalog=view.Read(view.Volumes.Single(),cancel);
        Need(Matches(result.Origin,box,catalog),"changed origin in rebuilt checkpoint");
        view.CheckSpace(catalog,cancel);
        Healthy(catalog,(ulong)result.Generation);
        var remaining=entries.ToDictionary(e=>e.Id);
        var bytes=new byte[65536];
        foreach(var e in catalog.Root.Descendants())
        {
            cancel.ThrowIfCancellationRequested();
            if(!remaining.Remove(e.ObjectId,out var row))throw new InvalidDataException("Unexpected output inode.");
            Need(FreshWorkspace.Describe(e)==new FreshItem(row.Id,row.Parent,row.Name,row.Data==null,row.Data?.Length??0,
                row.Created,row.Modified,row.Changed,row.Accessed),"projected metadata changed");
            if(row.Data==null)continue;
            for(int at=0;at<row.Data.Length;at+=bytes.Length)
            {
                cancel.ThrowIfCancellationRequested();
                var actual=bytes.AsSpan(0,Math.Min(bytes.Length,row.Data.Length-at));
                catalog.Read(e,at,actual);
                Need(actual.SequenceEqual(row.Data.AsSpan(at,actual.Length)),"projected file data changed");
            }
        }
        Need(remaining.Count==0,"missing output entry");
        catalog.Verify(true,cancel);
    }
}
