using Apfs.Core;
using static Apfs.Reader.Transactions.WorkspaceProjection;
using Apfs.Reader;
using Apfs.Reader.Images;
using Node=Apfs.Mount.WorkspaceTree.Node;

namespace Apfs.Mount;

// Test assembly only. Both inputs are already held offline by the caller. No
// destination or arbitrary predecessor is accepted. Return a detached plan.
internal static class LabWorkspaceCycle
{
    internal static LabCycle Start(int mib,Session session,WorkspaceTree tree,WorkspaceFileGuard guard,
        CancellationToken cancel=default,string? expected=null)=>
        Start(LabCycleOrigin.Fixture(mib),session,tree,guard,cancel,expected);

    internal static LabCycle Start(LabCycleOrigin origin,Session session,WorkspaceTree tree,WorkspaceFileGuard guard,
        CancellationToken cancel=default,string? expected=null,ulong? modified=null)=>
        Convert(null,origin,session,tree,guard,cancel,expected,modified);

    internal static LabCycle Advance(LabCycle previous,Session session,WorkspaceTree tree,WorkspaceFileGuard guard,
        CancellationToken cancel=default,string? expected=null,ulong? modified=null)=>
        Convert(previous,previous.Origin,session,tree,guard,cancel,expected,modified);

    static void Need(bool ok,string reason)
    {
        if(!ok)throw new InvalidDataException("Lab workspace cycle: "+reason);
    }

    static LabCycle Convert(LabCycle? previous,LabCycleOrigin origin,Session session,WorkspaceTree tree,
        WorkspaceFileGuard guard,CancellationToken cancel,string? expected,ulong? modified)
    {
        cancel.ThrowIfCancellationRequested();
        int mib=LabCycleOrigin.Checked(origin).MiB;
        var catalog=tree.Catalog;
        var log=tree.CommittedLog;
        long size=(long)mib<<20,generation=tree.Generation,length=tree.StoredBytes;
        ulong xid=(ulong)(previous?.Generation??1);
        var view=session.Active;
        Need(session.Device==null && session.Layout.Count==1 && view!=null && Matches(origin,view.Container,catalog) &&
            view.Partition.Start==0 && view.Partition.Length==size && session.ImageFileBytes==size &&
            catalog.Capacity==size && view.Selection.Volumes.Count==1 && view.Container.Latest.Xid==xid &&
            view.Selection.Checkpoint.Xid==xid,"not the current lab image");
        Need(generation>0 && log.Owns(guard.Stream) && log.RecoveredTailBytes==0,"uncommitted or foreign log");
        string predecessor=previous?.FinalSha256??LabCycle.BlankSha256(origin);
        void Current()
        {
            cancel.ThrowIfCancellationRequested();
            Need(session.Catalog==catalog && session.Active==view && session.Mount==null && !session.Failed &&
                !tree.Failed && tree.Generation==generation && tree.StoredBytes==length,"changed or active input");
        }
        WorkspaceReceipt Bound(string? digest)
        {
            Current();
            string identity=session.WorkspaceIdentity(cancel);
            Need(session.ImageCheck is {} check && check.StoredBytes==size &&
                predecessor.Equals(check.StoredSha256,StringComparison.OrdinalIgnoreCase),"wrong predecessor digest");
            Healthy(catalog,xid);
            var receipt=WorkspaceReceipt.Capture(log,guard.Stream,identity,digest,cancel);
            Current();
            return receipt;
        }

        var before=Bound(expected);
        foreach(var entry in catalog.Root.Descendants())
        {
            cancel.ThrowIfCancellationRequested();
            FreshWorkspace.Describe(entry); // includes deleted and replaced source objects
        }
        var saved=new WorkspaceTree(catalog,log,()=>0,cancel);
        var nodes=Compare(tree,saved,cancel);
        var entries=Describe(saved,nodes,previous?.NextObjectId??16,size,cancel);
        Current();
        var result=previous==null?LabCycle.Start(origin,entries,modified):previous.Next(entries,modified);
        Need(result.Origin==origin && result.Generation==(int)xid+1 &&
            result.ExpectedSize==size && result.PreviousSha256==predecessor,
            "unexpected plan base");
        Verify(result,entries,cancel);
        Compare(tree,saved,cancel);
        Need(before==Bound(before.Sha256),"workspace changed during conversion");
        return result;
    }

    static LabCycleRevision[] Describe(WorkspaceTree saved,List<Node> nodes,ulong next,long remaining,CancellationToken cancel)
    {
        // Reserve fresh IDs in creation-key order before resolving parents.
        // A surviving old file can have moved under a newly created directory.
        var ids=new Dictionary<ulong,ulong>{{saved.Root.Key,2}};
        foreach(var n in nodes.OrderBy(n=>n.Key))
            ids.Add(n.Key,n.Body.Source?.ObjectId??checked(next++));
        return Apfs.Reader.Transactions.WorkspaceProjection.Describe(saved,nodes,ids,remaining,cancel);
    }

}
