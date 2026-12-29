using Apfs.Core;
using System.Buffers;
using System.Security.Cryptography;
namespace Apfs.Mount;

// APFS decompression already reads the whole member for a one-byte request.
// Only keep bytes that were decoded but have not been delivered to this open
// file handle. A seek, timeout, second handle or rewind never sees this tail.
internal sealed class TailBudget
{
    internal const int Unit=65536,Limit=128;
    int active;
    internal int Active=>Volatile.Read(ref active);
    internal byte[]? Take()
    {
        if(Interlocked.Increment(ref active)<=Limit)
        {
            try
            {
                byte[] bytes=ArrayPool<byte>.Shared.Rent(Unit);
                if(bytes.Length==Unit)return bytes;
                ArrayPool<byte>.Shared.Return(bytes,true);
            }
            catch{Interlocked.Decrement(ref active);throw;}
        }
        Interlocked.Decrement(ref active);
        return null;
    }
    internal void GiveBack(byte[] data)
    {
        ArrayPool<byte>.Shared.Return(data,true);
        Interlocked.Decrement(ref active);
    }
}

internal sealed class DecodedTail(Catalog catalog,Entry file,TailBudget slots,MountCounters counters):IDisposable
{
    readonly object gate=new();
    byte[]? saved;
    long next,expires;
    int cursor,end;
    bool closed;
    internal void Read(Entry entry,long offset,Span<byte> destination,long? clock=null)
    {
        if(!ReferenceEquals(entry,file))throw new IOException("压缩文件句柄不匹配。");
        Bounds.Require(file.Length,offset,destination.Length);
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(closed,this);
            try
            {
                if(saved!=null)
                {
                    if(offset!=next || (clock??Environment.TickCount64)>=expires)Release();
                    else
                    {
                        catalog.Verify(false);
                        if(!file.Readable)throw new IOException("该项目已不可读。");
                        int n=Math.Min(destination.Length,end-cursor);
                        var bytes=saved.AsSpan(cursor,n);
                        bytes.CopyTo(destination);
                        CryptographicOperations.ZeroMemory(bytes);
                        counters.ServedTail(n);
                        next+=n;
                        cursor+=n;
                        if(cursor==end)Release();
                        if(catalog.Faulted)throw new IOException("卷在读取时已断开。");
                        offset+=n;
                        destination=destination[n..];
                    }
                }
                if(destination.IsEmpty)return;
                long after=offset+destination.Length;
                int partial=after==file.Length?0:Math.Min((int)(after%TailBudget.Unit),destination.Length);
                if(partial==0 || (saved=slots.Take())==null)
                {
                    catalog.Read(file,offset,destination);
                    return;
                }
                int prefix=destination.Length-partial;
                if(prefix>0)
                {
                    catalog.Read(file,offset,destination[..prefix]);
                    offset+=prefix;
                    destination=destination[prefix..];
                }
                end=(int)Math.Min(TailBudget.Unit-offset%TailBudget.Unit,file.Length-offset);
                catalog.Read(file,offset,saved.AsSpan(0,end));
                var ready=saved.AsSpan(0,partial);
                ready.CopyTo(destination);
                CryptographicOperations.ZeroMemory(ready);
                cursor=partial;
                next=after;
                expires=(clock??Environment.TickCount64)+1000;
            }
            catch{Release();throw;}
        }
    }
    void Release()
    {
        if(saved==null)return;
        slots.GiveBack(saved);
        saved=null;
        cursor=end=0;
    }
    public void Dispose()
    {
        lock(gate){closed=true;Release();}
    }
}
