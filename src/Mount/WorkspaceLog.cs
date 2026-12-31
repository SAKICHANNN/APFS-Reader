using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Apfs.Core;

namespace Apfs.Mount;

internal readonly record struct WorkspaceChunk(long Offset,int Length,string Sha256);

// 本地改动层。只接管调用者已独占打开的普通文件，不解析路径或打开源卷。
// 所有页首尾都有类型标记，数据即使恰好包含完整的提交页也不能冒充提交。
// 先持久化数据与快照，再追加独立的提交页并再次持久化。确认后不会再写同一 4 KiB 页。
// 依赖文件系统保留已刷新的前缀。单文件无法识别外部回滚到一个完整的旧前缀。
internal sealed partial class WorkspaceLog:IDisposable
{
    const int Page=4096,Body=Page-24,BlockHeader=36,MaxChunk=65536,MaxMetadata=WorkspaceManifest.WideLimit;
    const int DigestAt=Page-40;
    static ReadOnlySpan<byte> Header=>"APFSLOG1"u8;
    static ReadOnlySpan<byte> Seal=>"COMMIT01"u8;
    // v1 的页扫描和提交链都拒绝未知类型，旧程序不会越过完整差量页继续写入。
    static ReadOnlySpan<byte> DeltaSeal=>"COMMIT02"u8;
    // Only this seal authorizes a third copy position in the delta.
    // Earlier readers reject the complete page, including in old history.
    static ReadOnlySpan<byte> DirectorySeal=>"COMMIT03"u8;
    // A direct, ordinary delta beyond the original 64-delta interval.
    // Unaware readers reject this complete page instead of rolling back.
    static ReadOnlySpan<byte> WideSeal=>"COMMIT04"u8;
    static ReadOnlySpan<byte> Delta=>"DELTA001"u8;
    static ReadOnlySpan<byte> Block=>"BLOCK001"u8;
    static ReadOnlySpan<byte> Snapshot=>"SNAP0001"u8;
    static ReadOnlySpan<byte> Resume=>"RESUME01"u8;
    static ReadOnlySpan<byte> More=>"MORE0001"u8;
    readonly FileStream file;
    readonly Action? verifyWrite;
    readonly byte[] identity;
    readonly bool borrowed;
    readonly object gate=new();
    // A 64 KiB block includes a 36-byte descriptor and 24 bytes of
    // framing per page. Keep the entire record in a single stream call,
    // including the 17th page. The wire layout and seal barriers are unchanged.
    const int RecordPages=(MaxChunk+BlockHeader+Body-1)/Body;
    readonly byte[] buffer=new byte[RecordPages*Page];
    long length,generation,lastSeal;
    readonly long initialGeneration;
    byte[] lastDigest=[];
    ArraySegment<byte> metadata=Array.Empty<byte>();
    byte[]? spare;
    long checkpointAt;
    int deltaCount;
    ArraySegment<byte> checkpoint=Array.Empty<byte>();
    volatile bool disposed,faulted;
    IncrementalHash? fingerprint;
    bool scanning,writing;

    // Observers of an immutable publication must never wait for a full
    // VerifyCommitted scan. This reports terminal flags only. Other callers
    // still synchronize with the in-flight operation through Faulted.
    internal bool FailureObserved=>faulted || disposed || window?.Source.FailureObserved==true;
    internal bool Faulted {get{lock(gate)return FailureObserved;}}
    internal long FileBytes {get{lock(gate)return length;}}
    internal bool IsReadOnlyOriginal {get{lock(gate)return !FailureObserved && !borrowed && !file.CanWrite;}}
    internal long Generation {get{lock(gate)return generation;}}
    internal byte[]? Metadata {get{lock(gate)return generation==0?null:metadata.AsSpan().ToArray();}}
    internal long RecoveredTailBytes {get;}

    internal WorkspaceLog(FileStream owned,string sourceId,bool create,CancellationToken cancel=default,
        Action? verifyWrite=null):this(owned,sourceId,create,false,cancel,verifyWrite){}

    WorkspaceLog(FileStream owned,string sourceId,bool create,bool borrowed,CancellationToken cancel,
        Action? verifyWrite=null,HistoryWindow? window=null,Locate? locate=null)
    {
        this.verifyWrite=verifyWrite;
        this.borrowed=borrowed;
        file=owned??throw new ArgumentNullException(nameof(owned));
        try
        {
            if(!file.CanSeek || !file.CanRead || (create && !file.CanWrite))
                throw new IOException("本地改动文件需要支持独占读取和定位，新建时还要可写。");
            identity=Digest(sourceId);
            if(!create)cancel.ThrowIfCancellationRequested();
            this.window=window;
            if(window!=null)
            {
                window.Check(file,create,borrowed);
                gate=window.Source.gate;
            }
            length=window?.Bytes??file.Length;
            if(length==0 && create)
            {
                var header=NewPage(Header);
                identity.CopyTo(header,8);
                WriteSeal(header);
                file.Flush(true);
            }
            if(length<Page)throw new InvalidDataException("本地改动文件为空或文件头不完整。");
            var first=new byte[Page];
            ReadAt(0,first);
            CheckSeal(first,Header);
            if(!first.AsSpan(8,32).SequenceEqual(identity))
                throw new InvalidDataException("本地改动文件与当前源卷不匹配。");
            lastDigest=first[DigestAt..^8];
            Recover(cancel,locate);
            initialGeneration=generation;
            RecoveredTailBytes=length-lastSeal-Page;
        }
        catch{if(!borrowed)file.Dispose();throw;}
    }

    // 仅启动时读取已有前缀，随后累计交给文件的字节。它不是刷盘后的回读校验。
    // publishBytes is an internal, nonblocking counter update. Never call
    // a user callback or perform pipe I/O from inside the journal lock.
    internal void StartFingerprint(CancellationToken cancel=default,Action<long,long>? publishBytes=null)
    {
        lock(gate)
        {
            cancel.ThrowIfCancellationRequested();
            Ready();
            if(scanning || writing)throw new InvalidOperationException("工作区正在读写，无法开始计算指纹。");
            if(fingerprint!=null)return;
            long saved=file.Position,total=length;
            IncrementalHash? pending=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            scanning=true;
            try
            {
                publishBytes?.Invoke(0,total);
                var window=new byte[Math.Min(1<<20,total)];
                try
                {
                    for(long at=0;at<total;)
                    {
                        cancel.ThrowIfCancellationRequested();
                        var part=window.AsSpan(0,(int)Math.Min(window.Length,total-at));
                        ReadAt(at,part);
                        pending.AppendData(part);
                        at+=part.Length;
                        publishBytes?.Invoke(at,total);
                    }
                }
                finally{Array.Clear(window);file.Position=saved;}
                cancel.ThrowIfCancellationRequested();
                Ready();
                if(total!=length)throw new IOException("计算指纹期间工作区已改变。");
                fingerprint=pending;
                pending=null;
            }
            finally{scanning=false;pending?.Dispose();}
        }
    }

    void StopFingerprint()
    {
        var active=fingerprint;
        fingerprint=null;
        active?.Dispose();
    }

    internal string? Fingerprint
    {
        get
        {
            lock(gate)
            {
                // 初始文件头等同于第 0 代。尾部未提交或两次持久化尚未结束时不报告。
                if(fingerprint==null || disposed || faulted || writing || length!=lastSeal+Page)return null;
                try
                {
                    if(LengthMatches)return Convert.ToHexString(fingerprint.GetCurrentHash());
                }
                catch(Exception e) when(e is IOException or InvalidOperationException or CryptographicException or NotSupportedException){}
                StopFingerprint();
                return null;
            }
        }
    }

    static byte[] Digest(string? hex)
    {
        byte[] value=new byte[32];
        DecodeDigest(hex,value);
        return value;
    }

    static void DecodeDigest(string? hex,Span<byte> value)
    {
        if(hex is not {Length:64} || value.Length!=32 ||
            Convert.FromHexString(hex,value,out int consumed,out int written)!=OperationStatus.Done ||
            consumed!=64 || written!=32)
            throw new InvalidDataException("需要完整的 SHA-256 十六进制摘要。");
    }

    static byte[] NewPage(ReadOnlySpan<byte> tag)
    {
        var page=new byte[Page];
        tag.CopyTo(page);
        tag.CopyTo(page.AsSpan(Page-8));
        return page;
    }

    static bool Tagged(ReadOnlySpan<byte> page,ReadOnlySpan<byte> tag)=>
        page[..8].SequenceEqual(tag) && page[^8..].SequenceEqual(tag);

    static bool RecordPage(ReadOnlySpan<byte> page,ReadOnlySpan<byte> tag)=>
        Tagged(page,tag) || (!tag.SequenceEqual(More) && page[..8].SequenceEqual(Resume) && page[^8..].SequenceEqual(tag));

    static void CheckSeal(ReadOnlySpan<byte> page,ReadOnlySpan<byte> tag)
    {
        if(!Tagged(page,tag) || !SHA256.HashData(page[..DigestAt]).AsSpan().SequenceEqual(page[DigestAt..^8]))
            throw new InvalidDataException("本地改动文件头或提交记录损坏，已停止加载。");
    }

    void WriteSeal(byte[] page)
    {
        SHA256.HashData(page.AsSpan(0,DigestAt),page.AsSpan(DigestAt,32));
        AppendBytes(page);
    }

    static long Pages(int size)=>(size+Body-1)/Body;
    void ReadAt(long at,Span<byte> dest)
    {
        if(window!=null && (at<0 || at>length-dest.Length))
            throw new InvalidDataException("Read crosses the selected workspace version.");
        file.Position=at;
        file.ReadExactly(dest);
    }

    long NextPage=>length%Page==0?length:checked(length-length%Page+2*Page);

    void AppendBytes(ReadOnlySpan<byte> bytes)
    {
        // 被中断的部分页不能补成一张完整提交页。在其后留一整张零页作隔离，
        // 直接从新位置写入。重开时只在隔离页后确实存在新字节时才跳过这对页。
        long at=NextPage;
        long end=checked(at+bytes.Length);
        file.Position=at;
        verifyWrite?.Invoke();
        file.Write(bytes);
        if(file.Length!=end)throw new IOException("本地改动文件没有完整写入。");
        if(fingerprint!=null)
        {
            try
            {
                // 跨过中断的半页和隔离页时，普通文件的空隙读作零，长度严格小于两页。
                if(at!=length)fingerprint.AppendData(new byte[checked((int)(at-length))]);
                fingerprint.AppendData(bytes);
            }
            catch(Exception e) when(e is InvalidOperationException or CryptographicException or NotSupportedException)
            {
                // 可选的指纹功能出错不应令一次正常的追加变成失败的提交。
                StopFingerprint();
            }
        }
        length=end;
    }

    // 从最后一张完整页回溯未提交尾部。任何无法解释的完整页都必须报错，
    // 不能因最新提交的签名或摘要损坏而退到更早的快照。
    void Recover(CancellationToken cancel,Locate? locate)
    {
        var page=new byte[Page];
        long at=length-length%Page-Page;
        while(at>0)
        {
            cancel.ThrowIfCancellationRequested();
            ReadAt(at,page);
            if(Tagged(page,Seal) || Tagged(page,DeltaSeal) || Tagged(page,DirectorySeal) || Tagged(page,WideSeal))break;
            if(BinaryPrimitives.ReadInt64LittleEndian(page.AsSpan(8))==at &&
                (RecordPage(page,Block) || RecordPage(page,More) || RecordPage(page,Snapshot) || RecordPage(page,Delta)))
            {at-=Page;continue;}
            if(at>=2*Page && at+Page<length && !page.AsSpan().ContainsAnyExcept((byte)0))
            {
                // 隔离页后必须是明确的续写标记（也允许续写本身被中断）。
                // 切勿把两张连续损坏、被清零的已提交页认作隔离区。
                int n=(int)Math.Min(Resume.Length,length-at-Page);
                ReadAt(at+Page,page.AsSpan(0,n));
                // 多次中断时，更早的短标记已被后续跨页续写补零。
                var prefix=page.AsSpan(0,n);
                int after=prefix.IndexOf((byte)0);
                if(after>0 && !prefix[after..].ContainsAnyExcept((byte)0))prefix=prefix[..after];
                if(!prefix.SequenceEqual(Resume[..prefix.Length]))
                    throw new InvalidDataException("本地改动文件缺少续写标记。");
                ReadAt(at-Page,page);
                if(page[^1]==0){at-=2*Page;continue;}
            }
            throw new InvalidDataException("本地改动文件含损坏的完整页，无法安全恢复。");
        }
        if(at==0)return;

        // 每代只读一张提交页。链条由 SHA-256 连接到绑定源卷的文件头。
        // 只加载最新状态所需的负载（一次完整快照和至多一次差量）。块由 Read 逐块验证。
        byte[] headerDigest=lastDigest;
        long expected=0,basis=0;
        int run=0,regular=0,restoredLength=0;
        bool restoredDirectory=false,restoredWide=false;
        byte[]? newestPatch=null;
        byte[] restoredDigest=[];
        while(at>0)
        {
            cancel.ThrowIfCancellationRequested();
            bool directory=Tagged(page,DirectorySeal);
            bool wide=Tagged(page,WideSeal);
            bool delta=wide || directory || Tagged(page,DeltaSeal);
            CheckSeal(page,wide?WideSeal:directory?DirectorySeal:delta?DeltaSeal:Seal);
            long here=BinaryPrimitives.ReadInt64LittleEndian(page.AsSpan(8));
            long number=BinaryPrimitives.ReadInt64LittleEndian(page.AsSpan(16));
            long previous=BinaryPrimitives.ReadInt64LittleEndian(page.AsSpan(24));
            int size=BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(64));
            if(here!=at || number<1 || (expected!=0 && expected!=number) ||
                previous<0 || previous%Page!=0 || size is <1 or >MaxMetadata ||
                at-previous<(Pages(size)+1)*Page || (number==1)!=(previous==0))
                throw new InvalidDataException("本地改动提交的顺序、位置或快照长度无效。");
            if(delta)
            {
                // 在原有负载长度和 SHA 后追加完整检查点封签位置、还原长度和还原 SHA。
                long reference=BinaryPrimitives.ReadInt64LittleEndian(page.AsSpan(100));
                int original=BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(108));
                // Walk backwards: any extended seals must come first,
                // followed by exactly 64 original direct deltas.
                run++;
                if(!wide)regular++;
                if(reference<Page || reference%Page!=0 || reference>previous || (basis!=0 && basis!=reference) ||
                    regular>WorkspaceDelta.MaxRun || run>WorkspaceDelta.MaxWideRun ||
                    wide && (regular!=0 || original<=WorkspaceDelta.WideThreshold) ||
                    size is <3 or >WorkspaceDelta.MaxBytes ||
                    original is <1 or >MaxMetadata || Pages(size)>=Pages(original) ||
                    page.AsSpan(144,DigestAt-144).ContainsAnyExcept((byte)0))
                    throw new InvalidDataException("本地改动差量的检查点、连续次数或长度无效。");
                basis=reference;
                if(lastSeal==0)
                {
                    newestPatch=VerifiedRecord(at,size,Delta,page.AsSpan(68,32));
                    restoredLength=original;
                    restoredDirectory=directory;
                    restoredWide=wide;
                    restoredDigest=page[112..144];
                }
            }
            else
            {
                if((basis!=0 && basis!=at) || run>regular && regular!=WorkspaceDelta.MaxRun ||
                    page.AsSpan(100,DigestAt-100).ContainsAnyExcept((byte)0))
                    throw new InvalidDataException("本地改动检查点与提交链不一致。");
                if(checkpointAt==0)
                {
                    checkpointAt=at;
                    deltaCount=run;
                    checkpoint=VerifiedRecord(at,size,Snapshot,page.AsSpan(68,32));
                    CheckProfile(checkpoint);
                    metadata=newestPatch==null?checkpoint:WorkspaceDelta.Decode(checkpoint.AsSpan(),newestPatch,restoredLength,restoredDirectory);
                    CheckProfile(metadata);
                    if(restoredWide && !WorkspaceManifest.IsWide(metadata.AsSpan()))
                        throw new InvalidDataException("The extended workspace delta needs a wide manifest.");
                    if(newestPatch!=null && !SHA256.HashData(metadata.AsSpan()).AsSpan().SequenceEqual(restoredDigest))
                        throw new InvalidDataException("还原后的本地改动快照校验失败，已停止加载。");
                }
                basis=0;
                run=regular=0;
            }
            if(lastSeal==0)
            {
                lastSeal=at;
                generation=number;
                lastDigest=page[DigestAt..^8];
            }
            // Private to a successful full-chain recheck. A matching page
            // alone cannot authorize an earlier version.
            if(locate?.Number==number)locate.Found=new(at+Page,page[DigestAt..^8]);
            expected=number-1;
            at=previous;
            var link=page[32..64];
            if(at>0)ReadAt(at,page);
            if(!link.AsSpan().SequenceEqual(at==0?headerDigest:page.AsSpan(DigestAt,32)))
                throw new InvalidDataException("本地改动提交链与文件头不一致。");
        }
    }

    // Raw journal records retain the original 16 MiB ceiling unless
    // they explicitly declare a wide manifest. The tree validates its
    // complete structure before exposing any file.
    static void CheckProfile(ArraySegment<byte> image)
    {
        if(image.Count>WorkspaceManifest.Limit && !WorkspaceManifest.IsWide(image.AsSpan()))
            throw new InvalidDataException("Unexpected workspace snapshot size.");
    }

    byte[] VerifiedRecord(long at,int size,ReadOnlySpan<byte> tag,ReadOnlySpan<byte> digest)
    {
        var data=new byte[size];
        ReadRecord(at-Pages(size)*Page,tag,data,[]);
        if(!SHA256.HashData(data).AsSpan().SequenceEqual(digest))
            throw new InvalidDataException("本地改动快照或差量校验失败，已停止加载。");
        return data;
    }

    void Ready()
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(faulted)throw new IOException("本地改动文件发生故障，已停止读写。");
        if(!LengthMatches)throw new IOException("本地改动文件长度意外变化，已停止读写。");
    }

    // 块首另存长度和摘要。快照的长度与摘要存放在提交页内。
    long WriteRecord(ReadOnlySpan<byte> tag,ReadOnlySpan<byte> data,ReadOnlySpan<byte> digest)
    {
        long start=NextPage;
        int used=0;
        while(!data.IsEmpty)
        {
            Span<byte> page=buffer.AsSpan(used,Page);
            (used==0 && length%Page!=0?Resume:tag).CopyTo(page);
            tag.CopyTo(page[^8..]);
            BinaryPrimitives.WriteInt64LittleEndian(page[8..],checked(NextPage+used));
            Span<byte> body=page[16..^8];
            if(!digest.IsEmpty)
            {
                BinaryPrimitives.WriteInt32LittleEndian(body,data.Length);
                digest.CopyTo(body[4..]);
                body=body[BlockHeader..];
                digest=[];
            }
            int n=Math.Min(data.Length,body.Length);
            data[..n].CopyTo(body);
            body[n..].Clear();
            data=data[n..];
            tag=More;
            used+=Page;
            if(used==buffer.Length || data.IsEmpty)
            {
                AppendBytes(buffer.AsSpan(0,used));
                used=0;
            }
        }
        return start;
    }

    void ReadRecord(long at,ReadOnlySpan<byte> tag,Span<byte> dest,ReadOnlySpan<byte> digest,
        ReadOnlySpan<byte> prefetched=default)
    {
        long remaining=Pages(dest.Length+(digest.IsEmpty?0:BlockHeader))*Page;
        if(at<Page || at%Page!=0 || at>length-remaining ||
            !prefetched.IsEmpty && (prefetched.Length!=remaining || prefetched.Length>buffer.Length))
            throw new InvalidDataException("本地改动记录位置越界。");
        while(remaining>0)
        {
            int count=(int)Math.Min(remaining,buffer.Length);
            if(prefetched.IsEmpty)ReadAt(at,buffer.AsSpan(0,count));
            ReadOnlySpan<byte> records=prefetched.IsEmpty?buffer.AsSpan(0,count):prefetched;
            for(int i=0;i<count;i+=Page)
            {
                ReadOnlySpan<byte> page=records.Slice(i,Page);
                if(!RecordPage(page,tag) || BinaryPrimitives.ReadInt64LittleEndian(page[8..])!=at+i)
                    throw new InvalidDataException("本地改动记录的页类型或位置错误。");
                ReadOnlySpan<byte> body=page[16..^8];
                if(!digest.IsEmpty)
                {
                    if(BinaryPrimitives.ReadInt32LittleEndian(body)!=dest.Length || !body[4..BlockHeader].SequenceEqual(digest))
                        throw new InvalidDataException("本地数据块引用与记录不符。");
                    body=body[BlockHeader..];
                    digest=[];
                }
                int n=Math.Min(dest.Length,body.Length);
                if(body[n..].ContainsAnyExcept((byte)0))throw new InvalidDataException("本地改动记录的页尾损坏。");
                body[..n].CopyTo(dest);
                dest=dest[n..];
                tag=More;
            }
            at+=count;
            remaining-=count;
        }
    }

    internal WorkspaceChunk Append(ReadOnlySpan<byte> data)
    {
        if(data.Length is <1 or >MaxChunk)throw new ArgumentOutOfRangeException(nameof(data),"本地数据块限 1 至 65536 字节。");
        lock(gate)
        {
            try
            {
                writing=true;
                Ready();
                if(!file.CanWrite)throw new InvalidOperationException("不能向只读工作区追加数据。");
                Span<byte> digest=stackalloc byte[32];
                SHA256.HashData(data,digest);
                return new(WriteRecord(Block,data,digest),data.Length,Convert.ToHexString(digest));
            }
            catch{faulted=true;throw;}
            finally{writing=false;}
        }
    }

    internal void Read(WorkspaceChunk chunk,Span<byte> destination)
    {
        if(destination.Length!=chunk.Length)throw new ArgumentException("需要完整的数据块缓冲区。",nameof(destination));
        lock(gate)
        {
            try
            {
                Ready();
                ReadChunk(chunk,destination);
            }
            catch{destination.Clear();faulted=true;throw;}
        }
    }

    // Only poll the catalog's memory latch here. Never invoke Verify, perform
    // source I/O or dispatch a notification while holding the journal lock.
    static void CheckSource(Catalog? source)
    {
        if(source?.Faulted==true)throw new IOException("提交期间来源已断开，不能确认本次改动。");
    }

    // Build directly into memory private to this journal. The prepared
    // object never exposes a writable buffer and can be published only once.
    // A pending commit is not a checkpoint, even if encoding is complete.
    internal sealed class Pending
    {
        readonly WorkspaceLog owner;
        readonly int count;
        readonly long version,end;
        readonly byte[]? imageDigest;
        byte[]? buffer;
        readonly bool largeDirectory,local;
        internal Pending(WorkspaceLog owner,WorkspaceManifest value,long expected,bool standalone=false)
        {
            local=standalone;
            largeDirectory=standalone && value.Names is {Length:>BlankVolumeAdmission.MaxItems};
            this.owner=owner;
            if(expected<1 || expected>(standalone?MaxMetadata:WorkspaceManifest.Limit))
                throw new InvalidDataException("Invalid manifest size.");
            count=(int)expected;
            lock(owner.gate)
            {
                version=owner.generation;
                end=owner.length;
                buffer=owner.TakeSpare(count);
            }
            imageDigest=value.EncodeForCommit(buffer,count);
            if(!standalone && WorkspaceManifest.IsWide(buffer.AsSpan(0,count)))
                throw new InvalidDataException("Wide snapshots require a local drive.");
        }

        internal void Publish(Catalog source)
        {
            byte[] bytes=Interlocked.Exchange(ref buffer,null)??throw new InvalidOperationException();
            lock(owner.gate)
            {
                if(version!=owner.generation || end!=owner.length)
                    throw new InvalidOperationException("The workspace changed before publication.");
                owner.CommitCore(new ArraySegment<byte>(bytes,0,count),source,imageDigest,largeDirectory,local);
            }
        }
    }

    byte[] TakeSpare(int size)
    {
        byte[]? cached=spare;
        spare=null;
        if(cached!=null && cached.Length>=size && cached.Length<=Math.Max(65536,size*2))return cached;
        // Round capacity only. A checksum or disk record always uses Count.
        int unit=size<65536?4096:65536;
        return new byte[(size+unit-1)&-unit];
    }

    internal void Commit(ReadOnlySpan<byte> metadata,Catalog? source=null)
    {
        if(metadata.Length is <1 or >MaxMetadata ||
            metadata.Length>WorkspaceManifest.Limit && !WorkspaceManifest.IsWide(metadata))
            throw new ArgumentOutOfRangeException(nameof(metadata),"Unexpected workspace snapshot size.");
        // Test and import callers retain ownership of their input. Check
        // the private copy before accepting a wider, unprepared manifest.
        var copy=metadata.ToArray();
        CheckProfile(copy);
        if(WorkspaceManifest.IsWide(copy))_=WorkspaceManifest.Decode(copy);
        CommitCore(new ArraySegment<byte>(copy),source);
    }

    void CommitCore(ArraySegment<byte> nextImage,Catalog? source,byte[]? prepared=null,bool largeDirectory=false,bool local=false)
    {
        lock(gate)
        {
            try
            {
                writing=true;
                Ready();
                if(!file.CanWrite)throw new InvalidOperationException("不能提交只读工作区。");
                ReadOnlySpan<byte> copy=nextImage.AsSpan();
                long next=checked(generation+1);
                // 至少节省一页。大幅缩小时切换检查点，避免为小快照长期回读大快照。
                bool directory=false;
                byte[]? patch=null;
                bool extend=deltaCount>=WorkspaceDelta.MaxRun;
                if(checkpointAt!=0 && copy.Length>Body && checkpoint.Count<=2*copy.Length &&
                    (!extend || local && deltaCount<WorkspaceDelta.MaxWideRun && WorkspaceManifest.IsWide(copy)))
                {
                    int budget=(copy.Length-1)/Body*Body;
                    // Keep an extended interval only while each direct
                    // patch is small relative to a full checkpoint. As a
                    // sequential append grows, the allowed size shrinks.
                    if(extend)budget=Math.Min(budget,(1+(int)(2*Pages(copy.Length)/(deltaCount+1)))*Body);
                    patch=largeDirectory && !extend
                        ? WorkspaceDelta.EncodeLocal(checkpoint.AsSpan(),copy,budget,out directory)
                        : WorkspaceDelta.Encode(checkpoint.AsSpan(),copy,budget);
                }
                ReadOnlySpan<byte> payload=patch==null?copy:patch;
                CheckSource(source);
                WriteRecord(patch==null?Snapshot:Delta,payload,[]);
                CheckSource(source);
                file.Flush(true);
                CheckSource(source);

                long at=length;
                var seal=NewPage(patch==null?Seal:extend?WideSeal:directory?DirectorySeal:DeltaSeal);
                BinaryPrimitives.WriteInt64LittleEndian(seal.AsSpan(8),at);
                BinaryPrimitives.WriteInt64LittleEndian(seal.AsSpan(16),next);
                BinaryPrimitives.WriteInt64LittleEndian(seal.AsSpan(24),lastSeal);
                lastDigest.CopyTo(seal,32);
                BinaryPrimitives.WriteInt32LittleEndian(seal.AsSpan(64),payload.Length);
                if(patch!=null)
                {
                    SHA256.HashData(patch,seal.AsSpan(68,32));
                    BinaryPrimitives.WriteInt64LittleEndian(seal.AsSpan(100),checkpointAt);
                    BinaryPrimitives.WriteInt32LittleEndian(seal.AsSpan(108),copy.Length);
                }
                var full=seal.AsSpan(patch==null?68:112,32);
                if(prepared==null)SHA256.HashData(copy,full);
                else prepared.AsSpan().CopyTo(full);
                CheckSource(source);
                WriteSeal(seal);
                // Once issued the seal may already be durable. Complete its
                // barrier even on late loss, but never acknowledge the write.
                file.Flush(true);
                verifyWrite?.Invoke();
                CheckSource(source);
                if(patch==null){checkpointAt=at;checkpoint=nextImage;deltaCount=0;}
                else deltaCount++;
                lastDigest=seal[DigestAt..^8];
                byte[]? prior=metadata.Array;
                metadata=nextImage;
                // Never recycle the live checkpoint used to decode deltas,
                // even if it is no longer the most recent manifest.
                if(prior!=checkpoint.Array && prior!=metadata.Array)
                    spare=prior;
                lastSeal=at;
                generation=next;
            }
            catch{faulted=true;throw;}
            finally{writing=false;}
        }
    }

    // New unsealed records belong to a failed publication. They must never
    // be mistaken for the tail recovered when we first opened this file.
    internal void AbortIfAppended(long before)
    {
        lock(gate)
            if(length!=before)faulted=true;
    }

    internal void FlushCommitted()
    {
        lock(gate)
        {
            try
            {
                Ready();
                long tail=generation==initialGeneration?RecoveredTailBytes:0;
                if(writing || length-lastSeal-Page!=tail || !file.CanWrite)
                    throw new IOException("本地工作区还有未提交的改动，无法确认保存。");
                verifyWrite?.Invoke();
                file.Flush(true);
                verifyWrite?.Invoke();
                Ready();
            }
            catch{faulted=true;throw;}
        }
    }

    internal string SourceIdentity=>Convert.ToHexString(identity);
    internal bool Owns(FileStream stream)=>window==null && ReferenceEquals(file,stream);
    internal int MetadataSize {get{lock(gate)return metadata.Count;}}
    internal bool SameSource(WorkspaceLog other)=>identity.AsSpan().SequenceEqual(other.identity);

    // Re-read the same exclusively held handle. An uncommitted append in the
    // current process is not an acceptable input to an offline export. Retain
    // the original in-memory state even if the verification fails.
    internal void VerifyCommitted(CancellationToken cancel=default,string? expectedFingerprint=null)=>
        Recheck(cancel,expectedFingerprint,null);

    void Recheck(CancellationToken cancel,string? expectedFingerprint,Locate? locate)
    {
        lock(gate)
        {
            try
            {
                Ready();
                using var probe=new WorkspaceLog(file,Convert.ToHexString(identity),false,true,cancel,window:window,locate:locate);
                if(expectedFingerprint!=null)
                {
                    probe.StartFingerprint(cancel);
                    if(probe.RecoveredTailBytes!=0 || probe.Fingerprint!=expectedFingerprint ||
                        Fingerprint!=expectedFingerprint)
                        throw new InvalidDataException("独占回读的工作区与预期摘要不一致。");
                }
                long validTail=generation==initialGeneration?RecoveredTailBytes:0;
                if(length!=probe.length || generation!=probe.generation || lastSeal!=probe.lastSeal ||
                    validTail!=probe.RecoveredTailBytes || deltaCount!=probe.deltaCount ||
                    checkpointAt!=probe.checkpointAt || !lastDigest.AsSpan().SequenceEqual(probe.lastDigest) ||
                    !metadata.AsSpan().SequenceEqual(probe.metadata.AsSpan()) ||
                    !checkpoint.AsSpan().SequenceEqual(probe.checkpoint.AsSpan()))
                    throw new InvalidDataException("工作区最新提交或日志尾部已改变，无法继续。");
                Ready();
            }
            catch(OperationCanceledException) when(cancel.IsCancellationRequested){throw;}
            catch{faulted=true;throw;}
        }
    }

    public void Dispose()
    {
        lock(gate)
        {
            if(disposed)return;
            disposed=true;
            try{StopFingerprint();}
            finally{if(!borrowed)file.Dispose();}
        }
    }
}
