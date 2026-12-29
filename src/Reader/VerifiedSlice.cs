using System.Buffers;
using System.Security.Cryptography;
using Apfs.Core;

namespace Apfs.Reader;

// Borrows one already bounded partition. Its owner retains the channel and
// forwards asynchronous loss to Invalidate. The digest is of the raw bytes,
// not a claim about the hardware, the selected APFS volume or its projection.
internal sealed partial class VerifiedSlice:ISource,ISourceInterruption,IBufferedSource,IVerifiedExtentSource
{
    internal const int Block=1<<20;
    const int Digest=SHA256.HashSizeInBytes;
    // In-memory pins use at most 128 MiB plus a 1 MiB work buffer.
    // Streaming index creation instead has at most two 1 MiB work buffers.
    internal const long MaxLength=4L<<40;
    readonly ISource source;
    readonly byte[] hashes;
    readonly object gate=new();
    IOException? fault;
    int disposed,notified;
    public long Length {get;}
    internal string Sha256 {get;}
    internal event Action<Exception>? Invalidated;

    // Catalog polls this from inside its own locks, including on cache hits.
    string? Upstream=>(source as ISourceInterruption)?.InterruptionReason;
    public string? InterruptionReason=>Volatile.Read(ref fault)?.Message??
        (Volatile.Read(ref disposed)!=0?"已关闭分区核验视图。":Upstream);

    internal static VerifiedSlice Open(ISource source,long expectedLength,string? expectedSha256=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        Validate(source,expectedLength,MaxLength,expectedSha256,cancel);
        return new(source,expectedLength,expectedSha256,cancel,progress);
    }

    static void Validate(ISource source,long expectedLength,long limit,string? expectedSha256,CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancel.ThrowIfCancellationRequested();
        if(expectedLength<=0 || expectedLength>limit)
            throw new ArgumentOutOfRangeException(nameof(expectedLength),$"分区核验只接受非空、至多 {limit>>40} TiB 的来源。");
        if(expectedSha256!=null && (expectedSha256.Length!=64 || !expectedSha256.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("分区摘要必须是完整的 SHA-256。",nameof(expectedSha256));
        if(source.Length!=expectedLength)throw Changed();
    }

    VerifiedSlice(ISource source,long length,string? expected,CancellationToken cancel,IProgress<ScanProgress>? progress,
        PartitionIndex? index=null)
    {
        this.source=source;
        Length=length;
        this.index=index;
        hashes=index==null?new byte[checked((int)(((length-1)/Block+1)*Digest))]:[];
        using var full=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=ArrayPool<byte>.Shared.Rent(Block);
        try
        {
            Scan(buffer,full,cancel,progress);
            Sha256=Convert.ToHexString(full.GetHashAndReset());
            if(expected!=null && !Sha256.Equals(expected,StringComparison.OrdinalIgnoreCase))
                throw new IOException("分区内容与指定的 SHA-256 不符。");
            index?.FlushTable(cancel);
            Scan(buffer,null,cancel,progress);
            if(index!=null)
            {
                Check(cancel);
                index.Seal(Sha256,cancel);
                Check(cancel);
                index.Authenticate(null,Sha256,cancel,progress);
                Check(cancel);
            }
        }
        finally{ArrayPool<byte>.Shared.Return(buffer,true);}
    }

    static IOException Changed()=>new("分区长度或内容已变化，已停止读取。");
    void Running()
    {
        if(Volatile.Read(ref fault) is {} error)throw new IOException(error.Message,error);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed)!=0,this);
    }
    void Check(CancellationToken cancel)
    {
        Running();
        if(Upstream is {} reason)throw new IOException(reason);
        if(source.Length!=Length)throw Changed();
        Running();
        cancel.ThrowIfCancellationRequested();
    }

    void Scan(byte[] buffer,IncrementalHash? first,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        string step=first!=null?"读取完整分区并记录分块摘要":"重新读取并比对全部分区数据";
        var phase=first!=null?PartitionScanStage.FirstRead:PartitionScanStage.ConfirmRead;
        progress?.Report(new(step,0,Length){PartitionStage=phase});
        Check(cancel);
        if(source is IBufferedSource buffered)buffered.BeginPass(true,cancel);
        if(first!=null && index!=null && Length>=16L*Block)
        {
            CaptureBlocks(buffer,first,index,cancel,progress,step);
            return;
        }
        for(long at=0;at<Length;)
        {
            int count=Fetch(at,buffer,first,cancel,scanning:true);
            at+=count;
            if(at==Length || at%(16<<20)==0)progress?.Report(new(step,at,Length){PartitionStage=phase});
        }
        Check(cancel);
    }

    // Always use the very buffer checked here. The final block has no padding.
    int Fetch(long at,byte[] buffer,IncrementalHash? first,CancellationToken cancel,bool scanning=false)
    {
        Check(cancel);
        var part=buffer.AsSpan(0,(int)Math.Min(Block,Length-at));
        int offset=checked((int)(at/Block)*Digest);
        Span<byte> pin=stackalloc byte[Digest];
        if(first==null)
        {
            if(index==null)hashes.AsSpan(offset,Digest).CopyTo(pin);
            else
            {
                index.Get(offset,pin,scanning,cancel);
                Check(cancel);
            }
        }
        // Different initial bytes also catch a repeatable short fill by an
        // incorrect ISource that violates its exact-read contract.
        part.Fill(first!=null?(byte)0x55:(byte)0xaa);
        source.Read(at,part);
        if(first!=null)
        {
            SHA256.HashData(part,pin);
            first.AppendData(part);
            if(index==null)pin.CopyTo(hashes.AsSpan(offset,Digest));
            else
            {
                Check(cancel);
                index.Append(offset,pin);
            }
        }
        else
        {
            Span<byte> current=stackalloc byte[Digest];
            SHA256.HashData(part,current);
            if(!current.SequenceEqual(pin))throw Changed();
        }
        Check(cancel);
        return part.Length;
    }

    public void Read(long offset,Span<byte> destination)=>Read(offset,destination,default);
    internal void Read(long offset,Span<byte> destination,CancellationToken cancel)=>
        Access(offset,destination,null,cancel);
    void IBufferedSource.BeginPass(bool checkLayout,CancellationToken cancel)=>
        Access(0,[],checkLayout,cancel);

    void IVerifiedExtentSource.ReadExtents(ReadOnlySpan<Run> parts,long offset,Span<byte> destination,
        CancellationToken cancel)
    {
        if(parts.IsEmpty)
        {
            destination.Clear();
            throw new InvalidDataException("文件缺少数据区段。");
        }
        Access(offset,destination,null,cancel,parts);
    }

    void Access(long offset,Span<byte> destination,bool? beginPass,CancellationToken cancel,
        ReadOnlySpan<Run> parts=default)
    {
        bool entered=false;
        try
        {
            // Mapped offsets belong to the file. A sparse file can be
            // larger than its partition. Check each physical range below.
            if(parts.IsEmpty)Bounds.Require(Length,offset,destination.Length);
            if(Monitor.IsEntered(gate))
            {
                var reentry=new IOException("分区核验期间不能重入同一个来源。");
                Invalidate(reentry);
                throw reentry;
            }
            // Waiters and loss observers must be able to stop even if the
            // current transfer is still blocked in the borrowed source.
            do
            {
                Running();
                cancel.ThrowIfCancellationRequested();
                Monitor.TryEnter(gate,50,ref entered);
            }while(!entered);
            try
            {
                Check(cancel);
                if(beginPass is bool layout && source is IBufferedSource buffered)
                    buffered.BeginPass(layout,cancel);
                if(!parts.IsEmpty)TransferExtents(parts,offset,destination,cancel);
                else if(!destination.IsEmpty)Transfer(offset,destination,cancel);
                index?.CheckLength();
                Check(cancel);
            }
            catch(OperationCanceledException e) when(cancel.IsCancellationRequested &&
                e.CancellationToken==cancel && InterruptionReason==null){throw;}
            catch(ObjectDisposedException) when(Volatile.Read(ref disposed)!=0){throw;}
            catch(Exception e)
            {
                Invalidate(e);
                throw new IOException(fault!.Message,fault);
            }
        }
        catch{destination.Clear();throw;}
        finally
        {
            if(entered)Monitor.Exit(gate);
            Notify();
        }
    }

    void Transfer(long offset,Span<byte> destination,CancellationToken cancel)
    {
        var buffer=ArrayPool<byte>.Shared.Rent(Block);
        try
        {
            while(!destination.IsEmpty)
            {
                int skip=(int)(offset%Block);
                int size=Fetch(offset-skip,buffer,null,cancel);
                int take=Math.Min(size-skip,destination.Length);
                buffer.AsSpan(skip,take).CopyTo(destination);
                destination=destination[take..];
                offset+=take;
            }
        }
        finally{ArrayPool<byte>.Shared.Return(buffer,true);}
    }

    // Set the latch immediately, even while another thread is in source.Read.
    // A synchronous failure in the borrowed source defers notification until
    // the output has been cleared and the outermost call releases its lock.
    internal void Invalidate(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        Interlocked.CompareExchange(ref fault,error as IOException??new IOException("分区读取失败。",error),null);
        Notify();
    }

    void Notify()
    {
        if(Volatile.Read(ref fault) is not {} error || Monitor.IsEntered(gate) ||
            Interlocked.Exchange(ref notified,1)!=0)return;
        if(Invalidated is not {} handlers)return;
        foreach(Action<Exception> observer in handlers.GetInvocationList())
        {
            try{observer(error);}
            catch(Exception ex)
            {
                // A failing subscriber cannot suppress the source error or
                // leave other catalog views unaware of it.
                System.Diagnostics.Trace.TraceWarning("通知分区核验失败时出现异常（{0}）。",ex.GetType().Name);
            }
        }
    }

    public void Dispose()=>Interlocked.Exchange(ref disposed,1);
}
