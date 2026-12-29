using System.Buffers;
using System.Security.Cryptography;
namespace Apfs.Core;

/// Bounded random access to a flattened disk image. All files stay open
/// read-only with writes and deletion excluded.
internal sealed partial class UdifSource:ISource,IBufferedSource
{
    readonly ISource[] files;
    readonly UdifMap map;
    readonly object gate=new();
    const int CacheBytes=16*1024*1024;
    readonly List<(int Index,byte[] Data)> recent=[];
    int cached;
    bool closed;
    long checkXmlAfter;
    internal ImageDetails Details=>map.Info;
    public long Length=>map.Info.LogicalBytes;
    internal UdifSource(ISource source,UdifMap parsed):this([source],parsed){}
    UdifSource(ISource[] sources,UdifMap parsed)
    {
        files=sources;
        map=parsed;
    }
    internal static ISource Open(ISource src,CancellationToken cancel)
    {
        var data=UdifMap.Inspect(src,cancel);
        return data!=null?new UdifSource(src,data):src;
    }

    public void BeginPass(bool checkLayout,CancellationToken cancel)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(closed,this);
            cancel.ThrowIfCancellationRequested();
            Clear();
            if(!checkLayout && files.Length>1)
                foreach(var file in files)
                    if(file is IBufferedSource item)item.BeginPass(false,cancel);
            if(checkLayout)VerifyLayout(cancel);
        }
    }
    void VerifyLayout(CancellationToken cancel,bool full=false)
    {
        for(int i=0;i<files.Length;i++)
        {
            cancel.ThrowIfCancellationRequested();
            var file=files[i];
            if(files.Length>1 && file is IBufferedSource item && file is not ImageSource)item.BeginPass(true,cancel);
            VerifyMember(file,map.Members[i],cancel,full || files.Length>1);
        }
        cancel.ThrowIfCancellationRequested();
    }
    void VerifyMember(ISource raw,UdifMember member,CancellationToken cancel,bool full)
    {
        if(raw.Length!=member.FileLength || raw is ImageSource {SameFile:false})
            throw new IOException("DMG 文件已改变，请重新打开。");
        Span<byte> end=stackalloc byte[512];
        raw.Read(raw.Length-end.Length,end);
        if(!end.SequenceEqual(member.Footer))throw new IOException("DMG 文件尾改变，已停止读取。");
        // A file opened with FileShare.Read cannot be edited normally while
        // in use. Also sample the pinned table on demand every 30 seconds.
        if(!full && raw is ImageSource && Environment.TickCount64<checkXmlAfter)return;
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int step=Math.Min(member.XmlLength,1024*1024);
        var window=ArrayPool<byte>.Shared.Rent(step);
        try
        {
            for(int pos=0;pos<member.XmlLength;pos+=step)
            {
                cancel.ThrowIfCancellationRequested();
                var slice=window.AsSpan(0,Math.Min(step,member.XmlLength-pos));
                raw.Read(member.XmlOffset+pos,slice);
                sha.AppendData(slice);
            }
            if(!member.XmlDigest.AsSpan().SequenceEqual(sha.GetHashAndReset()))
                throw new IOException("DMG 区段索引改变，已停止读取。");
            checkXmlAfter=Environment.TickCount64+30000;
        }
        finally{ArrayPool<byte>.Shared.Return(window,true);}
    }

    public void Read(long offset,Span<byte> destination)
    {
        Bounds.Require(Length,offset,destination.Length);
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(closed,this);
            var ranges=map.Ranges;
            int lo=0,hi=ranges.Length;
            while(lo<hi)
            {
                int mid=(lo+hi)/2;
                if(ranges[mid].End<=offset)lo=mid+1;else hi=mid;
            }
            while(!destination.IsEmpty)
            {
                if(lo>=ranges.Length || offset<ranges[lo].Start)throw new IOException("DMG 扇区映射不完整。");
                var run=ranges[lo];
                long at=offset-run.Start;
                int n=(int)Math.Min(destination.Length,run.End-offset);
                var piece=destination[..n];
                switch(run.Kind)
                {
                    case UdifKind.Skip:case UdifKind.Zero:piece.Clear();break;
                    case UdifKind.Raw:ReadData(checked(run.Offset+at),piece);break;
                    default:
                        var decoded=Load(lo,run);
                        decoded.AsSpan(checked((int)at),n).CopyTo(piece);break;
                }
                lo++;offset+=n;destination=destination[n..];
            }
        }
    }

    byte[] Load(int index,UdifExtent extent)
    {
        for(int i=recent.Count-1;i>=0;i--)
        {
            var item=recent[i];
            if(item.Index!=index)continue;
            if(i!=recent.Count-1){recent.RemoveAt(i);recent.Add(item);}
            return item.Data;
        }
        var input=GC.AllocateUninitializedArray<byte>(checked((int)extent.Stored));
        ReadData(extent.Offset,input);
        int wanted=checked((int)(extent.End-extent.Start));
        while(recent.Count>=8 || cached>CacheBytes-wanted)Evict();
        byte[] result;
        try
        {
            result=extent.Kind switch
            {
                UdifKind.Zlib=>ImageDecoding.Zlib(input,wanted),
                UdifKind.Adc=>ImageDecoding.Adc(input,wanted),
                UdifKind.Lzfse=>NativeDecoder.Decode(input,wanted,EncodingKind.Lzfse),
                UdifKind.Bzip2=>NativeDecoder.Decode(input,wanted,EncodingKind.Bzip2),
                UdifKind.Xz=>NativeDecoder.Decode(input,wanted,EncodingKind.Xz),
                _=>throw new InvalidDataException("不支持的 DMG 区段编码。")
            };
        }
        catch(InvalidDataException ex){throw new IOException($"DMG 的第 {index+1:N0} 个区段解码失败。"+ex.Message,ex);}
        recent.Add((index,result));cached+=result.Length;
        return result;
    }

    void Evict()
    {
        var item=recent[0];
        CryptographicOperations.ZeroMemory(item.Data);
        cached-=item.Data.Length;
        recent.RemoveAt(0);
    }
    void Clear(){while(recent.Count>0)Evict();}
    public void Dispose()
    {
        lock(gate)
        {
            if(closed)return;
            closed=true;
            Clear();
            Exception? failure=null;
            foreach(var file in files)
                try{file.Dispose();}catch(Exception ex){failure??=ex;}
            if(failure!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }
}
