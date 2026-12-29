using System.Security.Cryptography;

namespace Apfs.Reader;

internal sealed partial class WorkspaceFileGuard
{
    internal static string[] CheckIndexPath(string path)=>Components(path,".apfsidx");

    internal static PartitionIndexFile StageIndexAwayFrom(string path,long partitionBytes,SourceExclusion source)=>
        Index(path,partitionBytes,source,true);

    internal static PartitionIndexFile OpenIndexAwayFrom(string path,long partitionBytes,SourceExclusion source)=>
        Index(path,partitionBytes,source,false);

    static PartitionIndexFile Index(string path,long partitionBytes,SourceExclusion source,bool create)
    {
        long expected=PartitionIndexFile.ExpectedBytes(partitionBytes);
        var guard=new WorkspaceFileGuard(path,create,create?expected:null,inspect:!create,
            exclude:source,indexPartitionBytes:partitionBytes);
        try
        {
            return new(guard,partitionBytes,guard.destination!,create?guard.RenameStage:null);
        }
        catch{guard.Dispose();throw;}
    }
}

// The caller never receives the underlying writable handle. Freeze the same
// stream before readback, and leave it readable after successful publication.
internal sealed class PartitionIndexFile:Stream
{
    enum State { Writing,Publishing,Reading,Faulted,Closed }
    readonly object gate=new();
    readonly Stream file;
    readonly IDisposable owner;
    readonly long expected;
    readonly WorkspaceFileGuard.DestinationProof destination;
    readonly Action<CancellationToken>? rename;
    State state;
    internal Stream Stream=>this;
    internal string PartialPath {get;}

    internal static long ExpectedBytes(long partitionBytes)
    {
        if(partitionBytes is <=0 or >(16L<<40))throw new ArgumentOutOfRangeException(nameof(partitionBytes));
        return ((partitionBytes-1)/(1<<20)+1)*32+96;
    }

    // Only WorkspaceFileGuard can supply the private non-replacing rename.
    internal PartitionIndexFile(WorkspaceFileGuard guard,long partitionBytes,
        WorkspaceFileGuard.DestinationProof destination,Action<CancellationToken>? rename)
        :this(guard.Stream,guard,partitionBytes,destination,guard.PartialPath,rename){}

    internal PartitionIndexFile(MemoryStream file,long partitionBytes,
        WorkspaceFileGuard.DestinationProof destination,Action<CancellationToken>? rename)
        :this(file,file,partitionBytes,destination,rename==null?"":"memory.partial",rename){}

    PartitionIndexFile(Stream file,IDisposable owner,long partitionBytes,
        WorkspaceFileGuard.DestinationProof destination,string partialPath,Action<CancellationToken>? rename)
    {
        ArgumentNullException.ThrowIfNull(destination);
        expected=ExpectedBytes(partitionBytes);
        bool create=rename!=null;
        if(!file.CanRead || !file.CanSeek || file.CanWrite!=create || file.Length!=(create?0:expected) ||
            create!=partialPath.EndsWith(".partial",StringComparison.Ordinal))
            throw new IOException("分区索引的访问模式或长度不符。");
        this.file=file;
        this.owner=owner;
        this.destination=destination;
        this.rename=rename;
        PartialPath=partialPath;
        state=create?State.Writing:State.Reading;
    }

    void Check(bool write=false)
    {
        ObjectDisposedException.ThrowIf(state==State.Closed,this);
        if(state is State.Publishing or State.Faulted)throw new InvalidOperationException("分区索引已停止接受操作。");
        if(write && state!=State.Writing)throw new NotSupportedException("分区索引为只读。");
    }

    // expectedSha256 covers every byte including the index header and trailer.
    // No retry, deletion or path-based reopen after any failure.
    internal void Publish(string expectedSha256,CancellationToken cancel=default)
    {
        lock(gate)
        {
            Check(true);
            state=State.Publishing;
            try
            {
                cancel.ThrowIfCancellationRequested();
                if(expectedSha256 is not {Length:64} || !expectedSha256.All(char.IsAsciiHexDigit) ||
                    file.Length!=expected)throw new InvalidDataException("分区索引长度或预期摘要无效。");
                destination.Verify();
                if(file is FileStream disk)disk.Flush(true);
                else file.Flush();
                file.Position=0;
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer=new byte[Math.Min(expected,1<<20)];
                for(long left=expected;left>0;)
                {
                    cancel.ThrowIfCancellationRequested();
                    int n=(int)Math.Min(left,buffer.Length);
                    file.ReadExactly(buffer,0,n);
                    hash.AppendData(buffer,0,n);
                    left-=n;
                }
                if(file.Length!=expected || file.Position!=expected ||
                    !hash.GetHashAndReset().AsSpan().SequenceEqual(Convert.FromHexString(expectedSha256)))
                    throw new InvalidDataException("分区索引完整回读摘要不符，未发布。");
                file.Position=0;
                cancel.ThrowIfCancellationRequested();
                destination.Verify();
                cancel.ThrowIfCancellationRequested();
                rename!(cancel);
                state=State.Reading;
            }
            catch{state=State.Faulted;throw;}
        }
    }

    public override bool CanRead {get{lock(gate)return state is State.Writing or State.Reading;}}
    public override bool CanSeek=>CanRead;
    public override bool CanWrite {get{lock(gate)return state==State.Writing;}}
    public override long Length {get{lock(gate){Check();return file.Length;}}}
    public override long Position
    {
        get{lock(gate){Check();return file.Position;}}
        set=>Seek(value,SeekOrigin.Begin);
    }
    public override long Seek(long offset,SeekOrigin origin)
    {
        lock(gate)
        {
            Check();
            long start=origin switch{SeekOrigin.Begin=>0,SeekOrigin.Current=>file.Position,SeekOrigin.End=>file.Length,
                _=>throw new ArgumentOutOfRangeException(nameof(origin))};
            if(offset< -start || offset>expected-start)throw new IOException("分区索引位置越界。");
            return file.Seek(start+offset,SeekOrigin.Begin);
        }
    }
    public override int Read(byte[] buffer,int offset,int count)=>Read(buffer.AsSpan(offset,count));
    public override int Read(Span<byte> buffer)
    {
        lock(gate)
        {
            Check();
            try{return file.Read(buffer);}
            catch{state=State.Faulted;throw;}
        }
    }
    public override void Write(byte[] buffer,int offset,int count)=>Write(buffer.AsSpan(offset,count));
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        lock(gate)
        {
            Check(true);
            try
            {
                if(buffer.Length>expected-file.Position)throw new IOException("分区索引写入超出预期长度。");
                file.Write(buffer);
            }
            catch{state=State.Faulted;throw;}
        }
    }
    public override void SetLength(long value)
    {
        lock(gate)
        {
            Check(true);
            try
            {
                if(value<0 || value>expected)throw new IOException("分区索引长度越界。");
                file.SetLength(value);
            }
            catch{state=State.Faulted;throw;}
        }
    }
    public override void Flush()
    {
        lock(gate)
        {
            Check();
            try{file.Flush();}
            catch{state=State.Faulted;throw;}
        }
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing)lock(gate)
        {
            if(state==State.Closed)return;
            if(state==State.Publishing)throw new InvalidOperationException("正在封存分区索引。");
            state=State.Closed;
            owner.Dispose();
        }
        base.Dispose(disposing);
    }
}
