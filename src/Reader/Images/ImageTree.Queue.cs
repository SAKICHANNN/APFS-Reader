namespace Apfs.Reader.Images;

internal readonly record struct DeferredRun(ulong Xid,int Start,int Count);
internal sealed class FreeQueue(ulong oid,uint flags,ushort limit,DeferredRun[] records)
{
    internal ulong Oid=>oid;
    internal uint Flags=>flags;
    internal ushort Limit=>limit;
    readonly DeferredRun[] ordered=records.ToArray();
    readonly DeferredRun[] physical=records.OrderBy(r=>r.Start).ToArray();
    internal DeferredRun[] Runs=>ordered.ToArray();

    // One interval per queue record instead of a generation per disk page.
    internal ulong Released(int page)
    {
        int lo=0,hi=physical.Length;
        while(lo<hi)
        {
            int i=lo+(hi-lo)/2;
            var run=physical[i];
            if(page<run.Start)hi=i;
            else if(page-run.Start>=run.Count)lo=i+1;
            else return run.Xid;
        }
        return 0;
    }
}

// Apple File System Reference, pp. 123 and 130. Free-queue keys sort by
// transaction, then physical address. A missing value reserves one block.
// Only a fixed-width root without children is supported here.
internal sealed partial class ImageTree
{
    const int QueueSlots=144,QueueBase=Header+4*QueueSlots,QueueEnd=Size-Footer;

    static int CheckRuns(ReadOnlySpan<DeferredRun> runs,ulong xid,int first,int end)
    {
        Need(first>0 && end>first && xid>0 && runs.Length<=QueueSlots,"queue domain");
        DeferredRun last=default;
        foreach(var run in runs)
        {
            Need(run.Xid>0 && run.Xid<=xid && (run.Xid>last.Xid ||
                run.Xid==last.Xid && run.Start>last.Start),"queue order or generation");
            Need(run.Start>=first && run.Start<end && run.Count>0 && run.Count<=end-run.Start,"queue extent");
            last=run;
        }
        var sorted=runs.ToArray();
        Array.Sort(sorted,static (a,b)=>a.Start.CompareTo(b.Start));
        int high=first,total=0;
        foreach(var run in sorted)
        {
            Need(run.Start>=high,"block deferred more than once");
            high=run.Start+run.Count;
            total+=run.Count;
        }
        return total;
    }

    internal static FreeQueue DecodeQueue(ReadOnlySpan<byte> b,ReadOnlySpan<byte> descriptor,
        ulong oid,ulong xid,int first,int end)
    {
        Need(b.Length==Size && descriptor.Length==40 && oid>=1024 && U64(b,0)==Checksum(b) &&
            U64(b,8)==oid && U64(b,16)==xid && U32(b,24)==0x80000002 && U32(b,28)==9,
            "queue identity or checksum");
        uint count=U32(b,36),flags=U32(b,QueueEnd);
        int free=QueueBase+U16(b,44),values=free+U16(b,46);
        Need(U16(b,32)==7 && U16(b,34)==0 && count<=QueueSlots && U16(b,40)==0 &&
            U16(b,42)==4*QueueSlots && values<=QueueEnd,"queue geometry");
        Need(flags is 12 or 14 && U32(b,4060)==Size && U32(b,4064)==16 && U32(b,4068)==8 &&
            U32(b,4072)==16 && U32(b,4076)==8 && U64(b,4080)==count && U64(b,4088)==1,
            "queue tree shape");
        Span<byte> occupied=stackalloc byte[Size];
        occupied.Clear();
        var runs=new DeferredRun[count];
        for(int i=0;i<runs.Length;i++)
        {
            int key=QueueBase+U16(b,Header+4*i),offset=U16(b,Header+4*i+2);
            Need(key+16<=free && (key&7)==0,"queue key location");
            Mark(occupied,key,16);
            ulong start=U64(b,key+8),length=1;
            if(offset!=Invalid)
            {
                int value=QueueEnd-offset;
                Need(value>=values && value+8<=QueueEnd && (value&7)==0,"queue value location");
                Mark(occupied,value,8);
                length=U64(b,value);
            }
            Need(start<=int.MaxValue && length<=int.MaxValue,"queue address width");
            runs[i]=new(U64(b,key),(int)start,(int)length);
        }
        CheckFree(b,occupied,QueueBase,free,true);
        CheckFree(b,occupied,values,QueueEnd,false);
        int total=CheckRuns(runs,xid,first,end);
        ushort limit=U16(descriptor,24);
        Need(U64(descriptor,0)==(ulong)total && U64(descriptor,8)==oid &&
            U64(descriptor,16)==(count==0?0:runs[0].Xid) && limit>0 &&
            !descriptor[26..].ContainsAnyExcept((byte)0),"queue descriptor");
        return new(oid,flags,limit,runs);
    }

    // Rebuild into private buffers. Never partly update a caller's
    // descriptor when a fragmented set does not fit in the root.
    internal static (byte[] Root,byte[] Descriptor) EncodeQueue(FreeQueue format,
        ReadOnlySpan<DeferredRun> runs,ulong xid,int first,int end)
    {
        int total=CheckRuns(runs,xid,first,end);
        var b=new byte[Size];
        var descriptor=new byte[40];
        Put64(b,8,format.Oid);
        Put64(b,16,xid);
        Put32(b,24,0x80000002);Put32(b,28,9);
        Put16(b,32,7);Put32(b,36,(uint)runs.Length);
        Put16(b,42,QueueSlots*4);Put16(b,44,runs.Length*16);
        Put16(b,48,Invalid);Put16(b,52,Invalid);
        int free=QueueBase+runs.Length*16,cursor=QueueEnd;
        for(int i=0;i<runs.Length;i++)
        {
            var run=runs[i];
            Put16(b,Header+i*4,i*16);
            Put64(b,QueueBase+i*16,run.Xid);
            Put64(b,QueueBase+i*16+8,(ulong)run.Start);
            if(run.Count==1)Put16(b,Header+i*4+2,Invalid);
            else
            {
                cursor-=8;
                Need(cursor>=free,"queue needs more than one page");
                Put16(b,Header+i*4+2,QueueEnd-cursor);
                Put64(b,cursor,(ulong)run.Count);
            }
        }
        Put16(b,46,cursor-free);
        Put32(b,QueueEnd,format.Flags);Put32(b,4060,Size);
        Put32(b,4064,16);Put32(b,4068,8);Put32(b,4072,16);Put32(b,4076,8);
        Put64(b,4080,(ulong)runs.Length);Put64(b,4088,1);
        Put64(b,0,Checksum(b));
        Put64(descriptor,0,(ulong)total);Put64(descriptor,8,format.Oid);
        Put64(descriptor,16,runs.IsEmpty?0:runs[0].Xid);Put16(descriptor,24,format.Limit);
        var actual=DecodeQueue(b,descriptor,format.Oid,xid,first,end);
        Need(runs.SequenceEqual(actual.Runs),"queue readback");
        return (b,descriptor);
    }
}
