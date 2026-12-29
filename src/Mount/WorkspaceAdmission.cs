using System.Text;
using static Fsp.FileSystemBase;
using static Apfs.Mount.WorkspaceTree;

namespace Apfs.Mount;

// The dispatcher serializes changes. Each check returns the remaining
// logical bytes if accepted. No reservation is consumed until log commit.
// CheckLength sees the proposed metadata with the old page table, before
// appending anything. The actual offsets are private to the journal.
internal interface IWorkspaceAdmission
{
    long CapacityBytes {get;}
    long Check(WorkspaceManifest candidate);
    long CheckLength(WorkspaceManifest current,WorkspaceContent update,long length);
}

internal sealed class BlankVolumeAdmission:IWorkspaceAdmission
{
    internal const int Page=4096,MaxItems=1536;
    internal const ushort FixedNameLength=120;
    internal ushort ComponentLimit=>standalone?Apfs.Core.WindowsNames.MaxPreservedLength:FixedNameLength;
    // Standalone saves rebuild their catalog. Revisions of fixed-size
    // volumes must still fit their original transaction geometry.
    internal const int StandaloneItems=32_768;
    static readonly ulong Epoch=(ulong)DateTime.UnixEpoch.ToFileTimeUtc();
    public long CapacityBytes {get;}
    readonly bool standalone;
    internal bool Standalone=>standalone;
    internal bool Wide=>standalone && CapacityBytes>(long)WorkspaceData.MaxBlocks*WorkspaceData.Page;

    // A local drive exports to a fresh catalog. Windows still forbids
    // duplicate spellings in one parent, regardless of the APFS hash.
    sealed class Siblings:IEqualityComparer<WorkspaceName>
    {
        internal static readonly Siblings Instance=new();
        public bool Equals(WorkspaceName? x,WorkspaceName? y)=>ReferenceEquals(x,y) ||
            x!=null && y!=null && x.Parent==y.Parent && StringComparer.OrdinalIgnoreCase.Equals(x.Name,y.Name);
        public int GetHashCode(WorkspaceName value)=>
            HashCode.Combine(value.Parent,StringComparer.OrdinalIgnoreCase.GetHashCode(value.Name));
    }

    // The caller has already deducted fixed structures and COW headroom.
    // Charge one extra page per name for variable catalog and index costs.
    internal BlankVolumeAdmission(int pageBudget,bool standalone=false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageBudget);
        CapacityBytes=(long)pageBudget*Page;
        if(standalone && CapacityBytes>(long)WorkspaceData.WideBlocks*WorkspaceData.Page)
            throw new ArgumentOutOfRangeException(nameof(pageBudget));
        this.standalone=standalone;
    }

    static bool Time(ulong time)=>time>Epoch && time-Epoch<=long.MaxValue/100;

    internal static bool Supported(uint attrs,bool folder,bool standalone)
    {
        if(folder)
        {
            if(standalone)attrs&=~(Hidden|WindowsFileHints.Allowed(folder));
            return (attrs&~Archive)==WorkspaceTree.Directory;
        }
        if(attrs is Normal or Archive)return true;
        const uint optional=ReadOnly|Hidden|WindowsFileHints.Mask;
        return standalone && (attrs&optional)!=0 && (attrs&~(optional|Archive))==0;
    }

    internal static void Metadata(WorkspaceContent value,bool standalone=false)
    {
        if(!Supported(value.Attributes,value.Data==null,standalone && value.Key!=1))
            throw new WorkspaceRefused(STATUS_NOT_SUPPORTED);
        if(!Time(value.Creation) || !Time(value.Access) || !Time(value.Write) || !Time(value.Change))
            throw new WorkspaceRefused(STATUS_INVALID_PARAMETER);
    }

    void CheckName(WorkspaceName entry)
    {
        if(entry.Name is {} name && name.Length>ComponentLimit)throw new WorkspaceRefused(STATUS_NAME_TOO_LONG);
        if(!entry.Portable)throw new WorkspaceRefused(STATUS_OBJECT_NAME_INVALID);
    }

    // Transaction publication has a stricter format than a standalone
    // export. Retain its existing one-name-per-directory-hash rule.
    internal static bool AddFixedSpelling(string name,HashSet<uint> seen)=>
        name.Length<=FixedNameLength && seen.Add(Bucket(name));

    static uint Bucket(string name)
    {
        uint crc=uint.MaxValue;
        foreach(var scalar in name.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            crc^=(uint)scalar.Value;
            for(int bit=0;bit<32;bit++)crc=(crc>>1)^((crc&1)!=0?0x82f63b78u:0u);
        }
        return crc<<10;
    }

    public long Check(WorkspaceManifest candidate)=>CheckVisible(candidate,FirstNew);

    // A continuation supplies the complete live namespace, including original
    // keys starting at 2. A blank volume can only contain freshly issued keys.
    internal long CheckMerged(WorkspaceManifest candidate)=>CheckVisible(candidate,2);

    // The dispatcher normally checks one revision at a time. Reuse only
    // empty table storage, never a validation result or a previous entry.
    // A concurrent caller gets its own scratch tables.
    sealed class Tables(bool local)
    {
        internal readonly Dictionary<ulong,WorkspaceName> Nodes=[];
        internal readonly HashSet<WorkspaceName>? Names=local?new(Siblings.Instance):null;
        internal readonly HashSet<(ulong,uint)>? Buckets=local?null:new();
        internal void Clear()
        {
            Nodes.Clear();
            Names?.Clear();
            Buckets?.Clear();
        }
    }
    Tables? spare;

    long CheckVisible(WorkspaceManifest candidate,ulong first)
    {
        if(candidate.Names.Length>(standalone?StandaloneItems:MaxItems))throw new WorkspaceRefused(STATUS_DISK_FULL);
        var tables=Interlocked.Exchange(ref spare,null)??new Tables(standalone);
        try{return Inspect(candidate,first,tables);}
        finally
        {
            tables.Clear();
            Interlocked.CompareExchange(ref spare,tables,null);
        }
    }

    long Inspect(WorkspaceManifest candidate,ulong first,Tables tables)
    {
        var nodes=tables.Nodes;
        var siblings=tables.Names;
        var buckets=tables.Buckets;
        int size=candidate.Names.Length;
        nodes.EnsureCapacity(size);
        siblings?.EnsureCapacity(size);
        buckets?.EnsureCapacity(size);
        foreach(var entry in candidate.Names)
        {
            if(entry.Deleted || entry.Key<first || !nodes.TryAdd(entry.Key,entry))
                throw new WorkspaceRefused(STATUS_NOT_SUPPORTED);
            CheckName(entry);
            bool unique=siblings?.Add(entry)??buckets!.Add((entry.Parent,Bucket(entry.Name)));
            if(!unique)throw new WorkspaceRefused(STATUS_OBJECT_NAME_COLLISION);
        }
        foreach(var entry in candidate.Names)
        {
            int depth=1;
            for(ulong parent=entry.Parent;parent!=1;)
            {
                if(++depth>32)throw new WorkspaceRefused(STATUS_NAME_TOO_LONG);
                if(!nodes.TryGetValue(parent,out var dir) || !dir.Folder)
                    throw new WorkspaceRefused(STATUS_OBJECT_PATH_NOT_FOUND);
                parent=dir.Parent;
            }
        }
        foreach(var value in candidate.Contents)
        {
            if(value.Key!=1 && (!nodes.Remove(value.Key,out var entry) || entry.Folder!=(value.Data==null)))
                throw new WorkspaceRefused(STATUS_NOT_SUPPORTED);
            Metadata(value,standalone);
        }
        if(nodes.Count!=0)throw new WorkspaceRefused(STATUS_NOT_SUPPORTED);
        return Remaining(candidate);
    }

    public long CheckLength(WorkspaceManifest current,WorkspaceContent update,long length)
    {
        // The admitted namespace and all other metadata are unchanged.
        Metadata(update,standalone);
        if(update.Key<FirstNew || update.Data==null || length<0)throw new WorkspaceRefused(STATUS_INVALID_PARAMETER);
        return Remaining(current,update.Key,length);
    }

    internal static long Pages(long bytes)
    {
        if(bytes<0)throw WorkspaceRefused.Invalid();
        return bytes==0?0:1+(bytes-1)/Page;
    }

    long Remaining(WorkspaceManifest manifest,ulong key=0,long length=0)
    {
        long pages=CapacityBytes/Page-manifest.Names.Length;
        bool found=key==0;
        foreach(var item in manifest.Contents)
        {
            if(item.Data==null)continue;
            long bytes=item.Data.Length;
            if(item.Key==key){bytes=length;found=true;}
            pages-=Pages(bytes);
            if(pages<0)throw new WorkspaceRefused(STATUS_DISK_FULL);
        }
        if(!found)throw new WorkspaceRefused(STATUS_INVALID_PARAMETER);
        if(pages<0)throw new WorkspaceRefused(STATUS_DISK_FULL);
        return pages*Page;
    }
}
