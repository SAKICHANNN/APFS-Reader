using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Reader.Images;
using CopyLayout=Apfs.Reader.Transactions.ExistingVolume.CopyLayout;

namespace Apfs.Reader;

// 仅用于全新镜像。创建、顺序写、封存、可选修订、只读核对和最终改名始终使用同一个独占句柄。
// 调用方须用返回的 ISource 核对文件系统内容，只有核对成功才调用 Commit。
// 失败或取消后保留随机 .partial，不删除、不覆盖、不尝试重新打开。
internal sealed partial class FreshImageFile:IDisposable
{
    enum Stage { Writing,Sealing,Sealed,CheckingDisk,Revising,Published,Faulted,Closed }
    readonly object gate=new();
    readonly WorkspaceFileGuard guard;
    readonly IncrementalHash digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    readonly long length;
    readonly bool revisable;
    // An empty starter has a bounded prefix. A writable stage can change
    // any slot, so the whole file still counts against host free space.
    internal static bool SparseStage(long bytes)=>bytes is (16L<<30) or (64L<<30);
    internal static ImageAllocation DiskAllocation(NativeDiskLayout disk,CopyLayout? copy=null)
    {
        if(copy==null)return ChunkActiveImage.Supports(disk.PartitionBytes)?
            ImageAllocation.SparseStage:ImageAllocation.Dense;
        if(!copy.Framed || !NativeDiskLayout.SparseCopy(disk.PartitionBytes) ||
            copy.Length!=disk.PartitionBytes || copy.RequiredBytes<=0 ||
            copy.RequiredBytes>CopyLayout.ChargeCeiling(disk.PartitionBytes))
            throw new InvalidOperationException("The sparse copy must describe the complete GPT partition.");
        return ImageAllocation.SparseCopy;
    }

    internal static long SeedAllowance(long bytes)=>bytes switch
    {
        4096L<<20=>32L<<20,
        16384L<<20=>64L<<20,
        // The empty 64 GiB layout ends at block 29,528.
        65536L<<20=>128L<<20,
        _=>0
    };
    readonly ImageAllocation allocation;
    readonly CopyLayout? copy;
    Stage stage;
    long written;
    string? hash;
    bool inspected;
    Reader? current;

    internal string PartialPath=>guard.PartialPath;
    internal long Written {get{lock(gate)return written;}}
    internal string Sha256 {get{lock(gate)return hash??throw new InvalidOperationException("镜像尚未封存。");}}

    internal static FreshImageFile Create(string target,long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        return new(target,bytes);
    }

    internal static FreshImageFile CreateSparse(string target,FreshImage recipe)=>
        new(target,recipe.Length,allocation:ImageAllocation.SparseExport,export:new(recipe));

    internal static FreshImageFile CreateCopy(string target,CopyLayout plan)=>
        new(target,plan.Length,allocation:ImageAllocation.SparseCopy,copy:plan);

    internal static FreshImageFile CreateSeed(string target,long bytes)
    {
        if(SeedAllowance(bytes)==0)throw new ArgumentOutOfRangeException(nameof(bytes));
        return new(target,bytes,allocation:ImageAllocation.SparseSeed);
    }

    FreshImageFile(string target,long bytes,bool revisable=false,ImageAllocation allocation=ImageAllocation.Dense,
        NativeDiskLayout? disk=null,SparseExport? export=null,CopyLayout? copy=null)
    {
        length=bytes;
        this.revisable=revisable;
        this.allocation=allocation;
        this.copy=copy;
        try
        {
            if(disk!=null)
            {
                if(revisable==(copy!=null || ChunkActiveImage.Supports(bytes)) || allocation!=DiskAllocation(disk,copy) ||
                    bytes!=disk.PartitionBytes || export!=null)
                    throw new InvalidOperationException("分区容量与新建 GPT 镜像不符。");
                layout=disk;
                envelope=new GptEnvelope(disk);
                guard=WorkspaceFileGuard.StageDisk(target,disk,copy);
                try{envelope.Initialize(guard);}
                catch{guard.Dispose();throw;}
                return;
            }
            guard=allocation==ImageAllocation.Dense?WorkspaceFileGuard.StageImage(target,bytes):
                WorkspaceFileGuard.StageSparse(target,bytes,allocation,export,copy);
        }
        catch{digest.Dispose();throw;}
    }

    internal const long ReserveBytes=128L<<20;

    internal static void RequireRoom(long available,long remaining)
    {
        if(remaining<0 || available<ReserveBytes || available-ReserveBytes<remaining)
            throw new IOException("目标空间不足，写完新镜像后需要至少保留 128 MiB。");
    }

    void Require(Stage expected)
    {
        ObjectDisposedException.ThrowIf(stage==Stage.Closed,this);
        if(stage!=expected)throw new InvalidOperationException("当前镜像状态不允许此操作。");
    }

    void Fail()
    {
        if(stage is not (Stage.Closed or Stage.Published))stage=Stage.Faulted;
    }

    internal void Append(ReadOnlySpan<byte> data)
    {
        lock(gate)
        {
            try
            {
                Require(Stage.Writing);
                if(data.Length>length-written)throw new IOException("追加数据超过新镜像的预定长度。");
                var file=guard.Stream;
                bool sparse=allocation!=ImageAllocation.Dense;
                long limit=guard.InitialRegion(length,allocation);
                bool fixedSize=sparse || layout!=null;
                long position=Position(written,data.Length);
                if(file.Length!=(fixedSize?StoredBytes:written) || file.Position!=position)
                    throw new IOException("镜像顺序写入位置异常。");
                // Only a dense GPT stage has already allocated the entire
                // partition while writing its trailing header.
                long needed=layout==null || sparse?Math.Max(0,limit-written):0;
                bool skip;
                if(copy!=null)(needed,skip)=copy.Match(written,data);
                else skip=sparse && !data.ContainsAnyExcept((byte)0);
                RequireRoom(guard.AvailableBytes(),needed);
                digest.AppendData(data);
                // Skip zeroes only during initialization of an empty
                // file. Every subsequent in-place edit writes its bytes.
                if(skip)
                    file.Position=checked(position+data.Length);
                else
                {
                    if(copy==null && written+data.Length>limit)
                        throw new IOException("镜像在预计使用范围外包含非零数据。");
                    file.Write(data);
                }
                if(file.Position!=position+data.Length || file.Length!=(fixedSize?StoredBytes:written+data.Length))
                    throw new IOException("新镜像未完整写入。");
                written+=data.Length;
            }
            catch{Fail();throw;}
        }
    }

    internal ISource Seal(CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        lock(gate)
        {
            try
            {
                Require(Stage.Writing);
                stage=Stage.Sealing;
                cancel.ThrowIfCancellationRequested();
                if(written!=length)throw new IOException("新镜像尚未写满预定长度，不能封存。");
                var file=guard.Stream;
                file.Flush(true);
                CheckStage();
                file.Position=Position(0,0);
                using var check=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer=new byte[Math.Min(1<<20,length)];
                long at=0;
                void Report()
                {
                    progress?.Report(new("回读新镜像并核对 SHA-256",at,length));
                    cancel.ThrowIfCancellationRequested();
                    Require(Stage.Sealing);
                }
                try
                {
                    Report();
                    while(at<length)
                    {
                        cancel.ThrowIfCancellationRequested();
                        var chunk=buffer.AsSpan(0,(int)Math.Min(buffer.Length,length-at));
                        file.ReadExactly(chunk);
                        check.AppendData(chunk);
                        at+=chunk.Length;
                        if(at==length || at%(16<<20)==0)Report();
                    }
                }
                finally{Array.Clear(buffer);}
                var expected=digest.GetHashAndReset();
                if(!expected.AsSpan().SequenceEqual(check.GetHashAndReset()))
                    throw new IOException("新镜像回读的 SHA-256 与写入内容不符，不能发布。");
                CheckStage();
                cancel.ThrowIfCancellationRequested();
                hash=Convert.ToHexString(expected);
                if(copy!=null && hash!=copy.Digest)
                    throw new IOException("The sealed file does not match the planned APFS copy.");
                stage=Stage.Sealed;
                return current=new Reader(this);
            }
            catch{Fail();throw;}
        }
    }

    // 只读视图不拥有文件句柄，便于上层释放校验会话后再显式提交。
    sealed class Reader(FreshImageFile owner):ISource
    {
        bool closed;
        public long Length=>owner.length;
        public void Read(long offset,Span<byte> destination)
        {
            lock(owner.gate)
            {
                try
                {
                    ObjectDisposedException.ThrowIf(closed,this);
                    owner.Require(Stage.Sealed);
                    if(!ReferenceEquals(owner.current,this))throw new InvalidOperationException("镜像读视图已过期。");
                    Bounds.Require(Length,offset,destination.Length);
                    var file=owner.guard.Stream;
                    if(file.Length!=owner.StoredBytes)throw new IOException("封存的新镜像长度已改变。");
                    file.Position=owner.Position(offset,destination.Length);
                    file.ReadExactly(destination);
                    if(!destination.IsEmpty)owner.inspected=true;
                }
                catch{destination.Clear();owner.Fail();throw;}
            }
        }
        public void Dispose(){lock(owner.gate)closed=true;}
    }

    internal bool CanPublish(WorkspaceFileGuard candidate)=>ReferenceEquals(guard,candidate) &&
        Monitor.IsEntered(gate) && stage==Stage.Sealed && inspected && (chunkToken==null || confirmingChunk) &&
        (envelope==null || diskSha256!=null);

    internal void Commit(CancellationToken cancel=default,IProgress<ScanProgress>? diskProgress=null)
    {
        lock(gate)
        {
            try
            {
                Require(Stage.Sealed);
                cancel.ThrowIfCancellationRequested();
                if(chunkToken!=null && !confirmingChunk)throw new InvalidOperationException("请先核对最新可写卷的版本和完整指纹。");
                if(!inspected)throw new InvalidOperationException("请先通过只读句柄核对镜像内容。");
                if(envelope!=null)
                {
                    if(diskSha256==null)throw new InvalidOperationException("请先核对完整磁盘镜像的摘要。");
                    _=FinalDiskDigest(cancel,diskProgress);
                }
                guard.PublishStage(this,cancel);
                stage=Stage.Published;
            }
            catch{Fail();throw;}
        }
    }

    public void Dispose()
    {
        lock(gate)
        {
            if(stage==Stage.Closed)return;
            stage=Stage.Closed;
            try{digest.Dispose();}
            finally{guard.Dispose();}
        }
    }
}
