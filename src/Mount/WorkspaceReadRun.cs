using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Apfs.Mount;

internal sealed partial record WorkspaceData
{
    [InlineArray(WorkspaceLog.MaxRun)]
    struct Window { WorkspaceChunk first; }

    // Do not read extra bytes to complete a group. Never span an inherited
    // page, rewritten row, partial block or intervening commit record.
    int ReadAdjacent(WorkspaceLog log,long key,WorkspaceChunk first,Span<byte> destination)
    {
        Window chunks=default;
        chunks[0]=first;
        int limit=Math.Min(WorkspaceLog.MaxRun,destination.Length/Page);
        int count=1;
        while(count<limit && pages.TryGetValue(key+count,out var next) &&
            next.Length==Page && next.Offset>0 &&
            next.Offset-WorkspaceLog.FullRecordBytes==chunks[count-1].Offset)
        {
            chunks[count++]=next;
        }
        int bytes=count*Page;
        if(count==1)log.Read(first,destination[..Page]);
        else log.ReadRun(chunks[..count],destination[..bytes]);
        return bytes;
    }
}

internal sealed partial class WorkspaceLog
{
    internal const int MaxRun=16,FullRecordBytes=RecordPages*Page;

    void ReadChunk(WorkspaceChunk chunk,Span<byte> destination,ReadOnlySpan<byte> raw=default)
    {
        if(chunk.Length is <1 or >MaxChunk || chunk.Length!=destination.Length)
            throw new InvalidDataException("Invalid workspace block length.");
        Span<byte> digest=stackalloc byte[32],actual=stackalloc byte[32];
        DecodeDigest(chunk.Sha256,digest);
        ReadRecord(chunk.Offset,Block,destination,digest,raw);
        SHA256.HashData(destination,actual);
        if(!actual.SequenceEqual(digest))
            throw new InvalidDataException("本地数据块内容校验失败，已停止读写。");
    }

    // Only the physical read is grouped. Parse and hash each block against
    // its own reference. Clear staging bytes before releasing the buffer.
    internal void ReadRun(ReadOnlySpan<WorkspaceChunk> chunks,Span<byte> destination)
    {
        if(chunks.Length is <2 or >MaxRun || destination.Length!=chunks.Length*MaxChunk)
            throw new ArgumentException("Expected a bounded run of whole workspace blocks.");
        lock(gate)
        {
            byte[]? rented=null;
            int bytes=chunks.Length*FullRecordBytes;
            try
            {
                Ready();
                long start=chunks[0].Offset;
                if(start<Page || start%Page!=0 || start>length-bytes)
                    throw new InvalidDataException("Invalid workspace read range.");
                for(int i=0;i<chunks.Length;i++)
                    if(chunks[i].Length!=MaxChunk || chunks[i].Offset!=start+i*FullRecordBytes)
                        throw new InvalidDataException("Workspace blocks are not contiguous.");
                rented=ArrayPool<byte>.Shared.Rent(bytes);
                ReadAt(start,rented.AsSpan(0,bytes));
                for(int i=0;i<chunks.Length;i++)
                    ReadChunk(chunks[i],destination.Slice(i*MaxChunk,MaxChunk),
                        rented.AsSpan(i*FullRecordBytes,FullRecordBytes));
                Ready();
            }
            catch{destination.Clear();faulted=true;throw;}
            finally
            {
                if(rented!=null)
                {
                    rented.AsSpan(0,bytes).Clear();
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
    }
}
