using Apfs.Mount;

namespace Apfs.Reader.Transactions;

// Admission policy for one dispatcher over an independently verified, newly
// created blank. All mutations must go through this WorkspaceTree. Binding an
// existing native lineage requires its latest accepted workspace snapshot.
internal sealed class ChunkAdmission:IWorkspaceAdmission
{
    const ulong First=WorkspaceTree.FirstNew;
    // Even if every successful creation were published separately, IDs start
    // at 16 and the all-ones 60-bit value can only be the next-ID sentinel.
    const ulong KeyLimit=First+((1UL<<60)-1-16);
    readonly BlankVolumeAdmission budget;
    readonly WorkspaceLog log;
    readonly ulong created,accessed;
    Dictionary<ulong,bool> active;
    ulong next;
    long? refreshAfter;

    public long CapacityBytes=>budget.CapacityBytes;

    // A fresh import must fit all page records in a single manifest.
    // Allow one extra block per partial last page. A UTF-16 code unit
    // expands to at most three UTF-8 bytes in an admitted name.
    internal static int ImportBlocks(ChunkLayout layout)
    {
        const int count=BlankVolumeAdmission.MaxItems;
        const int page=WorkspaceData.Page;
        long maxBlocks=(layout.MaxFileBytes+page-1)/page;
        int limit=maxBlocks<=WorkspaceData.LegacyBlocks?WorkspaceData.LegacyBlocks:WorkspaceData.MaxBlocks;
        long records=(long)layout.PayloadPages*ChunkLayout.BlockSize/page+count;
        long bound=WorkspaceManifest.Envelope+WorkspaceManifest.ContentBytes+
            count*(WorkspaceManifest.NameBytes+3*BlankVolumeAdmission.FixedNameLength+WorkspaceManifest.FileSize(0))+
            records*WorkspaceManifest.BlockBytes;
        if(maxBlocks>limit || bound>WorkspaceManifest.Limit)
            throw new InvalidDataException("This layout would exceed the supported import journal.");
        return limit;
    }

    ChunkAdmission(ChunkLayout layout,WorkspaceTree tree,WorkspaceManifest manifest)
    {
        budget=new BlankVolumeAdmission(layout.PayloadPages);
        log=tree.CommittedLog;
        created=tree.Root.Info.Creation;
        accessed=tree.Root.Info.Access;
        next=manifest.NextKey;
        active=manifest.Names.ToDictionary(n=>n.Key,n=>n.Folder);
    }

    internal static ChunkAdmission Bind(ChunkLayout layout,WorkspaceTree tree,ChunkWorkspace? accepted=null)
    {
        var log=tree.CommittedLog;
        if(tree.Catalog.Capacity!=layout.Length || tree.Catalog.Root.Children.Count!=0 || tree.Failed ||
            tree.AdmissionSpace!=null || log.RecoveredTailBytes!=0)
            throw new InvalidDataException("Expected a healthy unbound blank workspace for this layout.");
        WorkspaceProjection.Healthy(tree.Catalog,1);
        log.VerifyCommitted();
        var manifest=log.Metadata is {} bytes?WorkspaceManifest.Decode(bytes):new WorkspaceManifest(First,[],[]);
        if(accepted!=null && (accepted.NextKey!=manifest.NextKey ||
            accepted.NextObjectId<16 || accepted.NextObjectId-16>manifest.NextKey-First ||
            accepted.Receipt.SourceId!=log.SourceIdentity || accepted.Generation!=log.Generation ||
            accepted.Receipt.Bytes!=log.FileBytes || accepted.Receipt.Sha256!=log.Fingerprint))
            throw new InvalidDataException("Stale or foreign accepted workspace.");
        var saved=new WorkspaceTree(tree.Catalog,log,static ()=>0);
        WorkspaceProjection.Compare(tree,saved,default);
        var result=new ChunkAdmission(layout,tree,manifest);
        tree.Bind(result);
        return result;
    }

    static void Need(bool valid)
    {
        if(!valid)throw WorkspaceRefused.Invalid();
    }

    // No commit callback exists on IWorkspaceAdmission. Never adopt a
    // speculative candidate. Refresh from the committed manifest only after
    // a possible key-set change and an actual advance. Repeated file writes
    // require neither a manifest decode nor a read of file contents.
    void Refresh()
    {
        if(log.Faulted)throw WorkspaceRefused.Disconnected();
        if(refreshAfter is not {} generation || log.Generation==generation)return;
        var bytes=log.Metadata??throw WorkspaceRefused.Invalid();
        var confirmed=WorkspaceManifest.Decode(bytes);
        Keys(confirmed);
        active=confirmed.Names.ToDictionary(n=>n.Key,n=>n.Folder);
        next=confirmed.NextKey;
        refreshAfter=null;
    }

    void Keys(WorkspaceManifest manifest)
    {
        if(manifest.NextKey>KeyLimit)throw WorkspaceRefused.Full();
        Need(manifest.NextKey>=First && manifest.NextKey>=next && manifest.NextKey-next<=1);
        bool added=false;
        foreach(var name in manifest.Names)
        {
            Need(name.Key>=First && name.Key<manifest.NextKey && !name.Deleted);
            if(name.Key==next)added=true;
            else Need(active.TryGetValue(name.Key,out bool folder) && folder==name.Folder);
        }
        Need(added==(manifest.NextKey!=next));
    }

    public long Check(WorkspaceManifest candidate)
    {
        Refresh();
        // Reuse the actual blank-volume name, hash, parent, depth, metadata,
        // entry-count and separately rounded file-size checks.
        long bytes=budget.Check(candidate);
        Keys(candidate);
        bool root=false;
        foreach(var item in candidate.Contents)
        {
            if(item.Key==1)
            {
                Need(!root && item.Data==null && item.Attributes==WorkspaceTree.Directory &&
                    item.Creation==created && item.Access==accessed && item.Write==item.Change);
                root=true;
            }
            else Need(item.Data==null || item.Data.SourceLimit==0);
        }
        if(candidate.NextKey!=next || candidate.Names.Length!=active.Count)
            refreshAfter=log.Generation;
        return bytes;
    }

    public long CheckLength(WorkspaceManifest current,WorkspaceContent update,long length)
    {
        Refresh();
        // WorkspaceTree supplies its already admitted namespace and an update
        // with the current immutable page index. Only the length is prospective.
        Need(current.NextKey==next && current.Names.Length==active.Count &&
            active.TryGetValue(update.Key,out bool folder) && !folder &&
            update.Data is {SourceLimit:0});
        foreach(var old in current.Contents)
            if(old.Key==update.Key && ReferenceEquals(old.Data,update.Data))
                return budget.CheckLength(current,update,length);
        throw WorkspaceRefused.Invalid();
    }
}
