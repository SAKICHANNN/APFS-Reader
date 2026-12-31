using System.Text;
using static Apfs.Core.Bytes;
namespace Apfs.Core;

internal sealed partial class FileTree
{
    const int MaxItems=2_000_000;
    const int MaxPages=500_000;
    const ulong IdMask=(1UL<<60)-1;
    readonly Blocks disk;
    readonly ObjectMap map;
    readonly VolumeHeader header;
    readonly ScanLog log;
    readonly CancellationToken cancel;
    readonly IProgress<ScanProgress>? progress;
    readonly HashSet<ulong> seen=[];
    readonly HashSet<ulong> bad=[];
    readonly Dictionary<ulong,Inode> inodes=[];
    readonly Dictionary<ulong,List<Link>> byParent=[];
    readonly Dictionary<ulong,List<Run>> streams=[];
    readonly Dictionary<ulong,Forks> attributes=[];
    readonly HashSet<long> pages=[];
    readonly Dictionary<ulong,int> directoryGaps=[];
    PhysicalIndex allocations=new("未使用独立区段引用索引。");
    long keys,expectedPages,attrBytes,nameBytes;
    int countLinks,countRuns;
    internal sealed record Inode(ulong Parent,ulong Private,EntryKind Kind,ulong Flags,InodeInfo Info,
        long Size,long Allocated,ulong SizeField,long Holes,bool HasStream,string? PrimaryName)
    {
        // j_inode_val_t.uncompressed_size is padding without INODE_HAS_UNCOMPRESSED_SIZE.
        public ulong? UncompressedSize=>(Flags&0x40000)!=0?SizeField:null;
        public uint Bsd=>Info.BsdFlags;
        public int ReferenceCount=>Info.ReferenceCount;
        internal int Incoming;
        internal bool HasSiblingEvidence;
    }
    readonly record struct Link(ulong Id,string Name,int Type,int Evidence);
    internal sealed class Forks
    {
        public Dictionary<string,(ulong Id,long Length,Embedded? Inline)>? Extras;
        public byte[]? Compression;
        public Embedded? Packed;
        public ulong CompressionId;
        public long CompressionSize;
        public Embedded? Resource;
        public ulong ResourceId;
        public long ResourceSize;
        public bool Special;
    }
    FileTree(Blocks disk,ObjectMap map,VolumeHeader header,ScanLog log,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        this.disk=disk;this.map=map;this.header=header;this.log=log;this.cancel=cancel;this.progress=progress;
    }
    internal static Catalog Read(Blocks disk,ObjectMap map,VolumeHeader header,ScanLog log,CancellationToken cancel,
        IProgress<ScanProgress>? progress,bool historical,Action<CancellationToken> verify,PhysicalIndex? allocation=null)
    {
        var job=new FileTree(disk,map,header,log,cancel,progress);
        if(allocation!=null)job.allocations=allocation;
        var root=job.Fetch();
        if(job.pages.Count!=root.TotalNodes || job.keys!=root.TotalKeys)
            log.Add("tree.count",$"目录树实际读取 {job.pages.Count:N0} 页，树头记录 {root.TotalNodes:N0} 页。");
        return job.Build(historical,verify);
    }

    // Use only the leading comparison fields (object ID, record type). The
    // upper prefix is inclusive: multiple pages may contain the same prefix.
    readonly record struct KeySpan(ulong Low,ulong High)
    {
        internal static ulong Prefix(ReadOnlySpan<byte> key)
        {
            ulong tag=key.U64(0);
            return ((tag&IdMask)<<4)|(tag>>60);
        }
        internal void Validate(TreePage node)
        {
            Need(node.Count>0 || node.Leaf,"空目录中间页。");
            ulong previous=Low;
            for(int i=0;i<node.Count;i++)
            {
                var key=Prefix(node.Key(i));
                Need(key>=previous && key<=High,"目录记录次序或所属子树不符。");
                previous=key;
            }
        }
    }
    readonly record struct Pending(ulong Id,Location Position,KeySpan Bounds);

    TreePage Fetch()
    {
        cancel.ThrowIfCancellationRequested();
        seen.Add(header.RootId);
        var rootAt=map.Lookup(header.RootId);
        Need(rootAt.Xid<=header.Xid,"根目录超出所选卷版本。");
        var root=new TreePage(disk.Object(rootAt.Block,2,rootAt.Xid,header.RootId),rootAt.Block,true,false);
        Need(root.Xid==rootAt.Xid && root.TotalNodes<=MaxPages,"目录根节点的映射无效或树过大。");
        expectedPages=root.TotalNodes;
        var pending=new List<Pending>();
        Consume(root,pending,new(0,ulong.MaxValue));
        // File-system children are virtual. Look them up as of the volume, not
        // as of the parent. Sort each level to avoid mechanical seek thrashing.
        for(int level=root.Level-1;level>=0 && pending.Count>0;level--)
        {
            var rows=pending;
            pending=[];
            rows.Sort((a,b)=>a.Position.Block.CompareTo(b.Position.Block));
            for(int first=0;first<rows.Count;)
            {
                cancel.ThrowIfCancellationRequested();
                long start=rows[first].Position.Block;
                int n=1;
                while(first+n<rows.Count && n<1048576/disk.Size && rows[first+n].Position.Block==start+n)n++;
                // Coalesce only requested neighbors. Never overread a gap to save seeks.
                var chunk=GC.AllocateUninitializedArray<byte>(n*disk.Size);
                disk.Source.Read(checked(start*disk.Size),chunk);
                for(int i=0;i<n;i++)
                {
                    var row=rows[first+i];
                    try
                    {
                        var raw=chunk.AsMemory(i*disk.Size,disk.Size);
                        Blocks.Verify(raw.Span,3,row.Position.Xid,row.Id);
                        var node=new TreePage(raw,start+i,false,false,level);
                        Need(node.Xid==row.Position.Xid,"目录映射版本不符。");
                        Consume(node,pending,row.Bounds);
                    }
                    catch(Exception e) when(e is InvalidDataException or OverflowException)
                    {BranchFailed(row.Id,e,row.Bounds);}
                }
                first+=n;
            }
        }
        return root;
    }
    void BranchFailed(ulong id,Exception e,KeySpan range)
    {
        log.Add("tree.branch",$"目录分支缺失（对象 {id}）。{e.Message}");
        if(range.Low==range.High && (range.Low&15)==9)
        {
            ulong parent=range.Low>>4;
            directoryGaps[parent]=directoryGaps.GetValueOrDefault(parent)+1;
        }
    }

    void Consume(TreePage node,List<Pending> pending,KeySpan range)
    {
        range.Validate(node);
        Need(pages.Add(node.Block),"目录页物理地址冲突。");
        if((pages.Count&63)==1) progress?.Report(new("读取目录树",pages.Count,expectedPages));
        if(!node.Leaf)
        {
            for(int i=0;i<node.Count;i++)
            {
                ulong child=node.Value(i).U64(0);
                var childRange=new KeySpan(KeySpan.Prefix(node.Key(i)),
                    i+1<node.Count?KeySpan.Prefix(node.Key(i+1)):range.High);
                if(seen.Count>=MaxPages)throw new NotSupportedException("目录树超出安全上限。");
                try
                {
                    Need(seen.Add(child),"目录树包含重复引用或循环。");
                    var loc=map.Lookup(child);
                    Need(loc.Xid<=header.Xid && loc.Block<disk.Capacity/disk.Size,"目录子页版本或范围不符。");
                    disk.IndexBlocks.Add(loc.Block);
                    pending.Add(new(child,loc,childRange));
                }
                catch(Exception e) when(e is InvalidDataException or OverflowException)
                {BranchFailed(child,e,childRange);}
            }
        }
        else
        {
            keys+=node.Count;
            if(keys>MaxItems*16L) throw new NotSupportedException("目录记录超出当前内存预算。");
            for(int i=0;i<node.Count;i++)
            {
                ReadOnlySpan<byte> k=node.Key(i),v=node.Value(i);
                ulong tag=k.U64(0),objectId=tag&IdMask;
                int type=(int)(tag>>60);
                try
                {
                    switch(type)
                    {
                        case 3: ParseInode(objectId,v);break;
                        case 4: ParseAttribute(objectId,k,v,node,i);break;
                        case 5: case 12: ParseSibling(type,objectId,k,v);break;
                        case 6: ReadStreamReferences(objectId,k,v);break;
                        case 8: ParseExtent(objectId,k,v);break;
                        case 9: ParseName(objectId,k,v);break;
                    }
                }
                catch(Exception e) when(e is InvalidDataException or ArgumentOutOfRangeException or DecoderFallbackException or OverflowException)
                {
                    if(type is 5 or 12)
                    {
                        // A map key is a sibling ID, not an inode number.
                        IncompleteEvidence();
                        ulong sid=type==12?objectId:k.Length>=16?k.U64(8):0;
                        int slot=SiblingIndex(sid);
                        if(slot>0)siblings[slot-1].Ambiguous=true;
                        continue;
                    }
                    if(type!=9)bad.Add(objectId);
                    log.Add("tree.record",$"目录记录损坏（对象 {objectId}，类型 {type}）。{e.Message}");
                }
            }
        }
    }

    // Apple documents a count that includes the field descriptors. Apple
    // volumes also use the aligned value bytes alone. Accept an exact
    // interpretation only, and account for all fields before using any of them.
    internal static int ValidateExtendedFields(ReadOnlySpan<byte> collection)
    {
        Need(collection.Length>=4,"文件扩展字段头不完整。");
        int count=collection.U16(0),used=collection.U16(2),start=4+4*count;
        Need(count<=256 && start<=collection.Length &&
            (start+used==collection.Length || 4+used==collection.Length),"文件扩展字段长度不一致。");
        Span<ulong> seenTypes=stackalloc ulong[4];
        seenTypes.Clear();
        int pos=start;
        for(int i=4;i<start;i+=4)
        {
            int type=collection[i];
            ulong bit=1UL<<(type%64);
            ref ulong word=ref seenTypes[type/64];
            Need((word&bit)==0,"文件扩展字段类型重复。");
            word|=bit;
            int width=(collection.U16(i+2)+7)&~7;
            Need(width<=collection.Length-pos,"文件扩展字段超过数据范围。");
            pos+=width;
        }
        Need(pos==collection.Length,"文件扩展字段没有完整覆盖记录。");
        return count;
    }

    void ParseInode(ulong id,ReadOnlySpan<byte> v)
    {
        if(inodes.Count>=MaxItems)throw new NotSupportedException("卷中对象过多。");
        Need(v.Length>=92,"文件记录不完整。");
        var kind=(v.U16(80)&0xf000) switch
        {
            0x4000=>EntryKind.Folder,0x8000=>EntryKind.File,0xa000=>EntryKind.SymbolicLink,_=>EntryKind.Special
        };
        long length=0,allocated=0,holes=0;
        bool has=false;
        string? primaryName=null;
        if(v.Length>92)
        {
            int n=ValidateExtendedFields(v[92..]);
            int pos=96+4*n;
            for(int i=0;i<n;i++)
            {
                int ix=96+4*i,len=v.U16(ix+2);
                if(v[ix]==4)primaryName=RememberName(v.Slice(pos,len));
                if(v[ix]==8)
                {
                    Need(len==40,"数据流描述长度无效。");
                    has=true;
                    length=v.I64(pos);allocated=v.I64(pos+8);
                    Need(length>=0 && allocated>=0,"负数长度无效。");
                }
                if(v[ix]==13)
                {
                    Need(len==8,"稀疏字节数字段无效。");
                    holes=v.I64(pos);
                    Need(holes>=0,"稀疏字节数无效。");
                }
                pos+=(len+7)&~7;
            }
        }
        var item=new Inode(v.U64(0),v.U64(8),kind,v.U64(48),InodeInfo.Parse(v),
            length,allocated,v.U64(84),holes,has,primaryName);
        Need(inodes.TryAdd(id,item),"同一对象有多个文件记录。");
    }

    void ParseExtent(ulong id,ReadOnlySpan<byte> k,ReadOnlySpan<byte> v)
    {
        if(++countRuns>MaxItems*4)throw new NotSupportedException("卷中文件区段过多。");
        Need(k.Length==16 && v.Length==24,"区段描述长度异常。");
        ulong n=v.U64(0);
        long block=v.I64(8);
        Need(block>=0 && block<disk.Count,"文件区段起始块越界。");
        if(!streams.TryGetValue(id,out var list))streams.Add(id,list=[]);
        // Reserve the described range for overlap screening even when this
        // stream is ineligible for reads because of an unsupported flag.
        list.Add(new(k.I64(8),checked(block*disk.Size),(long)(n&0x00ff_ffff_ffff_ffffUL)));
        Need(n>>56==0,"暂不支持此文件区段标记。");
    }

    void ParseName(ulong parent,ReadOnlySpan<byte> k,ReadOnlySpan<byte> v)
    {
        if(++countLinks>MaxItems*2)throw new NotSupportedException("卷中目录项过多。");
        int start=header.HashedNames?12:10;
        Need(k.Length>start && v.Length>=18,"目录记录长度无效。");
        int len=header.HashedNames ? (int)(k.U32(8)&1023) : k.U16(8);
        Need(len>=2 && len==k.Length-start && k[^1]==0,"目录名称编码长度无效。");
        nameBytes+=len;
        if(nameBytes>160_000_000)throw new NotSupportedException("目录名称超过内存预算。");
        string name=Utf8.GetString(k[start..^1]);
        Need(name.Length<=1024 && name is not ("." or "..") && name.IndexOfAny(['\0','/'])<0,"不安全的目录名称。");
        if(!byParent.TryGetValue(parent,out var list))byParent.Add(parent,list=[]);
        list.Add(new(v.U64(0),name,v.U16(16)&15,DirectoryEvidence(v[18..])));
    }

    void ParseAttribute(ulong id,ReadOnlySpan<byte> k,ReadOnlySpan<byte> v,TreePage node,int index)
    {
        Need(k.Length>=11 && k.U16(8)==k.Length-10 && k[^1]==0 && v.Length>=4,"扩展属性格式无效。");
        var name=k[10..^1];
        bool compression=name.SequenceEqual("com.apple.decmpfs"u8);
        bool fork=name.SequenceEqual("com.apple.ResourceFork"u8);
        bool dataless=name.SequenceEqual("com.apple.FileProvider"u8);
        Need(v.Length==4+v.U16(2),"扩展属性长度不匹配。");
        if(!attributes.TryGetValue(id,out var a))attributes.Add(id,a=new());
        int flags=v.U16(0);
        if(dataless){a.Special=true;return;}
        attrBytes+=v.Length+k.Length+32;
        if(attrBytes>256L*1024*1024)throw new NotSupportedException("卷内扩展属性超过内存预算。");
        if(!compression && !fork)
        {
            // Keep attribute names as data only. Never turn a Mac attribute
            // name into a Windows path, alternate stream name or executable.
            Need(name.Length is >0 and <=1024 && !name.Contains((byte)0),"属性名称无效。");
            var extras=a.Extras??=new(StringComparer.Ordinal);
            if(extras.Count>=1024)throw new NotSupportedException("单个文件的扩展属性过多。");
            string key=Utf8.GetString(name);
            if((flags&3)==1)
            {
                Need(v.Length>=52 && v.U64(4)!=0 && v.I64(12)>=0 &&
                    extras.TryAdd(key,(v.U64(4),v.I64(12),null)),"扩展属性数据流无效。");
            }
            else Need((flags&3)==2 && extras.TryAdd(key,(0,v.Length-4,node.EmbeddedAttributeAt(index))),"内联属性缺失或重复。");
            return;
        }
        if(compression)
        {
            Need(a.Compression==null && a.CompressionId==0,"重复的压缩信息。");
            if((flags&3)==1)
            {
                Need(v.Length>=52 && v.U64(4)!=0 && v.I64(12) is >=16 and <= 69648,
                    "外部压缩信息无效。");
                a.CompressionId=v.U64(4);a.CompressionSize=v.I64(12);
            }
            else
            {
                Need((flags&3)==2 && v.Length>=20,"压缩信息缺失或不支持。");
                a.Compression=v.Slice(4,16).ToArray();
                a.Packed=node.EmbeddedAttributeAt(index);
            }
        }
        else
        {
            Need(a.Resource==null && a.ResourceId==0,"资源分支重复。");
            if((flags&3)==1)
            {
                Need(v.Length>=52 && v.U64(4)!=0 && v.I64(12)>=0,"资源分支描述截断。");
                a.ResourceId=v.U64(4);a.ResourceSize=v.I64(12);
            }
            else if((flags&3)==2)a.Resource=node.EmbeddedAttributeAt(index);
            else a.Special=true;
        }
    }

    void AttachAttributes(Entry entry)
    {
        if(!attributes.TryGetValue(entry.ObjectId,out var a))return;
        var extras=new List<MacAttribute>();
        void Add(string key,ulong streamId,long length,Embedded? embedded)
        {
            try
            {
                Content data=embedded!=null ? embedded : Stream(streamId,length,attributeOwner:entry.ObjectId,
                    clone:(inodes[entry.ObjectId].Flags&0x410)!=0);
                extras.Add(new MacAttribute(key,length,data,null));
            }
            catch(Exception ex)when(ex is InvalidDataException or NotSupportedException or OverflowException)
            {
                log.Add("attribute.layout","部分扩展属性不完整。"+ex.Message);
                extras.Add(new MacAttribute(key,length,null,ex.Message));
            }
        }
        // macOS hides the resource fork of a compressed file from ordinary
        // clients, including when its decmpfs attribute is a separate stream.
        // Never count compressed storage as an independent user resource.
        if(!entry.UsesCompression && (a.Resource!=null||a.ResourceId!=0))
            Add(MacAttribute.ResourceName,a.ResourceId,a.Resource?.Length??a.ResourceSize,a.Resource);
        if(a.Extras is { } list)
            foreach(var (name,item) in list.OrderBy(v=>v.Key,StringComparer.Ordinal))
                Add(name,item.Id,item.Length,item.Inline);
        if(extras.Count>0)entry.Attributes=extras.AsReadOnly();
    }

    internal ExtentData Stream(ulong id,long size,long holes=0,ulong? attributeOwner=null,bool clone=false,bool record=true)
    {
        if(rejectedStreams.TryGetValue(id,out var problem))throw new InvalidDataException(problem);
        if(attributeOwner!=null && rejectedAttributes.Contains(id))
            throw new InvalidDataException("附加数据的归属或长度存在矛盾，不能读取该属性。");
        Need(!bad.Contains(id),"区段记录有损坏。");
        var runs=streams.GetValueOrDefault(id)??[];
        var layout=new ExtentData(runs,size,disk.Capacity,disk.Size,holes,disk.Access);
        foreach(var span in runs)
        {
            if(span.Physical==0)continue;
            var start=span.Physical/disk.Size;var end=start+span.Count/disk.Size;
            Need(!disk.Reserved(start,end),"文件区段指向检查点保留区。");
            Need(disk.Pool?.Overlaps(start,end)!=true,"文件区段指向空间管理保留区。");
            int pos=Array.BinarySearch(metadata,start);
            if(pos>=0 || ~pos<metadata.Length && metadata[~pos]<end)
                throw new InvalidDataException("文件中包含目录元数据块。");
        }
        layout.CheckValue=allocations.Check(runs,disk.Size,id,attributeOwner,clone,record,
            attributeOwner==null && sharedStreams.Contains(id),attributeOwner==null && uncertainStreams.Contains(id));
        return layout;
    }

    long[] metadata=[];
    (Content? content,long size,string? issue) Prepare(ulong id,Inode file)
    {
        long size=file.Size;
        bool clone=(file.Flags&0x410)!=0;
        var a=attributes.GetValueOrDefault(id);
        try
        {
            Need(!bad.Contains(id) && file.Private!=0 && (file.Flags&0x80)==0,"文件记录不完整。");
            Need((file.Bsd&0x40000000)==0 && a?.Special!=true,"仅有远端占位或特殊属性。");
            if((file.Bsd&0x20)!=0 || a?.Compression!=null || a?.CompressionId>0)
            {
                // Compression.Open uses zero to mean no inode declaration.
                // An explicit zero cannot agree with a supported positive header.
                var declared=file.UncompressedSize;
                Need(declared is null or (>0 and <=long.MaxValue),"压缩文件记录的未压缩大小无效。");
                size=(long)declared.GetValueOrDefault();
                if(a?.CompressionId>0)
                {
                    Need(declared.HasValue,"外置压缩属性缺少未压缩大小声明。");
                    if(a.CompressionSize==16)
                        return (new ExternalForkCompression(this,a,id,clone,size),size,null);
                    Need(size is >0 and <=65536,"不支持外部多段压缩描述。");
                    return (new ExternalCompression(Stream(a.CompressionId,a.CompressionSize,attributeOwner:id,clone:clone),
                        checked((int)a.CompressionSize),(int)size),size,null);
                }
                if(a?.Compression==null)throw new InvalidDataException("压缩描述缺失。");
                var data=Compression.Open(this,a,ref size,id,clone);
                return (data,size,null);
            }
            if(!file.HasStream)
            {
                Need(!streams.ContainsKey(file.Private) && file.UncompressedSize is null or 0,"缺少数据流信息。");
                return (new Inline([],"空文件"),0,null);
            }
            if(file.Holes>0)Need((file.Flags&0x200)!=0,"稀疏区段缺少标记。");
            var layout=Stream(file.Private,size,file.Holes,clone:clone);
            Need(checked(layout.Allocated+file.Holes)==file.Allocated,"数据分配量与文件记录不符。");
            return (layout,size,null);
        }
        catch(Exception e)when(e is InvalidDataException or NotSupportedException or OverflowException)
        {
            log.Add(e is NotSupportedException?"data.unsupported":"data.layout",e.Message,e is not NotSupportedException);
            return(null,size,e.Message);
        }
    }

    Catalog Build(bool historical,Action<CancellationToken> verify)
    {
        cancel.ThrowIfCancellationRequested();
        ReconcileStreams();
        metadata=disk.IndexBlocks.Order().ToArray();
        int regular=inodes.Count(p=>p.Value.Kind==EntryKind.File);
        if((ulong)regular!=header.FileCount)
            log.Add("tree.inodes",$"卷头报告 {header.FileCount:N0} 个普通文件，树中读到 {regular:N0} 个文件记录。");
        Need(inodes.TryGetValue(2,out var ri) && ri.Kind==EntryKind.Folder && !bad.Contains(2),"无法验证根目录。");
        IndexIdentities();
        var root=new Entry(null,"","",2,EntryKind.Folder,0,ri!.Info.Created.Utc,ri.Info.Modified.Utc,null,null){Inode=ri.Info};
        AttachAttributes(root);
        var queue=new Queue<(Entry Dir,int Depth)>();
        queue.Enqueue((root,0));
        var visited=new HashSet<ulong>{2};
        var accessible=new Dictionary<ulong,Entry>();
        var multiple=new Dictionary<ulong,List<Entry>>();
        int files=0,readable=0,dirs=0,unavailable=0,processed=0,ambiguous=0,notices=0;
        int gapCount=0,gapFolders=0;
        long total=0,chars=0;
        int nextProgress=0;
        while(queue.TryDequeue(out var item))
        {
            cancel.ThrowIfCancellationRequested();
            var d=item.Dir;
            d.MissingBranches=directoryGaps.GetValueOrDefault(d.ObjectId);
            if(d.MissingBranches>0)
            {
                gapFolders++;gapCount+=d.MissingBranches;
                int reported=inodes[d.ObjectId].ReferenceCount;
                if(reported>=0)d.ReportedChildren=reported;
            }
            if(!byParent.TryGetValue(d.ObjectId,out var entries))continue;
            var names=new WinNames();
            var contents=new List<Entry>(entries.Count);
            for(int start=0;start<entries.Count;)
            {
                if(processed>=nextProgress)
                {
                    cancel.ThrowIfCancellationRequested();
                    progress?.Report(new("构建文件列表",processed,countLinks));
                    nextProgress=processed+2048;
                }
                var link=entries[start];
                int end=start+1;
                while(end<entries.Count && entries[end].Name==link.Name)end++;
                int copies=end-start;
                start=end;
                processed+=copies;
                var n=names.Assign(link.Name,copies==1?link.Id:0);
                if(item.Depth>=256 || d.Path.Length+n.Length>31999)
                {
                    log.Add("path.depth","路径超过支持长度或层级。");continue;
                }
                chars+=d.Path.Length+n.Length;
                if(chars>160_000_000)throw new NotSupportedException("目录路径占用超过内存预算。");
                // Windows aliases resolve differences in case or normalization.
                // Identical raw names in the same APFS directory, however,
                // carry no trustworthy way to choose one of the records.
                if(copies>1)
                {
                    const string problem="同一目录中存在完全同名的记录，无法确认对应文件。";
                    log.Add("entry.ambiguous",problem,true,copies);
                    ambiguous++;
                    contents.Add(new Entry(d,n,link.Name,0,EntryKind.Ambiguous,0,null,null,null,problem));
                    unavailable++;
                    continue;
                }
                var i=inodes.GetValueOrDefault(link.Id);
                EntryKind kind=i?.Kind??EntryKind.Missing;
                string? notice=null;
                Content? data=null;long size=0;string? issue=null;Entry? alias=null;
                if(i==null)
                {
                    issue="缺少文件记录";
                    log.Add("entry.missing","目录项没有对应的文件记录。");
                }
                else if(link.Type!=0 && (kind switch { EntryKind.Folder=>4,EntryKind.File=>8,EntryKind.SymbolicLink=>10,_=>link.Type })!=link.Type)
                {
                    kind=EntryKind.Missing;issue="目录项与文件类型不符";
                    log.Add("entry.conflict",issue);
                }
                else if(kind==EntryKind.Folder)
                {
                    if(i.Parent!=d.ObjectId || !visited.Add(link.Id)||bad.Contains(link.Id))
                    {
                        kind=EntryKind.Missing;issue="目录引用异常";
                        log.Add("entry.cycle",issue);
                    }
                }
                else if(kind==EntryKind.File)
                {
                    var identity=CheckIdentity(d.ObjectId,link,i);
                    if(identity.Blocked)
                    {
                        log.Add("entry.identity",identity.Message!);
                        ambiguous++;
                        contents.Add(new Entry(d,n,link.Name,0,EntryKind.Ambiguous,0,null,null,null,identity.Message));
                        unavailable++;
                        continue;
                    }
                    notice=identity.Message;
                    if(notice!=null)
                    {
                        notices++;
                        log.Add(identity.Partial?"link.uncertain":"link.spelling",notice,identity.Partial);
                    }
                    if(accessible.TryGetValue(link.Id,out alias))
                        (data,size,issue)=(alias.Data,alias.Length,alias.Problem);
                    else (data,size,issue)=Prepare(link.Id,i);
                    files++;
                    if(data!=null){readable++;total=checked(total+size);}
                }
                else issue=kind==EntryKind.SymbolicLink?"符号链接，未跟随":"特殊设备，未打开";
                var info=kind==EntryKind.Missing?null:i?.Info;
                var e=new Entry(d,n,link.Name,link.Id,kind,size,info?.Created.Utc,info?.Modified.Utc,data,issue)
                    {Inode=info,IdentityNotice=notice};
                if(alias!=null)
                {
                    e.Attributes=alias.Attributes;
                    if(!multiple.TryGetValue(link.Id,out var namesForFile))
                        multiple.Add(link.Id,namesForFile=[alias]);
                    namesForFile.Add(e);
                }
                else
                {
                    if(e.Kind==EntryKind.File)accessible.Add(link.Id,e);
                    if(e.IsFolder || e.Readable)AttachAttributes(e);
                }
                if(e.Renamed)log.Add("name.alias","Windows 文件名已转换，原名仍可查看。",false);
                if(e.IsFolder){dirs++;queue.Enqueue((e,item.Depth+1));}
                if(e.Problem!=null)unavailable++;
                contents.Add(e);
            }
            d.Populate(contents);
        }
        int differences=0,visitedNames=0;
        foreach(var same in multiple.Values)
        {
            var readOnly=same.AsReadOnly();
            foreach(var entry in same)
            {
                if((visitedNames++&4095)==0)cancel.ThrowIfCancellationRequested();
                entry.NameSet=readOnly;
            }
        }
        foreach(var entry in accessible.Values)
        {
            if((visitedNames++&4095)==0)cancel.ThrowIfCancellationRequested();
            if(entry.LinkCountDiffers)differences++;
        }
        int missing=regular-accessible.Count;
        if(missing>0)log.Add("entry.orphan","存在无法从卷根目录到达的文件记录，未推测路径。",true,missing);
        var stats=new CatalogStats(map.Count,map.Pages,pages.Count,regular,missing,files,readable,dirs,unavailable,total)
            {FoldersWithGaps=gapFolders,LocatedBranches=gapCount,MultiNameFiles=multiple.Count,
             AdditionalNames=files-accessible.Count,DifferentLinkCounts=differences,
             AmbiguousPaths=ambiguous,IdentityNotices=notices};
        var detached=missing>0 && gapCount>0?FindDetached(root):DetachedIndex.Empty;
        return new Catalog(disk,header,log,root,stats,historical,verify,allocations.Summary,detached,metadata);
    }
}
