using static Fsp.FileSystemBase;

namespace Apfs.Mount;

// An existing APFS volume can have readable items with metadata that
// the writer cannot reproduce. Check them before a handle can generate
// cleanup writes and before appending any journal data.
internal interface IExistingAdmission:IWorkspaceAdmission
{
    WorkspaceTree Owner {get;}
    long AfterCheckpoint(WorkspaceManifest manifest);
    void CheckFile(ulong key);
    void CheckRemoval(ulong key);
    long CheckWrite(WorkspaceManifest current,WorkspaceContent update,long length,long offset,int count);
}

internal sealed partial class WorkspaceTree
{
    internal static bool ExistingAttributes(uint attrs,bool folder)
        =>BlankVolumeAdmission.Supported(attrs,folder,standalone:true);

    internal void BindExisting(IExistingAdmission policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if(!ReferenceEquals(policy.Owner,this) || admission!=null || Failed || Catalog.Faulted ||
            !ImageAttributes || Catalog.Historical || Generation!=0 || log.RecoveredTailBytes!=0)
            throw new InvalidOperationException("An existing image requires a clean, bound workspace.");
        BindCore(policy);
    }

    internal void RefreshExisting(IExistingAdmission policy)
    {
        if(!ReferenceEquals(policy,admission) || !ReferenceEquals(policy.Owner,this) || Failed || Catalog.Faulted)
            throw Invalid();
        long remaining=policy.AfterCheckpoint(CurrentManifest());
        if(remaining<0 || remaining>policy.CapacityBytes)throw Invalid();
        AdmissionSpace=(policy.CapacityBytes,remaining);
    }

    internal void CheckWriteHandle(Node node)
    {
        if(!node.Folder && admission is IExistingAdmission policy)policy.CheckFile(node.Info.Key);
    }

    // A disposable proposal graph. Restore the exact candidate using the
    // same source keys, shared bodies and graph checks as journal replay.
    // No appends, validation reads of proposed data or live node changes.
    WorkspaceTree(WorkspaceTree owner,WorkspaceManifest proposal)
    {
        Catalog=owner.Catalog;
        log=owner.log;
        available=owner.available;
        ImageAttributes=owner.ImageAttributes;
        nodes=SourceNodes(Catalog,ImageAttributes,default);
        Root=nodes[1];
        Restore(proposal,default);
        VerifyGraph(default);
    }

    internal List<Node> Preview(WorkspaceManifest proposal)
    {
        if(!ImageAttributes || Failed || Catalog.Faulted)throw new WorkspaceRefused(STATUS_DEVICE_NOT_CONNECTED);
        var preview=new WorkspaceTree(this,proposal);
        var nodes=new List<Node>{preview.Root};
        for(int i=0;i<nodes.Count;i++)
            if(nodes[i].Children is {} children)nodes.AddRange(children.Values);
        return nodes;
    }
}
