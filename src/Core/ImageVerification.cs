using System.Buffers;
using System.Security.Cryptography;
namespace Apfs.Core;

/// One complete segment file and its separately verified data fork CRC-32.
public sealed record ImageSegmentVerification(int Number,long StoredBytes,long DataBytes,string StoredSha256,uint DataCrc32);

/// For a single input StoredSha256 covers the file including its wrappers and metadata.
/// For a segmented DMG it covers all complete files concatenated in segment order.
/// For a bundle this is a domain-separated digest of the named input components.
/// LogicalSha256 covers all exposed sectors in their natural order, including padding.
/// The checks stored in a DMG may cover less. Keep the two scopes separate.
public sealed record ImageVerification(long StoredBytes,long LogicalBytes,string StoredSha256,
    string LogicalSha256,ImageDetails? Dmg,bool StoredCrcVerified,int TablesVerified,long LogicalBytesWithCrc)
{
    public SparseDetails? Sparse {get;init;}
    public IReadOnlyList<ImageSegmentVerification> Segments {get;init;}=[];
    internal static ImageVerification Run(ISource source,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        cancel.ThrowIfCancellationRequested();
        var scanner=new ImageScanner(cancel,progress);
        try
        {
            if(source is UdifSource udif)return udif.Check(scanner,cancel);
            if(source is ISparseSource sparse)return sparse.Verify(scanner,cancel);
            if(source is not ImageSource file)throw new InvalidOperationException("只对已打开的本地镜像提供此检查。");
            if(!file.SameFile)throw new IOException("镜像已发生变化，请重新打开。");
            string digest=scanner.Stored(file,null);
            if(!file.SameFile)throw new IOException("检查过程中镜像发生了变化。");
            return new(file.Length,file.Length,digest,digest,null,false,0,0);
        }
        finally{scanner.Dispose();}
    }
}

internal sealed class ImageScanner(CancellationToken cancel,IProgress<ScanProgress>? progress):IDisposable
{
    readonly byte[] window=ArrayPool<byte>.Shared.Rent(1024*1024);
    long after;
    void Report(string step,long pos,long total)
    {
        if(progress==null)return;
        long now=Environment.TickCount64;
        if(pos!=0 && pos!=total && now<after)return;
        after=now+100;
        progress.Report(ScanProgress.Fraction(step,pos/(double)Math.Max(total,1)));
    }
    internal string Stored(ISource file,UdifMember? member,string step="读取镜像文件",long offset=0,long? total=null,
        IncrementalHash? combined=null)
    {
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long length=member?.FileLength??file.Length;
        Report(step,offset,total??length);
        uint crc=0;
        for(long pos=0;pos<length;)
        {
            cancel.ThrowIfCancellationRequested();
            var bytes=window.AsSpan(0,(int)Math.Min(window.Length,length-pos));
            file.Read(pos,bytes);
            sha.AppendData(bytes);
            combined?.AppendData(bytes);
            if(member?.StoredCrc!=null)
            {
                long start=Math.Max(member.DataOffset,pos);
                long end=Math.Min(member.DataOffset+member.DataLength,pos+bytes.Length);
                if(start<end)crc=Bytes.Crc32(bytes.Slice((int)(start-pos),(int)(end-start)),crc);
            }
            pos+=bytes.Length;
            Report(step,offset+pos,total??length);
        }
        cancel.ThrowIfCancellationRequested();
        if(member?.StoredCrc is uint expected && crc!=expected)
            throw new IOException((combined==null?"DMG":step)+" 存储数据区的 CRC32 与文件尾记录不一致。");
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    internal ImageVerification Logical(UdifSource src,UdifMap map,string stored)
    {
        const string step="核对展开后的镜像扇区";
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Report(step,0,src.Length);
        long covered=0;
        int groups=0;
        for(int i=0;i<map.Groups.Length;i++)
        {
            var group=map.Groups[i];
            uint crc=0;
            for(int j=group.First;j<group.First+group.Count;j++)
            {
                var run=map.Ranges[j];
                for(long pos=run.Start;pos<run.End;)
                {
                    cancel.ThrowIfCancellationRequested();
                    var bytes=window.AsSpan(0,(int)Math.Min(run.End-pos,window.Length));
                    src.Read(pos,bytes);
                    sha.AppendData(bytes);
                    // UDIF's SKIP runs give zeroes on a new image, but don't
                    // contribute to the per-table checksum.
                    if(group.Expected.HasValue && run.Kind!=UdifKind.Skip)
                    {
                        crc=Bytes.Crc32(bytes,crc);
                        covered+=bytes.Length;
                    }
                    pos+=bytes.Length;
                    Report(step,pos,src.Length);
                }
            }
            cancel.ThrowIfCancellationRequested();
            if(group.Expected is not uint expected)continue;
            if(expected!=crc)throw new IOException($"DMG 第 {i+1:N0} 张区段表对应的内容与 CRC32 记录不符。");
            groups++;
        }
        return new(map.Info.StoredBytes,src.Length,stored,Convert.ToHexStringLower(sha.GetHashAndReset()),
            map.Info,map.Info.HasStoredCrc,groups,covered);
    }
    public void Dispose()=>ArrayPool<byte>.Shared.Return(window,true);
}

internal sealed partial class UdifSource
{
    internal ImageVerification Check(ImageScanner scanner,CancellationToken cancel)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(closed,this);
            Clear();
            try
            {
                VerifyLayout(cancel,true);
                var result=files.Length==1
                    ?scanner.Logical(this,map,scanner.Stored(files[0],map.Members[0]))
                    :CheckSegments(scanner,cancel);
                VerifyLayout(cancel,true);
                cancel.ThrowIfCancellationRequested();
                return result;
            }
            finally{Clear();}
        }
    }

    ImageVerification CheckSegments(ImageScanner scanner,CancellationToken cancel)
    {
        using var combined=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var verified=new ImageSegmentVerification[files.Length];
        long offset=0;
        for(int i=0;i<files.Length;i++)
        {
            cancel.ThrowIfCancellationRequested();
            var member=map.Members[i];
            string digest=scanner.Stored(files[i],member,$"核对 DMG 第 {i+1}/{files.Length} 段",
                offset,map.Info.StoredBytes,combined);
            verified[i]=new(i+1,member.FileLength,member.DataLength,digest,member.StoredCrc!.Value);
            offset+=member.FileLength;
        }
        VerifyLayout(cancel,true);
        string packed=Convert.ToHexStringLower(combined.GetHashAndReset());
        return scanner.Logical(this,map,packed) with{Segments=Array.AsReadOnly(verified)};
    }
}
