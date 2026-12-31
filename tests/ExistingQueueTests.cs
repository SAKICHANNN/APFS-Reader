using Apfs.Reader.Images;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingQueueTests()
    {
        int start=count;
        foreach(bool fold in new[]{false,true})
        {
            var image=ExistingFixture(fold);
            var descriptor=image.AsSpan(19*4096+240,40).ToArray();
            var page=image.AsSpan(22*4096,4096).ToArray();
            static FreeQueue Read(byte[] p,byte[] d)=>ImageTree.DecodeQueue(p,d,1029,4,83,1024);
            var q=Read(page,descriptor);
            var pool=ImageTree.DecodeQueue(image.AsSpan(21*4096,4096),image.AsSpan(19*4096+200,40),1027,4,77,83);
            Require(q.Flags==14 && q.Limit==1 && q.Runs.SequenceEqual(new DeferredRun[]{
                new(2,83,2),new(3,85,3),new(3,89,4),new(3,176,3),new(3,181,3),
                new(3,186,3),new(4,199,3)}),"decode fragmented queue in logical order");
            Require(pool.Runs.SequenceEqual(new DeferredRun[]{new(3,79,2),new(4,81,2)}),"internal queue order");
            var rebuilt=ImageTree.EncodeQueue(q,q.Runs,4,83,1024);
            Require(!page.SequenceEqual(rebuilt.Root) && rebuilt.Descriptor.SequenceEqual(descriptor) &&
                Read(rebuilt.Root,descriptor).Runs.SequenceEqual(q.Runs),"compact without changing history");
            void Bad(int offset,int size,ulong value,string label)
            {
                var data=page.ToArray();
                if(size==2)WriteUInt16LittleEndian(data.AsSpan(offset),(ushort)value);
                else WriteUInt64LittleEndian(data.AsSpan(offset),value);
                FixtureChecksum(data);
                Reject<InvalidDataException>(()=>Read(data,descriptor),label);
            }
            Bad(56,2,16,"aliased keys");
            Bad(58,2,48,"value points into free fragment");
            Bad(58,2,0,"value in footer");
            Bad(632+96,2,96,"free fragment cycle");
            Bad(632+112,8,5,"future generation");
            Bad(640+112,8,83,"duplicate history block");
            Bad(632+80,8,4,"reversed generation");
            Bad(640,8,82,"cross-domain extent");
            Bad(640,8,ulong.MaxValue,"oversized address");
            Bad(4048,8,0,"empty extent");
            Bad(4048,8,ulong.MaxValue,"oversized extent");
            Bad(4088,8,2,"unexpected descendants");
            Bad(46,2,65535,"free area overrun");
            foreach(int field in new[]{0,8,16,24,26,39})
            {
                var copy=descriptor.ToArray();
                copy[field]^=1;
                Reject<InvalidDataException>(()=>Read(page,copy),"descriptor mismatch");
            }
            page[200]^=1;
            Reject<InvalidDataException>(()=>Read(page,descriptor),"damaged checksum");
            Reject<InvalidDataException>(()=>Read(page[..4095],descriptor),"short node");
        }

        var format=new FreeQueue(1029,12,4,[]);
        static DeferredRun[] Rows(int length,int width)=>Enumerable.Range(0,length)
            .Select(i=>new DeferredRun(7,85+3*i,width)).ToArray();
        void Round(DeferredRun[] rows)
        {
            var (page,desc)=ImageTree.EncodeQueue(format,rows,7,83,1024);
            Require(ImageTree.DecodeQueue(page,desc,1029,7,83,1024).Runs.SequenceEqual(rows) &&
                ReadUInt64LittleEndian(desc)==(ulong)rows.Sum(x=>x.Count),"queue round trip and block total");
            for(int i=0;i<rows.Length;i++)
                Require((ReadUInt16LittleEndian(page.AsSpan(58+4*i))==ushort.MaxValue)==(rows[i].Count==1),
                    "single-block ghost");
        }
        Round([]);
        Round([new(4,1023,1),new(5,94,2),new(5,98,1)]);
        Round(Rows(144,1));
        Round(Rows(142,2));
        Round([..Rows(140,2),new(7,505,1),new(7,506,1),new(7,507,1),new(7,508,1)]);
        void Fail(params DeferredRun[] runs)=>Reject<InvalidDataException>(
            ()=>ImageTree.EncodeQueue(format,runs,7,83,1024),"invalid or oversized queue");
        Fail(Rows(145,1));
        Fail(Rows(143,2));
        Fail(new DeferredRun(0,98,1));
        Fail(new DeferredRun(8,98,1));
        Fail(new DeferredRun(1,1023,2));
        Fail(new DeferredRun(1,82,1));
        Fail(new DeferredRun(1,101,-1));
        Fail(new(3,89,1),new(3,88,1));
        Fail(new(3,89,2),new(7,90,1));
        const int end=16_777_216;
        DeferredRun[] distant=[new(4,end-12,12),new(5,1024,32768),new(5,60000,end-60012),new(7,33792,2)];
        long baseline=GC.GetAllocatedBytesForCurrentThread();
        var large=ImageTree.EncodeQueue(format,distant,7,1024,end);
        var decoded=ImageTree.DecodeQueue(large.Root,large.Descriptor,1029,7,1024,end);
        long used=GC.GetAllocatedBytesForCurrentThread()-baseline;
        Require(used<1<<20 && decoded.Runs.SequenceEqual(distant),"bounded 64 GiB queue round trip");
        foreach(int n in new[]{-1,0,1023,1024,32767,33791,33792,33793,33794,59999,60000,end-13,end-12,end-1,end})
            Require(decoded.Released(n)==distant.SingleOrDefault(r=>r.Start<=n && r.Start+r.Count>n).Xid,
                "physical lookup at "+n);
        var external=decoded.Runs;
        external[0]=new(5,1,1);
        Require(decoded.Released(end-1)==4 && decoded.Runs[0]==distant[0],"queue owns its ordering");
        Reject<InvalidDataException>(()=>ImageTree.EncodeQueue(format,
            [new(5,70000,end-70000),new(7,1024,68977)],7,1024,end),"distant overlap across generations");
        Reject<InvalidDataException>(()=>ImageTree.EncodeQueue(format,
            [new(5,int.MaxValue-1,2)],7,1,int.MaxValue),"end overflow");
        Console.WriteLine($"PASS  {count-start} free queue checks, 64 GiB index allocated {used} bytes");
    }
}
