using Apfs.Core;
using Node=Apfs.Mount.WorkspaceTree.Node;
namespace Apfs.Mount;

// Offline, after the dispatcher has drained. The owner must have just verified
// the SAME Session.WorkspaceIdentity(), ImageCheck and exclusive workspace log.
// Neither caller-supplied string by itself authenticates a source or log.
internal static partial class LabProjection
{
    const string View="07F4E01C2BF5F3500DB1CD9D4D8C131E72D1303AF399586588C32F40A3E929F3";
    const string Image="8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2";

    static void Need(bool valid,string problem)
    {
        if(!valid)throw new InvalidDataException("APFS lab projection: "+problem);
    }

    sealed class MemoryImage(byte[] bytes):ISource
    {
        public long Length=>bytes.Length;
        public void Read(long offset,Span<byte> destination)=>
            bytes.AsSpan(checked((int)offset),destination.Length).CopyTo(destination);
        public void Dispose(){}
    }

    static void Healthy(Catalog catalog,ulong xid)
    {
        Need(!catalog.Faulted && !catalog.NeedsAttention && catalog.Snapshot==null &&
            catalog.Volume.Xid==xid && catalog.VolumeSpace.Consistent &&
            catalog.Stats is {PathsToReview:0,DifferentLinkCounts:0,FoldersWithGaps:0,UnreachableFiles:0} &&
            catalog.SpaceReview is {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} review &&
            review.Checkpoint==xid && catalog.Allocations is {Complete:true,Conflicts:0,Unchecked:0},
            "unverified catalog or allocation");
        catalog.Verify();
    }

    static Catalog Open(MemoryImage source,ulong xid)
    {
        var view=new Container(source).OpenBest();
        var catalog=view.Read(view.Volumes.Single());
        view.CheckSpace(catalog);
        Healthy(catalog,xid);
        return catalog;
    }

    internal static byte[] Export(ReadOnlySpan<byte> pinnedSource,WorkspaceTree tree,
        string sourceIdentity,string storedSha256)
    {
        Need(string.Equals(View,sourceIdentity,StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Image,storedSha256,StringComparison.OrdinalIgnoreCase) &&
            pinnedSource.Length==4*1024*1024 && !tree.Failed,"wrong source or failed log");
        long revision=tree.Generation;
        var image=pinnedSource.ToArray();
        var seed=LabPublish.ReadCatalog(image); // checks every byte against the pinned SHA-256
        using var source=new MemoryImage(image);
        var original=Open(source,4);
        var slots=CheckSource(original,tree.Catalog);
        var replay=tree.Replay(original);
        var nodes=CheckReplay(tree,replay,slots);
        var edits=new LabEdits(seed);
        var ids=Apply(edits,replay,nodes,slots);
        var records=edits.Records;
        ProjectTimes(records,nodes,ids);
        var result=LabPublish.Rewrite(image,records,edits.Contents,edits.NextObjectId);
        using var published=new MemoryImage(result);
        CheckResult(Open(published,5),replay,nodes,slots,ids);
        Healthy(tree.Catalog,4);
        Need(!tree.Failed && revision==tree.Generation,"workspace changed during export");
        return result;
    }

    // The source slots are breadth-first, including read-only placeholders.
    // A Windows alias is never used as the identity of an original drec.
    static Dictionary<ulong,Entry> CheckSource(Catalog original,Catalog live)
    {
        Healthy(live,4);
        Need(original.Volume==live.Volume && original.BlockSize==live.BlockSize &&
            original.Capacity==live.Capacity,"foreign volume");
        // Both lengths come from the pinned view. Compare directly and verify
        // the session on both sides of the pass instead of reopening per file.
        bool SameData(Entry a,Entry b,MacAttribute? x=null,MacAttribute? y=null)
        {
            int length=checked((int)(x?.Length??a.Length));
            var first=new byte[length];
            var second=new byte[length];
            original.Read(a,0,first,x);
            live.Read(b,0,second,y);
            return first.AsSpan().SequenceEqual(second);
        }
        var slots=new Dictionary<ulong,Entry>();
        var queue=new Queue<(Entry Expected,Entry Actual)>();
        queue.Enqueue((original.Root,live.Root));
        while(queue.TryDequeue(out var pair))
        {
            var (a,b)=pair;
            Need(a.ObjectId==b.ObjectId && a.Name==b.Name && a.OriginalName==b.OriginalName &&
                a.Inode==b.Inode && a.Kind==b.Kind && a.Length==b.Length && a.Readable==b.Readable &&
                a.UsesCompression==b.UsesCompression && a.VisibleNames==b.VisibleNames &&
                !b.NeedsNameReview && !b.LinkCountDiffers && b.MissingBranches==0 &&
                a.Children.Count==b.Children.Count && a.Attributes.Count==b.Attributes.Count &&
                (a.Parent==null)==(b.Parent==null),"source slot mismatch");
            slots.Add((ulong)slots.Count+1,b);
            if(a.Readable)Need(SameData(a,b),"source body mismatch");
            foreach(var (x,y) in a.Attributes.Zip(b.Attributes))
                Need(x.Name==y.Name && x.Length==y.Length && x.Readable==y.Readable &&
                    (!x.Readable || SameData(a,b,x,y)),
                    "source attribute mismatch");
            foreach(var (child,actual) in a.Children.Zip(b.Children))
            {
                Need(actual.Parent==b,"source parent mismatch");
                queue.Enqueue((child,actual));
            }
        }
        live.Verify();
        return slots;
    }

    static bool Same(WorkspaceContent a,WorkspaceContent b)
    {
        if(a with {Data=null}!=b with {Data=null})return false;
        if(a.Data==null || b.Data==null)return a.Data==b.Data;
        return a.Data.Length==b.Data.Length && a.Data.SourceLimit==b.Data.SourceLimit &&
            a.Data.Blocks.SequenceEqual(b.Data.Blocks);
    }

    static Node[] CheckReplay(WorkspaceTree tree,WorkspaceTree replay,Dictionary<ulong,Entry> slots)
    {
        var queue=new Queue<(Node Actual,Node Saved)>();
        var bodies=new Dictionary<ulong,WorkspaceTree.Body>();
        var nodes=new List<Node>();
        queue.Enqueue((tree.Root,replay.Root));
        while(queue.TryDequeue(out var pair))
        {
            var (a,b)=pair;
            Need(a.Key==b.Key && a.Parent?.Key==b.Parent?.Key && a.Name==b.Name &&
                a.Folder==b.Folder && a.Children?.Count==b.Children?.Count && Same(a.Info,b.Info) &&
                a.Body.Links==b.Body.Links && a.Body.Source==slots.GetValueOrDefault(b.Info.Key) &&
                (a.Body.Source==null)==(a.Key>=WorkspaceTree.FirstNew),"uncommitted or foreign node");
            Need(bodies.TryAdd(a.Info.Key,a.Body) || bodies[a.Info.Key]==a.Body,"split hard link");
            nodes.Add(b);
            if(b.Children==null)continue;
            for(int i=0;i<b.Children.Count;i++)
            {
                var child=a.Children!.Values[i];
                Need(child.Parent==a && a.Children.Keys[i]==child.Name,"inconsistent parent or name");
                queue.Enqueue((child,b.Children.Values[i]));
            }
        }
        return nodes.ToArray();
    }
}
