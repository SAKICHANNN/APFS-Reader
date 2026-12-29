namespace Apfs.Core;

public sealed record SparseDetails(string Format,long StoredBytes,long LogicalBytes,long BandBytes,
    long LogicalBands,int SuppliedBands,long AbsentBytes,long ShortTailBytes,bool Directory,bool HasBackup)
{
    public long ZeroBytes=>AbsentBytes+ShortTailBytes;
}

internal interface ISparseSource:ISource,IBufferedSource
{
    SparseDetails Details {get;}
    ImageVerification Verify(ImageScanner scanner,CancellationToken cancel);
}

// Never reinterpret an unreadable assigned band as a hole.
internal sealed class SparseFile:ISparseSource
{
    readonly ImageSource file;
    readonly SparseFileIndex index;
    public SparseDetails Details=>index.Details;
    public long Length=>Details.LogicalBytes;

    internal static ISparseSource? Detect(ImageSource source,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Span<byte> magic=stackalloc byte[4];
        if(source.Length>=4)
        {
            source.Read(0,magic);
            if(magic.SequenceEqual("sprs"u8))return new SparseFile(source,cancel);
        }
        if(source.PathName.EndsWith(".sparseimage",StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("镜像缺少支持的 sprs 文件头。仅支持未加密的第 3 版稀疏镜像。");
        return null;
    }

    SparseFile(ImageSource source,CancellationToken cancel)
    {
        file=source;
        index=new SparseFileIndex(source,cancel);
        Stable(cancel);
    }
    void Stable(CancellationToken cancel)
    {
        index.Recheck(file,cancel);
        if(!file.SameFile)throw new IOException("稀疏镜像已变化，请重新打开。");
    }
    void IBufferedSource.BeginPass(bool checkLayout,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if(checkLayout)Stable(cancel);
    }
    public void Read(long offset,Span<byte> destination)
    {
        Bounds.Require(Length,offset,destination.Length);
        long band=Details.BandBytes;
        while(!destination.IsEmpty)
        {
            long inside=offset%band;
            int take=(int)Math.Min(band-inside,destination.Length);
            if(index.TryLocate(offset/band,out long at))file.Read(at+inside,destination[..take]);
            else destination[..take].Clear();
            offset+=take;destination=destination[take..];
        }
    }
    public ImageVerification Verify(ImageScanner scanner,CancellationToken cancel)
    {
        Stable(cancel);
        string stored=scanner.Stored(file,null);
        Stable(cancel);
        string logical=scanner.Stored(this,null,"核对还原后的逻辑扇区");
        Stable(cancel);
        return new(file.Length,Length,stored,logical,null,false,0,0){Sparse=Details};
    }
    public void Dispose()=>file.Dispose();
}
