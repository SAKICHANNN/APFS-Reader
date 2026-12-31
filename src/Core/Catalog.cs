using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using static Apfs.Core.Bytes;
namespace Apfs.Core;

public enum EntryKind { Folder, File, SymbolicLink, Special, Missing, Ambiguous }

public sealed class MacAttribute
{
    public const string ResourceName="com.apple.ResourceFork";
    public string Name {get;}
    public long Length {get;}
    public bool Resource=>Name==ResourceName;
    public bool IsEmbedded=>Data is Embedded;
    /// <summary>Inline value with only the APFS embedded flag set.</summary>
    public bool IsPlainEmbedded=>Data is Embedded {PlainAttribute:true};
    public string? Problem=>issue??Data?.MappingRestriction;
    readonly string? issue;
    public bool Readable=>Data!=null && Problem==null;
    public AllocationCheck? Allocation=>Data?.Allocation;
    internal Content? Data {get;}
    internal MacAttribute(string name,long length,Content? data,string? issue)
    { Name=name;Length=length;Data=data;this.issue=issue; }
}

/// Only a path reachable through directory records is admitted to the normal tree.
public sealed class Entry
{
    public string Name { get; }
    public string OriginalName { get; }
    public ulong ObjectId { get; }
    public EntryKind Kind { get; }
    public bool IsFolder=> Kind==EntryKind.Folder;
    public long Length {get;}
    // Per directory slot. A hard link may be reliable even if another path is disputed.
    public string? IdentityNotice {get;internal set;}
    public bool NeedsNameReview=>IdentityNotice!=null || Kind==EntryKind.Ambiguous;
    public string? Problem {get=>field??Data?.MappingRestriction;internal set;}
    public bool Readable => Kind==EntryKind.File && Data!=null && Problem==null;
    public bool UsesCompression=>Data is Compression or ExternalCompression or ExternalForkCompression;
    /// The decoder must recheck the separate 16-byte header on each read.
    public bool HasExternalCompressionHeader=>Data?.HeaderMapping!=null;
    public IReadOnlyList<MacAttribute> Attributes {get;internal set;}=Array.Empty<MacAttribute>();
    public MacAttribute? Resource=>Attributes.Count==0?null:Attributes.FirstOrDefault(v=>v.Resource);
    public bool Renamed => !string.Equals(Name,OriginalName,StringComparison.Ordinal);
    public DateTime? CreatedUtc {get;}
    public DateTime? ModifiedUtc {get;}
    public InodeInfo? Inode {get;internal init;}
    public DateTime? ChangedUtc=>Inode?.Changed.Utc;
    public DateTime? AccessedUtc=>Inode?.Accessed.Utc;
    // Only ordinary file paths observed in this exact catalog can be joined.
    // A clone sharing extents is a different inode. Never merge by name or length.
    internal IReadOnlyList<Entry>? NameSet {get;set;}
    public int VisibleNames=>Kind!=EntryKind.File?0:NameSet?.Count??1;
    public bool LinkCountDiffers=>Kind==EntryKind.File && Inode!=null && Inode.LinkCount!=VisibleNames;
    public IReadOnlyList<Entry> FileNames=>NameSet??(Kind==EntryKind.File?[this]:Array.Empty<Entry>());
    public Entry? Parent {get;}
    public string Path {get;}
    // APFS forbids '/' in an individual component. A literal '\' in an
    // original name is not a separator in this representation.
    public string OriginalPath
    {
        get
        {
            var parts=new Stack<string>();
            for(var e=this;e.Parent!=null;e=e.Parent)parts.Push(e.OriginalName);
            return "/"+string.Join('/',parts);
        }
    }
    public int MissingBranches {get;internal set;}
    public int? ReportedChildren {get;internal set;}
    public string Status => Problem ?? (MissingBranches>0?"目录有缺口":IsFolder ? "文件夹" : Data?.Description ?? "不可读取");
    public AllocationCheck? Allocation=>Data?.Allocation;
    public IReadOnlyList<Entry> Children => children;
    Entry[] children=[];
    internal Content? Data {get;}
    internal Entry(Entry? parent,string name,string originalName,ulong id,EntryKind kind,long size,
        DateTime? created,DateTime? modified,Content? content,string? problem)
    {
        Parent=parent;Name=name;OriginalName=originalName;ObjectId=id;Kind=kind;Length=size;
        CreatedUtc=created;ModifiedUtc=modified;Data=content;Problem=problem;
        Path=parent==null?@"\":parent.Parent==null?@"\"+name:parent.Path+@"\"+name;
    }
    internal void Populate(List<Entry> list)
    {
        list.Sort((a,b)=>StringComparer.OrdinalIgnoreCase.Compare(a.Name,b.Name));
        children=list.ToArray();
    }
    public Entry? Child(string name)
    {
        int i=After(name)-1;
        return i>=0 && StringComparer.OrdinalIgnoreCase.Equals(children[i].Name,name) ? children[i] : null;
    }
    public int After(string marker)
    {
        int lo=0,hi=children.Length;
        while(lo<hi)
        {
            int mid=lo+(hi-lo)/2;
            if(StringComparer.OrdinalIgnoreCase.Compare(children[mid].Name,marker)<=0)lo=mid+1;
            else hi=mid;
        }
        return lo;
    }
    public IEnumerable<Entry> Descendants()
    {
        var q=new Queue<Entry>();q.Enqueue(this);
        while(q.TryDequeue(out var d))
        {
            foreach(var e in d.children) {yield return e;if(e.IsFolder)q.Enqueue(e);}
        }
    }
    public override string ToString()=>Name;
}

public static partial class WindowsNames
{
    // A longer component needs a generated alias when projected on Windows.
    public const ushort MaxPreservedLength=240;
    static readonly HashSet<string> Devices = new("CON PRN AUX NUL CLOCK$ CONIN$ CONOUT$".Split(' '),StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> Names=Devices.GetAlternateLookup<ReadOnlySpan<char>>();
    public static bool Reserved(string n)=>IsReserved(n);
    internal static bool IsReserved(ReadOnlySpan<char> n)
    {
        int dot=n.IndexOf('.');
        var s=(dot<0?n:n[..dot]).TrimEnd();
        return Names.Contains(s) || (s.Length==4 && (s[..3].Equals("COM",StringComparison.OrdinalIgnoreCase) ||
            s[..3].Equals("LPT",StringComparison.OrdinalIgnoreCase)) && "0123456789¹²³".Contains(s[3]));
    }
}

internal sealed class WinNames
{
    readonly HashSet<string> taken=new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string,int>? next;
    static string Limit(string text,int count)
    {
        if(text.Length<=count)return text;
        if(count<=0)return "";
        return text[..(char.IsHighSurrogate(text[count-1])?count-1:count)];
    }
    public string Assign(string raw,ulong oid)
    {
        Need(!string.IsNullOrEmpty(raw) && raw is not ("." or "..") && !raw.Contains('/') && !raw.Contains('\0'),"目录名称无效。");
        string name=raw.Normalize(NormalizationForm.FormC);
        // Keep the normalized string when no character needs escaping.
        StringBuilder? escaped=null;
        int start=0,end=name.AsSpan().TrimEnd(" .").Length;
        for(int j=0;j<name.Length;j++)
        {
            char c=name[j];
            if(c<32 || "\"*:<>?\\|".Contains(c) || j>=end || c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')
            {
                escaped??=new StringBuilder(name.Length);
                escaped.Append(name,start,j-start).Append('~').Append(((int)c).ToString("X4"));
                start=j+1;
            }
        }
        if(escaped!=null)name=escaped.Append(name.AsSpan(start)).ToString();
        if(WindowsNames.Reserved(name)) name="_"+name;
        if(name.Length<=WindowsNames.MaxPreservedLength && taken.Add(name))return name;
        string ext=System.IO.Path.GetExtension(name);
        if(ext.Length>28)ext="";
        string stem=name[..(name.Length-ext.Length)];
        string label=$"~{oid:x}";
        name=Limit(stem,WindowsNames.MaxPreservedLength-label.Length-ext.Length)+label+ext;
        if(taken.Add(name))return name;
        // A case-sensitive directory can contain many links to one inode
        // that differ only in case. Track each truncated alias family rather
        // than probing all prior aliases again for every name.
        string prefix=Limit(stem,WindowsNames.MaxPreservedLength-label.Length-ext.Length-7)+label;
        string group=prefix+'\0'+ext;
        next??=new(StringComparer.OrdinalIgnoreCase);
        for(int i=next.GetValueOrDefault(group,1);i<=0xffffff;i++)
        {
            string candidate=prefix+"-"+i.ToString("x6")+ext;
            if(!taken.Add(candidate))continue;
            next[group]=i+1;
            return candidate;
        }
        throw new InvalidDataException("同名记录过多。");
    }
}

internal abstract class Content
{
    internal virtual ExtentData? Mapping=>null;
    // A data fork may be encoded in one extent stream and described by a
    // second one. A header can be the only external part if the fork is inline.
    internal virtual ExtentData? HeaderMapping=>null;
    internal string? MappingRestriction=>Mapping?.Restriction??HeaderMapping?.Restriction;
    internal bool BlockedBy(HashSet<ExtentData> conflicts)=>
        Mapping is {} main && conflicts.Contains(main) || HeaderMapping is {} header && conflicts.Contains(header);
    internal abstract void Read(ISource source,long offset,Span<byte> buffer);
    internal virtual string Description => "可读取";
    internal virtual AllocationCheck Allocation=>AllocationCheck.NoExternalData;
}

internal sealed class Inline(byte[] data,string description) : Content
{
    internal override string Description=>description;
    internal override void Read(ISource source,long offset,Span<byte> buffer)=>data.AsSpan(checked((int)offset),buffer.Length).CopyTo(buffer);
}

// The bytes of an embedded attribute are part of a file-system leaf. Store a
// bounded location and one shared page digest, not cached payload bytes. In
// particular, two reads made by verified copy must traverse the source twice.
internal sealed class Embedded(long block,int pageSize,int start,int count,byte[] fingerprint):Content
{
    internal bool PlainAttribute {get;init;}
    internal int Length=>count;
    internal override string Description=>"内联属性";
    internal override void Read(ISource source,long offset,Span<byte> buffer)
    {
        Bounds.Require(count,offset,buffer.Length);
        var page=ArrayPool<byte>.Shared.Rent(pageSize);
        try
        {
            Span<byte> bytes=page.AsSpan(0,pageSize);
            source.Read(checked(block*pageSize),bytes);
            Span<byte> current=stackalloc byte[32];
            SHA256.HashData(bytes,current);
            if(!current.SequenceEqual(fingerprint))throw new IOException("内联文件或属性所在的目录页已变化，读取已停止。");
            bytes.Slice(checked(start+(int)offset),buffer.Length).CopyTo(buffer);
        }
        finally{ArrayPool<byte>.Shared.Return(page,true);}
    }
}

internal readonly record struct Run(long Logical,long Physical,long Count);
// A verified source already reads and authenticates a larger physical unit.
// It can consume several slices of the SAME unit within one logical read.
// The source receives only validated runs and must never retain the window
// across calls, including consecutive reads of the same file.
internal interface IVerifiedExtentSource
{
    void ReadExtents(ReadOnlySpan<Run> parts,long offset,Span<byte> destination,CancellationToken cancel);
}

internal sealed class ExtentData : Content
{
    readonly Run[] runs;
    readonly SpaceAccess? access;
    internal ReadOnlySpan<Run> Parts=>runs;
    internal override ExtentData Mapping=>this;
    internal string? Restriction=>access?.Denial(this);
    internal long Allocated {get;}
    internal AllocationCheck CheckValue {get;set;}=AllocationCheck.NotChecked;
    internal override AllocationCheck Allocation=>access?.State?.Index?.Conflicts.Contains(this)==true?
        AllocationCheck.IndexOverlap:Restriction!=null?AllocationCheck.Conflict:CheckValue;
    internal override string Description => sparse?"稀疏文件":runs.Length>1?"多段文件":"可读取";
    readonly bool sparse;
    internal ExtentData(IEnumerable<Run> parts,long length,long capacity,int blockSize,long sparseBytes=0,SpaceAccess? policy=null)
    {
        access=policy;
        runs=parts.OrderBy(p=>p.Logical).ToArray();
        long end=0,holes=0;
        Need(length>=0 && length<=0x7fff_ffff_ffff_0000L && sparseBytes>=0,"数据流长度无效。");
        foreach(var r in runs)
        {
            Need(r.Logical==end && r.Count>0 && r.Count%blockSize==0,"文件区段有缺口或重叠。");
            if(r.Physical==0)holes=checked(holes+r.Count);
            else
            {
                Need(r.Physical>0 && r.Physical%blockSize==0,"文件数据地址未对齐。");
                Bounds.Require(capacity,r.Physical,r.Count);
            }
            end=checked(end+r.Count);
        }
        Need(end>=length,"文件数据区段缺失。");
        Need(holes==sparseBytes,"稀疏文件空洞与记录不匹配。");
        Allocated=end-holes;sparse=holes!=0;
    }

    internal override void Read(ISource source,long offset,Span<byte> buffer)=>Read(source,offset,buffer,default);
    internal void Read(ISource source,long offset,Span<byte> buffer,CancellationToken cancel)
    {
        if(Restriction is {} issue)throw new InvalidDataException(issue);
        int l=0,h=runs.Length;
        while(l<h)
        {
            int m=(l+h)/2;
            if(runs[m].Logical+runs[m].Count<=offset) l=m+1;
            else h=m;
        }
        if(l<runs.Length && !buffer.IsEmpty && source is IVerifiedExtentSource verified &&
            (cancel.CanBeCanceled || buffer.Length>runs[l].Logical+runs[l].Count-offset))
        {
            verified.ReadExtents(runs.AsSpan(l),offset,buffer,cancel);
            return;
        }
        while(!buffer.IsEmpty)
        {
            if(l>=runs.Length)throw new InvalidDataException("文件数据不完整。");
            var r=runs[l++];
            long at=offset-r.Logical;
            Need(at>=0 && at<r.Count,"文件区段超出范围。");
            int count=(int)Math.Min(buffer.Length,r.Count-at);
            if(r.Physical==0)buffer[..count].Clear();
            else
            {
                // 仅合并本次请求内连续的实块。保留原区段供归属、版本和冲突检查使用。
                // 合并后不超过助手的一次传输，不为凑满窗口而切开下一段。
                const int limit=1024*1024;
                long physical=checked(r.Physical+at);
                while(count<buffer.Length && count<limit && l<runs.Length)
                {
                    var next=runs[l];
                    if(next.Physical==0 || next.Logical!=checked(offset+count) ||
                        next.Physical!=checked(physical+count))break;
                    int take=(int)Math.Min(buffer.Length-count,next.Count);
                    if(take>limit-count)break;
                    count+=take;
                    l++;
                }
                source.Read(physical,buffer[..count]);
            }
            buffer=buffer[count..];offset+=count;
        }
    }
}

public sealed record CatalogStats(int Mappings,int IndexPages,int TreePages,int RegularInodes,int UnreachableFiles,
    int VisibleFiles,int ReadableFiles,int Folders,int Unavailable,long VisibleBytes)
{
    public int FoldersWithGaps {get;init;}
    public int LocatedBranches {get;init;}
    public int MultiNameFiles {get;init;}
    public int AdditionalNames {get;init;}
    public int DistinctVisibleFiles=>VisibleFiles-AdditionalNames;
    public int DifferentLinkCounts {get;init;}
    // These count visible directory paths, not records, objects or callbacks.
    public int AmbiguousPaths {get;init;}
    public int IdentityNotices {get;init;}
    public int PathsToReview=>AmbiguousPaths+IdentityNotices;
}

// Optional, latched health signal. Polling must not perform I/O, acquire
// locks or fire callbacks, including on the cached verification path.
internal interface ISourceInterruption
{
    string? InterruptionReason {get;}
}

public sealed class Catalog
{
    public VolumeHeader Volume {get;}
    public bool Historical {get;}
    public Snapshot? Snapshot {get;internal set;}
    public ContainerSpace? Space {get;internal set;}
    public VolumeSpace VolumeSpace=>Volume.Space(BlockSize,Capacity);
    public long? ExplorerFreeBytes=>IndexProtection==null && SpaceReview?.Consistent!=false && Snapshot==null && !Historical && Volume.QuotaBlocks==0 &&
        Space?.FreeBytes is long free && VolumeSpace.AllocatedBytes is long used && free<=Capacity-used?free:null;
    public ScanLog Log {get;}
    public Entry Root {get;}
    internal CatalogStats Initial {get;}
    internal SpaceAccess Access {get;}
    internal IndexCoverage Metadata {get;}
    public IndexProtection? IndexProtection=>Access.State?.Index?.Report;
    public SpaceReview? SpaceReview=>Access.Current?.Review;
    public CatalogStats Stats=>Access.State?.Stats??Initial;
    public AllocationReport Allocations {get;}
    internal DetachedIndex Detached {get;}
    public DetachedStats DetachedSummary=>Access.State?.Detached??Detached.Stats;
    public int BlockSize {get;}
    public long Capacity {get;}
    public string Quality=> Snapshot!=null ? Partial ? "卷快照 · 部分可用" : "卷快照" :
        Partial ? (Historical?"历史目录 · 部分可用":"部分目录") : Historical?"历史检查点":"已读取目录";
    public bool Partial=>Log.Partial||SpaceReview?.Consistent==false||IndexProtection!=null;
    public bool NeedsAttention=>Partial||Historical;
    readonly ISource source;
    readonly Action<CancellationToken> check;
    readonly object gate=new();
    long nextCheck;
    Exception? fault;
    string? Interruption=>(source as ISourceInterruption)?.InterruptionReason;
    public bool Faulted=>Volatile.Read(ref fault)!=null || Interruption!=null;
    public string? Failure=>Volatile.Read(ref fault)?.Message??Interruption;
    public event Action<string>? Invalidated;
    internal Catalog(Blocks blocks,VolumeHeader volume,ScanLog log,Entry root,CatalogStats stats,bool historical,
        Action<CancellationToken> stable,AllocationReport allocations,DetachedIndex detached,long[] index)
    {
        source=blocks.Source;BlockSize=blocks.Size;Capacity=blocks.Capacity;
        Metadata=new(index,blocks.Size,blocks.Pool);
        Volume=volume;Log=log;Root=root;Initial=stats;Access=blocks.Access;Historical=historical;check=stable;Allocations=allocations;
        Detached=detached;
    }
    public Entry? Find(string path)
    {
        if(string.IsNullOrEmpty(path) || path is @"\" or "/")return Root;
        var current=Root;
        var text=path.AsSpan();
        foreach(var range in text.SplitAny(@"\/"))
        {
            var part=text[range];
            if(part.IsEmpty)continue;
            if(part is "." or ".." || part.Contains(':') || !current.IsFolder)return null;
            // Same upper bound as Entry.Child/After, without allocating a string per component.
            var children=current.Children;
            int lo=0,hi=children.Count;
            while(lo<hi)
            {
                int mid=lo+(hi-lo)/2;
                if(children[mid].Name.AsSpan().CompareTo(part,StringComparison.OrdinalIgnoreCase)<=0)lo=mid+1;
                else hi=mid;
            }
            if(lo==0 || !part.Equals(children[lo-1].Name,StringComparison.OrdinalIgnoreCase))return null;
            current=children[lo-1];
        }
        return current;
    }
    public void Verify(bool force=true,CancellationToken cancel=default)
    {
        if(Volatile.Read(ref fault) is Exception e)throw new IOException("已停止读取。"+e.Message,e);
        if(Interruption is string reason)throw new IOException(reason);
        if(!force && Environment.TickCount64<Volatile.Read(ref nextCheck))return;
        try
        {
            lock(gate)
            {
                if(fault!=null)throw new IOException(fault.Message);
                if(Interruption is string interrupted)throw new IOException(interrupted);
                if(!force && Environment.TickCount64<nextCheck)return;
                check(cancel);
                if(Interruption is string changed)throw new IOException(changed);
                if(Volatile.Read(ref fault) is Exception stopped)
                    throw new IOException("核对期间来源已停止读取。",stopped);
                Volatile.Write(ref nextCheck,Environment.TickCount64+3000);
            }
        }
        catch(Exception ex) when(ex is not OperationCanceledException){Invalidate(ex);throw;}
    }
    internal void Invalidate(Exception error)
    {
        // Faulted may already be true before the interruption worker arrives.
        // Only the exception slot arbitrates the one invalidation event.
        if(Interlocked.CompareExchange(ref fault,error,null)!=null || Invalidated is not {} handlers)return;
        // A listener can fail while closing its own view. The other mounts
        // still need the first loss notification, even with idle clients.
        foreach(Action<string> observer in handlers.GetInvocationList())
        {
            try{observer(error.Message);}
            catch(Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("通知卷已断开时出现异常（{0}）。",ex.GetType().Name);
            }
        }
    }
    /// A disagreement between two reads of this session is a source failure.
    /// Disagreement with a historic digest alone is not evidence of instability.
    public bool ConfirmReads(string first,string second)
    {
        if(string.Equals(first,second,StringComparison.OrdinalIgnoreCase))return true;
        Invalidate(new IOException("同一文件两次读取的 SHA-256 哈希不同。已停止读取，挂载的盘符将自动卸载。"));
        return false;
    }
    public void Read(Entry entry,long offset,Span<byte> destination,MacAttribute? attribute=null)
        =>ReadEntry(entry,offset,destination,default,attribute);
    internal void ReadCancellable(Entry entry,long offset,Span<byte> destination,CancellationToken cancel,MacAttribute? attribute=null)
    {
        try
        {
            cancel.ThrowIfCancellationRequested();
            ReadEntry(entry,offset,destination,cancel,attribute);
        }
        catch
        {
            // A prior extent may already have filled part of the caller's slice.
            destination.Clear();
            throw;
        }
    }
    void ReadEntry(Entry entry,long offset,Span<byte> destination,CancellationToken cancel,MacAttribute? attribute)
    {
        RequireEntry(entry);
        long length=PartLength(entry,attribute);
        ReadBytes((attribute?.Data??entry.Data)!,length,offset,destination,cancel);
    }
    // This is available solely to the independent manifest checker. Detached
    // objects are deliberately not Entry instances or WinFsp file nodes.
    internal void ReadDetached(DetachedFile record,long offset,Span<byte> destination)
    {
        if(!ReferenceEquals(record,Detached.Find(record.Parent,record.Name,record.Length)))
            throw new ArgumentException("独立记录不属于此卷或已被排除。");
        ReadBytes(record.Data,record.Length,offset,destination);
    }
    // A single logical request can traverse many extents and every descriptor
    // page of a compressed fork. Borrow the source for this request only.
    sealed class CancellableSource(ISource inner,CancellationToken cancel):ISource
    {
        public long Length=>inner.Length;
        public void Dispose(){}
        public void Read(long offset,Span<byte> destination)
        {
            cancel.ThrowIfCancellationRequested();
            inner.Read(offset,destination);
            cancel.ThrowIfCancellationRequested();
        }
    }
    void ReadBytes(Content data,long length,long offset,Span<byte> destination,CancellationToken cancel=default)
    {
        Bounds.Require(length,offset,destination.Length);
        Verify(false,cancel);
        try
        {
            cancel.ThrowIfCancellationRequested();
            if(offset==0 && source is IBufferedSource buffered)
            {
                buffered.BeginPass(false,cancel);
                cancel.ThrowIfCancellationRequested();
            }
            if(cancel.CanBeCanceled && source is IVerifiedExtentSource && data is ExtentData extents)
                extents.Read(source,offset,destination,cancel);
            else data.Read(cancel.CanBeCanceled?new CancellableSource(source,cancel):source,offset,destination);
            if(Interruption is string interrupted)
            {
                destination.Clear();
                throw new IOException(interrupted);
            }
            if(Volatile.Read(ref fault)!=null)throw new IOException("卷在读取过程中已断开。");
            cancel.ThrowIfCancellationRequested();
        }
        catch(OperationCanceledException e) when(cancel.IsCancellationRequested && Interruption is string reason)
        {
            // A source may latch its disconnect while fulfilling the last read.
            // Cancellation must not hide that failure from the other readers.
            var error=new IOException(reason,e);
            Invalidate(error);throw error;
        }
        catch(Exception e) when (e is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            // An ordinary read refused before data transfer must leave its
            // caller's slice untouched. ReadCancellable clears its own slice.
            Invalidate(e);throw;
        }
        // A bitmap or newer-index decision can arrive while the last source
        // request is pending. Withhold these bytes without failing other files.
        if(data.MappingRestriction is string reasonAfterRead)
        {
            destination.Clear();
            throw new IOException(reasonAfterRead);
        }
    }
    public void RequireEntry(Entry entry)
    {
        Entry top=entry;
        while(top.Parent!=null)top=top.Parent;
        if(!ReferenceEquals(top,Root))throw new ArgumentException("文件不属于此卷。");
    }
    static long PartLength(Entry entry,MacAttribute? attribute)
    {
        if(attribute==null)
        {
            if(!entry.Readable)throw new IOException(entry.Problem??"无法读取文件数据。");
            return entry.Length;
        }
        if(!entry.Attributes.Contains(attribute))throw new ArgumentException("该属性不属于选定项目。");
        if(!attribute.Readable)throw new IOException(attribute.Problem??"无法读取扩展属性。");
        return attribute.Length;
    }
    public string ComputeHash(Entry entry,CancellationToken cancel=default,Action<long>? progress=null,MacAttribute? attribute=null)
    {
        RequireEntry(entry);
        Verify(true,cancel);
        long length=PartLength(entry,attribute);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bytes=ArrayPool<byte>.Shared.Rent(1024*1024);
        try
        {
            for(long p=0;p<length;)
            {
                cancel.ThrowIfCancellationRequested();
                int n=(int)Math.Min(bytes.Length,length-p);
                ReadCancellable(entry,p,bytes.AsSpan(0,n),cancel,attribute);hash.AppendData(bytes,0,n);
                p+=n;progress?.Invoke(p);
            }
            Verify(true,cancel);
            cancel.ThrowIfCancellationRequested();
            _=PartLength(entry,attribute);
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally{ArrayPool<byte>.Shared.Return(bytes,true);}
    }
}
