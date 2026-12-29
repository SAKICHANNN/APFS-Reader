using Apfs.Core;
using static Apfs.Mount.WorkspaceTree;
using static Fsp.FileSystemBase;

namespace Apfs.Mount;

internal sealed partial class WorkspaceTree
{
    internal void BindContinuation(ContinuationAdmission policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if(policy.Owner!=this || admission!=null || Failed || Catalog.Faulted || Catalog.Historical ||
            Catalog.Volume.Xid<2 || log.RecoveredTailBytes!=0)
            throw new InvalidOperationException("只能为已核对的当前成品和对应工作区绑定一次写入限制。");
        BindCore(policy);
    }

    internal Node? ContinuationNode(ulong key)=>nodes.GetValueOrDefault(key);
    internal ulong ContinuationNext=>next;

    // CheckLength receives CurrentManifest() under the dispatcher lock. Verify
    // that it still names this exact committed state, not a proposed revision.
    internal long ContinuationRemaining(ContinuationAdmission policy,WorkspaceManifest current)
    {
        if(admission!=policy || AdmissionSpace is not {} space || current.NextKey!=next ||
            current.Names.Length!=names.Count || current.Contents.Length!=contents.Count)
            throw WorkspaceRefused.Invalid();
        var seen=new HashSet<ulong>();
        foreach(var row in current.Names)
            if(!seen.Add(row.Key) || !ReferenceEquals(names.GetValueOrDefault(row.Key),row))
                throw WorkspaceRefused.Invalid();
        seen.Clear();
        foreach(var row in current.Contents)
            if(!seen.Add(row.Key) || !ReferenceEquals(contents.GetValueOrDefault(row.Key),row))
                throw WorkspaceRefused.Invalid();
        return space.RemainingBytes;
    }
}

// The caller authenticates the publication and its allocation history. This
// policy accounts for the *visible* result of applying one complete overlay,
// independent of journal bytes and of the underlying APFS inode numbers.
internal sealed class ContinuationAdmission:IWorkspaceAdmission
{
    readonly BlankVolumeAdmission limits;
    readonly Dictionary<ulong,WorkspaceName> originalNames=[];
    readonly Dictionary<ulong,WorkspaceContent> originalContents=[];
    internal WorkspaceTree Owner {get;}
    public long CapacityBytes=>limits.CapacityBytes;

    static void Need(bool valid)
    {
        if(!valid)throw WorkspaceRefused.Invalid();
    }

    internal ContinuationAdmission(int pageBudget,WorkspaceTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        limits=new(pageBudget);
        Owner=tree;
        var catalog=tree.Catalog;
        if(tree.Failed || catalog.Faulted || catalog.Historical || catalog.Volume.Xid<2 ||
            catalog.Stats is not {AdditionalNames:0,MultiNameFiles:0,Unavailable:0,DifferentLinkCounts:0})
            throw new InvalidDataException("原卷存在链接、缺失项目或版本不符，无法继续编辑。");

        // Replay may already have moved or unlinked source nodes. Walk the
        // immutable catalog in the original BFS order and prove every key
        // against the retained node, including source tombstones.
        var ids=new HashSet<ulong>();
        var queue=new Queue<(Entry Entry,ulong Parent)>();
        queue.Enqueue((catalog.Root,0));
        while(queue.TryDequeue(out var pair))
        {
            var (e,parent)=pair;
            ulong key=(ulong)originalContents.Count+1;
            var node=tree.ContinuationNode(key);
            if(node==null || node.Body.Source!=e || node.Info.Key!=key || node.Folder!=e.IsFolder ||
                node.Body.Links!=(node.Linked?1:0) || !ids.Add(e.ObjectId) || e.LinkCountDiffers ||
                (!e.IsFolder && (!e.Readable || e.VisibleNames!=1 || e.Length<0)) ||
                (key==1?e.ObjectId!=2 || !e.IsFolder:e.Renamed || e.ObjectId is <16 or >=((1UL<<60)-1)))
                throw new InvalidDataException("工作区原始键与单一文件或目录不符。");
            if(key!=1)originalNames.Add(key,new(key,parent,e.Name,e.IsFolder,false));
            static ulong Stamp(DateTime? time)=>time.HasValue?(ulong)time.Value.ToFileTimeUtc():0;
            originalContents.Add(key,new(key,e.IsFolder?WorkspaceTree.Directory:Archive,
                Stamp(e.CreatedUtc),Stamp(e.AccessedUtc),Stamp(e.ModifiedUtc),Stamp(e.ChangedUtc),
                e.IsFolder?null:WorkspaceData.Original(e.Length)));
            foreach(var child in e.Children)queue.Enqueue((child,key));
        }
    }

    public long Check(WorkspaceManifest candidate)
    {
        ulong next=Owner.ContinuationNext;
        Need(candidate.NextKey>=next && candidate.NextKey-next<=1);
        var names=new Dictionary<ulong,WorkspaceName>(originalNames);
        var contents=new Dictionary<ulong,WorkspaceContent>(originalContents);
        var seen=new HashSet<ulong>();
        foreach(var name in candidate.Names)
        {
            Need(name.Key>1 && name.Key<candidate.NextKey && seen.Add(name.Key));
            if(name.Key<FirstNew)
            {
                Need(originalNames.TryGetValue(name.Key,out var old) && old.Folder==name.Folder);
                if(name.Deleted)
                {
                    Need(name.Parent==0 && name.Name=="");
                    names.Remove(name.Key);
                    contents.Remove(name.Key);
                    continue;
                }
            }
            else
            {
                Need(!name.Deleted && (name.Key==next ||
                    Owner.ContinuationNode(name.Key) is {Linked:true,Body.Source:null} prior && prior.Folder==name.Folder));
            }
            names[name.Key]=name;
        }
        Need((candidate.NextKey!=next)==names.ContainsKey(next));
        foreach(ulong key in originalNames.Keys)
            Need(!names.ContainsKey(key) || Owner.ContinuationNode(key) is {Linked:true});

        seen.Clear();
        foreach(var value in candidate.Contents)
        {
            Need(seen.Add(value.Key));
            if(value.Key==1)
            {
                var root=originalContents[1];
                Need(value.Data==null && value.Attributes==WorkspaceTree.Directory &&
                    value.Creation==root.Creation && value.Access==root.Access && value.Write==value.Change);
            }
            else Need(names.TryGetValue(value.Key,out var name) && name.Folder==(value.Data==null));
            if(value.Data is {} data)
                Need(data.SourceLimit>=0 && data.SourceLimit<=data.Length &&
                    data.SourceLimit<=(originalContents.GetValueOrDefault(value.Key)?.Data?.Length??0));
            contents[value.Key]=value;
        }

        // Swaps and replacements must be evaluated after all old names have
        // been detached, including case aliases of unchanged source names.
        var paths=new Dictionary<ulong,HashSet<string>>();
        foreach(var name in names.Values)
        {
            if(!paths.TryGetValue(name.Parent,out var siblings))
                paths.Add(name.Parent,siblings=new(StringComparer.OrdinalIgnoreCase));
            if(!siblings.Add(name.Name))throw new WorkspaceRefused(STATUS_OBJECT_NAME_COLLISION);
            if(name.Parent==1 && (string.Equals(name.Name,"$RECYCLE.BIN",StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name.Name,"System Volume Information",StringComparison.OrdinalIgnoreCase)))
                throw new WorkspaceRefused(STATUS_ACCESS_DENIED);
        }
        return limits.CheckMerged(new(candidate.NextKey,[..names.Values],[..contents.Values]));
    }

    public long CheckLength(WorkspaceManifest current,WorkspaceContent update,long length)
    {
        long remaining=Owner.ContinuationRemaining(this,current);
        if(Owner.ContinuationNode(update.Key) is not {Linked:true,Folder:false,Body.Links:1} node ||
            update.Data==null || !ReferenceEquals(update.Data,node.Info.Data))
            throw WorkspaceRefused.Invalid();
        BlankVolumeAdmission.Metadata(update);
        long pages=remaining/4096+BlankVolumeAdmission.Pages(node.Length)-BlankVolumeAdmission.Pages(length);
        if(pages<0)throw WorkspaceRefused.Full();
        return pages*4096;
    }
}
