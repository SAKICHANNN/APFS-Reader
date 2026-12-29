using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace Apfs.Mount;

internal sealed partial record WorkspaceData
{
    // A bounded cache of the encoded rows of a dense local file. Keys use
    // reference identity and do not keep old versions alive. The cache holds
    // no file content and never changes WorkspaceData equality or JSON.
    const int GroupSize=256;
    const int RowBytes=WorkspaceManifest.BlockBytes;
    sealed record Group(byte[] Rows,long[] Ranges);
    static readonly ConditionalWeakTable<WorkspaceData,Group?[]> groups=new();

    // Only a successful Write may pass rows to a new version. Its length
    // cannot shrink, SourceLimit stays fixed and pages outside [first,last]
    // are the same immutable chunks. Invalidate every affected group. A gap,
    // resize, import or replay starts again with the ordinary encoder.
    WorkspaceData AfterWrite(long length,ImmutableSortedDictionary<long,WorkspaceChunk> index,
        long first,long last)
    {
        var next=new WorkspaceData(length,SourceLimit,index);
        if(BlockCount<GroupSize || first>BlockCount || length<Length || index.Count!=Math.Max(BlockCount,last+1) ||
            !groups.TryGetValue(this,out var old))return next;
        int complete=index.Count/GroupSize;
        if(complete==old.Length && first>=old.Length*GroupSize)
            groups.Add(next,old);
        else
        {
            var keep=new Group?[complete];
            Array.Copy(old,keep,old.Length);
            int from=(int)(first/GroupSize);
            int end=Math.Min(complete,(int)(last/GroupSize)+1);
            if(end>from)Array.Clear(keep,from,end-from);
            groups.Add(next,keep);
        }
        return next;
    }

    // The first pass uses the full encoder. Only its contiguous logical
    // sequence 0..N-1 is eligible. Copy before CheckRanges sorts its scratch
    // space. The full cross-file range check still runs on every commit.
    void RememberDenseRows(ReadOnlySpan<byte> rows,ReadOnlySpan<long> ranges)
    {
        var packed=new Group?[BlockCount/GroupSize];
        for(int i=0;i<packed.Length;i++)
            packed[i]=CopyGroup(rows,ranges,i*GroupSize);
        groups.AddOrUpdate(this,packed);
    }

    static Group CopyGroup(ReadOnlySpan<byte> rows,ReadOnlySpan<long> ranges,int start)=>
        new(rows.Slice(start*RowBytes,GroupSize*RowBytes).ToArray(),ranges.Slice(start,GroupSize).ToArray());

    internal void Pack(long number,WorkspaceChunk chunk,Span<byte> row,out long position)
    {
        ValidateBlock(number,chunk,row[20..]);
        BinaryPrimitives.WriteInt64LittleEndian(row,number);
        BinaryPrimitives.WriteInt64LittleEndian(row[8..],chunk.Offset);
        BinaryPrimitives.WriteInt32LittleEndian(row[16..],chunk.Length);
        position=WorkspaceManifest.Range(chunk);
    }

    internal bool TryWriteRows(Span<byte> rows,Span<long> ranges)
    {
        if(BlockCount<GroupSize)return false;
        if(!groups.TryGetValue(this,out var packed))
        {
            bool dense=true;
            int row=0;
            foreach(var (number,chunk) in pages)
            {
                dense&=number==row;
                Pack(number,chunk,rows.Slice(row*RowBytes,RowBytes),out ranges[row]);
                row++;
            }
            if(row!=BlockCount)throw new InvalidDataException("Unexpected workspace row count.");
            if(dense)RememberDenseRows(rows,ranges);
            return true;
        }
        if(rows.Length!=RowBytes*BlockCount || ranges.Length!=BlockCount || packed.Length!=BlockCount/GroupSize)
            throw new InvalidDataException("Unexpected workspace page table size.");
        Group?[]? updated=null;
        for(int start=0;start<BlockCount;start+=GroupSize)
        {
            int group=start/GroupSize;
            if(group<packed.Length && packed[group] is {} part)
            {
                part.Rows.CopyTo(rows[(start*RowBytes)..]);
                part.Ranges.CopyTo(ranges[start..]);
                continue;
            }
            int end=Math.Min(start+GroupSize,BlockCount);
            for(int i=start;i<end;i++)
            {
                Pack(i,pages[i],rows.Slice(i*RowBytes,RowBytes),out ranges[i]);
            }
            if(group<packed.Length)
            {
                updated??=(Group?[])packed.Clone();
                updated[group]=CopyGroup(rows,ranges,start);
            }
        }
        if(updated!=null)groups.AddOrUpdate(this,updated);
        return true;
    }
}
