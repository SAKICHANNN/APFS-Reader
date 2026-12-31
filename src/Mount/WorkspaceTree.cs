using Apfs.Core;
using static Fsp.FileSystemBase;
namespace Apfs.Mount;

internal sealed class WorkspaceRefused(int status):Exception(status switch
{
    STATUS_DISK_FULL=>"本地工作区可用空间不足。",
    STATUS_ACCESS_DENIED=>"此项目不允许更改。",
    STATUS_DIRECTORY_NOT_EMPTY=>"文件夹内还有项目。",
    STATUS_DELETE_PENDING=>"项目正在等待删除。",
    _=>$"本地工作区拒绝了操作（0x{status:X8}）。"
})
{
    internal int Status {get;}=status;
    internal static WorkspaceRefused Unsupported()=>new(STATUS_NOT_SUPPORTED);
    internal static WorkspaceRefused Invalid()=>new(STATUS_INVALID_PARAMETER);
    internal static WorkspaceRefused Full()=>new(STATUS_DISK_FULL);
    internal static WorkspaceRefused Disconnected()=>new(STATUS_DEVICE_NOT_CONNECTED);
}

// All operations run under one dispatcher lock. Source Entry objects are never
// edited. File data is separate from a directory slot so hard links retain one
// shared revision even if the original first name is removed.
internal sealed partial class WorkspaceTree
{
    // File attribute conversion applies only to this exact regular-file mode (0444).
    internal const ushort ReadOnlyFileMode=0x8124;
    internal const uint Directory=0x10,ReadOnly=1,Hidden=2,Archive=0x20,Offline=0x1000,Normal=0x80;
    internal const ulong FirstNew=1UL<<63;
    const uint Editable=ReadOnly|Hidden|Archive|WindowsFileHints.Mask;
    const int MaxDepth=256,MaxPath=32760;
    const long Reserve=128L*1024*1024;
    static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;
    internal readonly Catalog Catalog;
    readonly WorkspaceLog log;
    internal WorkspaceLog CommittedLog=>log;
    // Reconstruct the last committed state for offline consistency checks.
    internal readonly bool ImageAttributes;
    internal WorkspaceTree Replay(Catalog pinned,CancellationToken cancel=default)=>
        new(pinned,log,()=>0,cancel,imageAttributes:ImageAttributes);
    readonly Func<long> available;
    readonly Dictionary<ulong,Node> nodes;
    Dictionary<ulong,WorkspaceName> names=[];
    Dictionary<ulong,WorkspaceContent> contents=[];
    ulong next=FirstNew;
    internal readonly Node Root;
    internal long Generation=>log.Generation;
    // A successful final publish callback alone cannot prove that the
    // dispatcher's last source check and closure of admission succeeded.
    long publicationDrain=-1;
    internal void ConfirmPublicationDrain()=>Volatile.Write(ref publicationDrain,Generation);
    internal bool PublicationDrained(long generation)=>generation>=0 &&
        Volatile.Read(ref publicationDrain)==generation && generation==Generation &&
        !Failed && !Catalog.Faulted;
    // The final allocation unit must still be available when the manifest
    // is sealed. Count it only for publication, never as writable file data.
    // Reserve two extra MiB above the maximum encoded snapshot for
    // framing and the seal. Legacy workspaces keep their old headroom.
    readonly bool requiresWide;
    bool Wide=>admission is BlankVolumeAdmission{Wide:true};
    static int ManifestSize(bool wide)=>wide?WorkspaceManifest.WideLimit:WorkspaceManifest.Limit;
    int ManifestLimit=>ManifestSize(Wide);
    internal static long SnapshotReserve(bool wide)=>Reserve+ManifestSize(wide)+(2<<20);
    int FilePages=>Wide?WorkspaceData.WideBlocks:WorkspaceData.MaxBlocks;
    long CommitRoom=>requiresWide && !Wide?0:
        Math.Max(0,Math.Max(0,available())-SnapshotReserve(Wide));
    internal void CheckWriteProfile()
    {
        if(requiresWide && !Wide)
            throw new InvalidDataException("Use Resume drive with a large local drive and its matching check.");
    }
    internal long FreeBytes=>Math.Max(0,CommitRoom-4096);
    IWorkspaceAdmission? admission;
    internal (long CapacityBytes,long RemainingBytes)? AdmissionSpace {get;private set;}
    internal ushort ComponentLimit=>admission switch
    {
        null=>255,
        BlankVolumeAdmission policy=>policy.ComponentLimit,
        IExistingAdmission=>WindowsNames.MaxPreservedLength,
        _=>BlankVolumeAdmission.FixedNameLength
    };
    internal int? LocalItems=>admission is BlankVolumeAdmission{Standalone:true}?names.Count:null;
    internal long StoredBytes=>log.FileBytes;
    internal bool Failed {get=>field || log.Faulted;private set;}
    static ulong Time(DateTime? t)=>t.HasValue && t.Value.Year>=1601?(ulong)t.Value.ToFileTimeUtc():0;
    internal static ulong Now=>(ulong)DateTime.UtcNow.ToFileTimeUtc();
    static InvalidDataException Invalid()=>new("本地改动记录无法与来源目录安全合并。");

    WorkspaceManifest CurrentManifest()=>localSnapshot??new(next,names.Values.ToArray(),contents.Values.ToArray());

    internal void Bind(IWorkspaceAdmission policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if(policy is ContinuationAdmission or IExistingAdmission || admission!=null || Failed || Catalog.Faulted || Catalog.Volume.Xid!=1 ||
            Catalog.Root.Children.Count!=0 || log.RecoveredTailBytes!=0 ||
            Root.Info.Attributes!=Directory || Root.Info.Creation!=Time(Catalog.Root.CreatedUtc) ||
            Root.Info.Access!=Time(Catalog.Root.AccessedUtc))
            throw new InvalidOperationException("只有完整的空白新卷可以绑定一次写入限制。");
        BindCore(policy);
    }

    void BindCore(IWorkspaceAdmission policy)
    {
        if(requiresWide && policy is not BlankVolumeAdmission{Wide:true})
            throw new InvalidDataException("The workspace requires a large local drive.");
        long capacity=policy.CapacityBytes;
        var initial=CurrentManifest();
        long remaining=policy.Check(initial);
        if(capacity<=0 || remaining<0 || remaining>capacity)throw Invalid();
        if(policy is BlankVolumeAdmission{Standalone:true})
        {
            // A caller can bind after unbound edits. The root and reused
            // dictionary slots need not be in the order used by the journal.
            Array.Sort(initial.Names,static (a,b)=>a.Key.CompareTo(b.Key));
            Array.Sort(initial.Contents,static (a,b)=>a.Key.CompareTo(b.Key));
            localSnapshot=initial;
        }
        admission=policy;
        AdmissionSpace=(capacity,remaining);
    }

    internal sealed class Body(WorkspaceContent item,Entry? source)
    {
        internal WorkspaceContent Item=item;
        internal readonly Entry? Source=source;
        internal int Links,Deleting;
        // A Windows allocation hint belongs to the shared file, not to a
        // name or handle. Keep it out of the APFS data and durable manifest.
        internal ulong AllocationHint;
        internal bool Available=>Source==null || Source.IsFolder || Source.Readable;
    }
    internal sealed class Node(ulong key,string name,Body body,bool folder)
    {
        internal readonly ulong Key=key;
        internal readonly Body Body=body;
        internal string Name=name;
        internal Node? Parent;
        internal bool DeletePending
        {
            get;
            set
            {
                if(field==value)return;
                field=value;
                Body.Deleting+=value?1:-1;
            }
        }
        internal readonly SortedList<string,Node>? Children=folder?new(Names):null;
        internal bool Folder=>Children!=null;
        internal WorkspaceContent Info=>Body.Item;
        internal long Length=>Info.Data?.Length??0;
        internal bool Linked=>Key==1 || Parent!=null;
        internal bool CanEdit=>Body.Available && (Info.Attributes&ReadOnly)==0;
        internal string Path
        {
            get
            {
                if(Key==1)return @"\";
                var names=new Stack<string>();
                for(Node? n=this;n!=null && n.Key!=1;n=n.Parent)names.Push(n.Name);
                return @"\"+string.Join('\\',names);
            }
        }
        internal Node? Child(string name)=>Children?.GetValueOrDefault(name);
    }

    // Rebuild the exact original BFS keys as well as each shared file
    // body. The returned graph is separate from any live or restored tree.
    internal static Dictionary<ulong,Node> SourceNodes(Catalog catalog,bool imageAttributes,CancellationToken cancel)
    {
        var nodes=new Dictionary<ulong,Node>();
        var links=new Dictionary<ulong,Body>();
        var queue=new Queue<(Entry Entry,Node? Parent)>();
        queue.Enqueue((catalog.Root,null));
        while(queue.TryDequeue(out var pair))
        {
            cancel.ThrowIfCancellationRequested();
            var (e,parent)=pair;
            ulong key=(ulong)nodes.Count+1;
            Body body;
            if(e.VisibleNames>1 && e.Readable && links.TryGetValue(e.ObjectId,out var shared))
            {
                if(e.Length!=shared.Source!.Length || !e.FileNames.Contains(shared.Source))throw Invalid();
                body=shared;
            }
            else
            {
                uint attrs=e.IsFolder?Directory:e.Readable?Archive:Offline|ReadOnly;
                // Only image editing opts in. Keep device recovery and the
                // read-only browser independent of the source's visibility hint.
                if(imageAttributes && parent!=null && e.Inode is {} inode)
                {
                    if(inode.IsHidden)attrs|=Hidden;
                    if(e.Attributes.Count!=0)attrs|=WindowsFileHints.ReadExisting(catalog,e,cancel);
                    if(!e.IsFolder && inode.Mode==ReadOnlyFileMode)attrs|=ReadOnly;
                }
                var item=new WorkspaceContent(key,attrs,Time(e.CreatedUtc),Time(e.AccessedUtc),Time(e.ModifiedUtc),
                    Time(e.ChangedUtc),e.IsFolder?null:WorkspaceData.Original(Math.Max(0,e.Length)));
                body=new Body(item,e);
                if(e.VisibleNames>1 && e.Readable)links.Add(e.ObjectId,body);
            }
            var n=new Node(key,parent==null?"":e.Name,body,e.IsFolder);
            if(parent!=null)Link(parent,n);
            else body.Links++;
            nodes.Add(key,n);
            if(e.IsFolder)foreach(var child in e.Children)queue.Enqueue((child,n));
        }
        return nodes;
    }

    internal WorkspaceTree(Catalog catalog,WorkspaceLog log,Func<long> available,CancellationToken cancel=default,
        bool imageAttributes=false)
    {
        if(catalog.NeedsAttention || catalog.Snapshot!=null || catalog.Stats.PathsToReview!=0 ||
            catalog.SpaceReview?.Consistent!=true)throw Invalid();
        Catalog=catalog;this.log=log;this.available=available;ImageAttributes=imageAttributes;
        Catalog.Verify(true,cancel);
        nodes=SourceNodes(catalog,imageAttributes,cancel);
        Root=nodes[1];
        if(log.Metadata is byte[] bytes)
        {
            requiresWide=WorkspaceManifest.IsWide(bytes);
            if(requiresWide && catalog.Root.Children.Count!=0)throw Invalid();
            Restore(WorkspaceManifest.Decode(bytes),cancel);
        }
        VerifyGraph(cancel);
        Catalog.Verify(true,cancel);
    }

    static void Link(Node parent,Node node)
    {
        if(parent.Children==null || !parent.Children.TryAdd(node.Name,node))throw Invalid();
        node.Parent=parent;
        node.Body.Links++;
    }
    static void Unlink(Node node)
    {
        if(node.Parent==null || !node.Parent.Children!.Remove(node.Name))throw Invalid();
        node.Parent=null;
        node.Body.Links--;
    }

    void Restore(WorkspaceManifest manifest,CancellationToken cancel)
    {
        next=manifest.NextKey;
        contents=manifest.Contents.ToDictionary(c=>c.Key);
        names=manifest.Names.ToDictionary(n=>n.Key);
        // Detach all changed source names before assigning destinations. This
        // permits swaps without duplicate names and does not depend on log order.
        foreach(var name in manifest.Names)
        {
            cancel.ThrowIfCancellationRequested();
            if(name.Key<FirstNew)
            {
                if(!nodes.TryGetValue(name.Key,out var node) || node.Folder!=name.Folder || !node.Body.Available)
                    throw Invalid();
                Unlink(node);
            }
            else
            {
                var content=contents[name.Key];
                nodes.Add(name.Key,new Node(name.Key,name.Name,new Body(content,null),name.Folder));
            }
        }
        foreach(var name in manifest.Names)
        {
            var node=nodes[name.Key];
            if(name.Deleted)continue;
            if(!nodes.TryGetValue(name.Parent,out var parent) || !parent.Folder ||
                Disallowed(parent,name.Name))throw Invalid();
            node.Name=name.Name;
            Link(parent,node);
        }
        foreach(var value in manifest.Contents)
        {
            cancel.ThrowIfCancellationRequested();
            if(!nodes.TryGetValue(value.Key,out var n) || n.Body.Links==0 || !n.Body.Available ||
                n.Info.Key!=value.Key || n.Folder!=(value.Data==null) ||
                value.Attributes!=Attributes(value.Attributes,n.Folder) ||
                Math.Max(Math.Max(value.Creation,value.Access),Math.Max(value.Write,value.Change))>
                    (ulong)DateTime.MaxValue.ToFileTimeUtc())throw Invalid();
            value.Data?.Validate(n.Body.Source?.Length??0);
            n.Body.Item=value;
        }
    }

    void VerifyGraph(CancellationToken cancel)
    {
        var work=new Queue<(Node Node,int Depth,int Length)>();
        work.Enqueue((Root,0,0));
        int visited=0;
        while(work.TryDequeue(out var row))
        {
            cancel.ThrowIfCancellationRequested();
            if(row.Depth>MaxDepth || row.Length>MaxPath || ++visited>nodes.Count)throw Invalid();
            if(row.Node.Children!=null)foreach(var child in row.Node.Children.Values)
                work.Enqueue((child,row.Depth+1,row.Length+1+child.Name.Length));
        }
        if(visited+names.Values.Count(n=>n.Deleted)!=nodes.Count)throw Invalid();
    }

    internal static uint Attributes(uint raw,bool folder)
    {
        uint bits=raw&Editable;
        return folder?bits|Directory:bits==0?Normal:bits;
    }
    static bool Disallowed(Node parent,string name)=>parent.Key==1 &&
        (Names.Equals(name,"System Volume Information") || Names.Equals(name,"$RECYCLE.BIN"));

    internal Node? Find(string path)
    {
        if(path==@"\")return Root;
        if(string.IsNullOrEmpty(path) || path[0]!='\\' || path.Length>MaxPath)return null;
        Node? n=Root;
        foreach(string part in path[1..].Split('\\'))
        {
            if(n==null || !n.Folder || string.IsNullOrEmpty(part) || part is "." or "..")return null;
            n=n.Child(part);
        }
        return n;
    }

    internal (Node Parent,string Name) Destination(string path)
    {
        int split=path.LastIndexOf('\\');
        if(split<0 || split==1 || path.Length>MaxPath || !WorkspaceManifest.ValidName(path[(split+1)..]))
            throw new WorkspaceRefused(STATUS_OBJECT_NAME_INVALID);
        var parent=split==0?Root:Find(path[..split]);
        if(parent==null || !parent.Folder)throw new WorkspaceRefused(STATUS_OBJECT_PATH_NOT_FOUND);
        string name=path[(split+1)..];
        if(parent.DeletePending)throw new WorkspaceRefused(STATUS_DELETE_PENDING);
        if(Disallowed(parent,name))throw new WorkspaceRefused(STATUS_ACCESS_DENIED);
        return (parent,name);
    }

    static void CheckDestination(Node? subtree,Node parent,string name)
    {
        int depth=1,length=name.Length+1;
        for(Node? node=parent;node!=null;node=node.Parent)
        {
            if(node==subtree)throw new WorkspaceRefused(STATUS_ACCESS_DENIED);
            if(node.Key==1)break;
            depth++;length+=node.Name.Length+1;
        }
        var remaining=new Stack<(Node? Node,int Depth,int Length)>();
        remaining.Push((subtree,depth,length));
        while(remaining.TryPop(out var row))
        {
            if(row.Depth>MaxDepth || row.Length>MaxPath)throw new WorkspaceRefused(STATUS_NAME_TOO_LONG);
            if(row.Node?.Children!=null)foreach(var child in row.Node.Children.Values)
                remaining.Push((child,row.Depth+1,row.Length+1+child.Name.Length));
        }
    }
}
