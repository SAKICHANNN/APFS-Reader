using System.Text;
namespace Apfs.Core;

/// Summary over unreachable records whose parent is known to have lost directory
/// pages. An eligible layout is only a hint, never evidence of the file's bytes.
public sealed record DetachedStats(int Considered,int NoName,int Ambiguous,int Unsupported,int InvalidLayout,
    int Overlap,int Eligible,bool BudgetExceeded);

internal sealed record DetachedFile(ulong Parent,string Name,ulong Id,long Length,ExtentData Data);

internal sealed class DetachedIndex(DetachedStats stats,Dictionary<(ulong,string),DetachedFile> entries,
    Dictionary<(ulong,string),(long Length,string Reason)> declined)
{
    internal static readonly DetachedIndex Empty=new(new(0,0,0,0,0,0,0,false),[],[]);
    internal static readonly DetachedIndex Limited=new(new(0,0,0,0,0,0,0,true),[],[]);
    internal DetachedStats Stats=>stats;
    internal IEnumerable<DetachedFile> Items=>entries.Values;
    internal DetachedFile? Find(ulong parent,string name,long length)=>
        entries.TryGetValue((parent,name),out var file) && file.Length==length && file.Data.Restriction==null ? file : null;
    internal string? DeclineReason(ulong parent,string name,long length)=>
        declined.TryGetValue((parent,name),out var row) && row.Length==length ? row.Reason :
        entries.TryGetValue((parent,name),out var file) && file.Length==length ? file.Data.Restriction : null;
}

internal sealed partial class FileTree
{
    const int MaxDetachedNames=64<<20;
    const int MaxDetachedRuns=2_000_000;
    const int MaxDetachedRecords=300_000;
    long detachedNameBudget;

    // INO_EXT_TYPE_NAME describes the primary link. Even a valid primary name
    // cannot stand in for a missing directory record. Keep these names private.
    string? RememberName(ReadOnlySpan<byte> value)
    {
        if(detachedNameBudget>MaxDetachedNames || value.Length is <2 or >1024 ||
           value[^1]!=0 || value[..^1].IndexOfAny((byte)0,(byte)'/')>=0)return null;
        detachedNameBudget+=32+2*value.Length;
        try
        {
            var name=Bytes.Utf8.GetString(value[..^1]);
            return name is "." or ".."?null:name;
        }
        catch(DecoderFallbackException){return null;}
    }

    DetachedIndex FindDetached(Entry root)
    {
        if(detachedNameBudget>MaxDetachedNames || countRuns>MaxDetachedRuns || evidenceIncomplete)return DetachedIndex.Limited;
        var parents=new HashSet<ulong>();
        void Include(Entry d)
        {
            if(d.MissingBranches>0 && d.ReportedChildren>d.Children.Count)parents.Add(d.ObjectId);
        }
        Include(root);
        foreach(var e in root.Descendants())
        {
            cancel.ThrowIfCancellationRequested();
            if(e.IsFolder)Include(e);
        }
        if(parents.Count==0)return DetachedIndex.Empty;

        // Limit these sets to potential candidates. Account for every recorded
        // incoming link, including references from unreachable directories.
        var ids=new HashSet<ulong>();
        var claims=new Dictionary<(ulong,string),ulong>();
        foreach(var (id,inode) in inodes)
        {
            cancel.ThrowIfCancellationRequested();
            if(!parents.Contains(inode.Parent))continue;
            if(inode.Kind==EntryKind.File)ids.Add(id);
            if(inode.PrimaryName is {} name)
            {
                var claim=(inode.Parent,name);
                if(!claims.TryAdd(claim,id))claims[claim]=0;
            }
            if(ids.Count>MaxDetachedRecords || claims.Count>MaxDetachedRecords)return DetachedIndex.Limited;
        }
        foreach(var (parent,links) in byParent)
        {
            bool relevant=parents.Contains(parent);
            foreach(var link in links)
            {
                cancel.ThrowIfCancellationRequested();
                ids.Remove(link.Id);
                if(relevant)claims.Remove((parent,link.Name));
            }
        }
        if(ids.Count==0)return DetachedIndex.Empty;
        var shared=new HashSet<ulong>();
        void OtherOwner(ulong id)
        {
            if(id!=0 && ids.Contains(id))shared.Add(id);
        }
        foreach(var (id,inode) in inodes)
        {
            cancel.ThrowIfCancellationRequested();
            if(inode.Private!=id)OtherOwner(inode.Private);
        }
        foreach(var a in attributes.Values)
        {
            cancel.ThrowIfCancellationRequested();
            OtherOwner(a.CompressionId);OtherOwner(a.ResourceId);
            if(a.Extras!=null)foreach(var ext in a.Extras.Values)OtherOwner(ext.Id);
        }

        progress?.Report(new("检查缺失目录项的区段范围",0,ids.Count));
        var overlap=new OverlapIndex(streams.Values,countRuns,cancel);
        var accepted=new Dictionary<(ulong,string),DetachedFile>();
        var declined=new Dictionary<(ulong,string),(long,string)>();
        int unnamed=0,ambiguous=0,unsupported=0,invalid=0,overlaps=0;
        foreach(var id in ids)
        {
            cancel.ThrowIfCancellationRequested();
            var file=inodes[id];
            if(file.PrimaryName is not {} name){unnamed++;continue;}
            var key=(file.Parent,name);
            if(id==0 || claims.GetValueOrDefault(key)!=id){ambiguous++;continue;}
            var attr=attributes.GetValueOrDefault(id);
            if(id<16 || file.ReferenceCount!=1 || file.HasSiblingEvidence || siblingSlots.ContainsKey(key) ||
               file.Private!=id || shared.Contains(id) ||
               !file.HasStream || file.Size<=0 || file.Holes!=0 || file.Flags is not (0 or 0x8000) ||
               file.Bsd!=0 || attr?.Special==true || attr?.Compression!=null || attr?.CompressionId>0 ||
               attr?.Resource!=null || attr?.ResourceId>0)
            {
                unsupported++;
                declined[key]=(file.Size,"独立记录不满足单一普通数据流条件。");
                continue;
            }
            try
            {
                var data=Stream(id,file.Size,record:false);
                if(data.Allocated!=file.Allocated || data.Allocated-file.Size>=disk.Size ||
                   allocations.Complete && data.Allocation!=AllocationCheck.Matched)
                {
                    invalid++;
                    declined[key]=(file.Size,"分配量、区段归属或长度不符。");
                    continue;
                }
                if(!overlap.Unique(streams[id],cancel))
                {
                    overlaps++;
                    declined[key]=(file.Size,"数据块与其他已知区段重叠。");
                    continue;
                }
                accepted.Add(key,new(file.Parent,name,id,file.Size,data));
            }
            catch(Exception ex)when(ex is InvalidDataException or OverflowException or NotSupportedException)
            {
                invalid++;
                declined[key]=(file.Size,ex is OverflowException?"区段位置或大小超出范围。":ex.Message);
            }
        }
        return new(new(ids.Count,unnamed,ambiguous,unsupported,invalid,overlaps,accepted.Count,false),accepted,declined);
    }

    // Include all known positive extents, even from other detached records.
    // For [a,b), number of overlaps = starts before b minus ends at/before a.
    // The only acceptable hit is the run itself. This deliberately rejects
    // legitimate sharing too. Lost metadata cannot be tested for overlaps.
    internal sealed class OverlapIndex
    {
        readonly long[] starts,ends;
        readonly int count;
        internal OverlapIndex(IEnumerable<List<Run>> lists,int capacity,CancellationToken cancel)
        {
            starts=new long[capacity];ends=new long[capacity];
            foreach(var list in lists)
                foreach(var r in list)
                {
                    if((count&4095)==0)cancel.ThrowIfCancellationRequested();
                    if(r.Physical<=0 || r.Count<=0)continue;
                    starts[count]=r.Physical;
                    ends[count]=r.Count>long.MaxValue-r.Physical?long.MaxValue:r.Physical+r.Count;
                    count++;
                }
            Array.Sort(starts,0,count);cancel.ThrowIfCancellationRequested();
            Array.Sort(ends,0,count);
        }
        int Before(long[] values,long limit)
        {
            int low=0,high=count;
            while(low<high)
            {
                int mid=low+(high-low)/2;
                if(values[mid]<limit)low=mid+1;else high=mid;
            }
            return low;
        }
        internal bool Unique(IEnumerable<Run> spans,CancellationToken cancel)
        {
            foreach(var span in spans)
            {
                cancel.ThrowIfCancellationRequested();
                if(span.Physical<=0 || span.Count<=0 ||
                    Before(starts,checked(span.Physical+span.Count))-Before(ends,checked(span.Physical+1))!=1)
                    return false;
            }
            return true;
        }
    }
}
