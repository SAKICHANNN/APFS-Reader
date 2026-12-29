using static System.Buffers.Binary.BinaryPrimitives;
using Apfs.Core;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void SpaceFailures(byte[] source)
    {
        const int bs=4096;
        var check=new Random(4447);
        byte[] bits=new byte[4096];
        check.NextBytes(bits);
        for(int i=0;i<500;i++)
        {
            int start=check.Next(bits.Length*8+1),end=check.Next(start,bits.Length*8+1);
            int expected=0;
            for(int n=start;n<end;n++)if((bits[n/8]&(1<<(n%8)))!=0)expected++;
            Require(SpaceReader.Count(bits,start,end)==expected,"allocation bitmap slice count");
        }

        (BufferSource Src,Selection View,Catalog Cat) Load(byte[] copy)
        {
            var src=new BufferSource(copy);
            var view=new Container(src).OpenBest();
            var cat=view.Read(view.Volumes[0]);
            return (src,view,cat);
        }

        SpaceReview Try(int block,int pos,long value,int width=8,bool seal=true)
        {
            var copy=source.ToArray();
            var page=copy.AsSpan(bs*block,bs);
            if(width==1)page[pos]=(byte)value;
            else if(width==4)WriteUInt32LittleEndian(page[pos..],(uint)value);
            else WriteInt64LittleEndian(page[pos..],value);
            if(seal)FixtureChecksum(page);
            var (src,view,cat)=Load(copy);
            var dataReads=src.DataReads;
            var report=view.CheckSpace(cat);
            Require(dataReads==src.DataReads && !cat.Faulted,"allocation review isolated from file content");
            return report;
        }
        var off=Try(77,60,818,4);
        Require(!off.Consistent && off.Complete && off.CountMismatches==1 &&
            off.CountedFreeBytes==off.ReportedFreeBytes,"chunk count disagrees even though header agrees");
        var header=Try(19,72,820);
        Require(!header.Consistent && header.Complete && header.CountMismatches==0 &&
            header.ReportedFreeBytes==header.CountedFreeBytes+bs,"manager disagrees with all chunks");
        var flipped=Try(78,0,254,1,false);
        Require(!flipped.Consistent && flipped.Complete && flipped.FreeReservedBlocks==1 &&
            flipped.CountedFreeBytes==flipped.ReportedFreeBytes+bs,"bitmap frees container superblock");
        var swapped=source.ToArray();
        swapped[78*bs]&=254;
        swapped[78*bs+125]|=1;
        var same=Load(swapped);
        var report=same.View.CheckSpace(same.Cat);
        Require(report is {Complete:true,Consistent:false,CountMismatches:0,FreeReservedBlocks:1} &&
            report.CountedFreeBytes==report.ReportedFreeBytes,"correct totals cannot hide a released reserved block");
        foreach(var invalid in new[]{Try(77,40,1,8,false),Try(77,32,4,4),Try(77,8,89),Try(77,40,5),
            Try(77,48,32),Try(77,56,1023,4),Try(77,60,1234,4),Try(77,64,77),Try(77,64,999),
            Try(78,500,128,1,false),Try(64,0,61,1,false),Try(64,455,77,1,false),Try(19,2568,512)})
            Require(invalid is {Complete:false,Consistent:false,CountedFreeBytes:null,Failure:not null},
                "reject malformed group or bitmap "+invalid);
        foreach(var (offset,value) in new[]{(80,0),(80,2520),(80,4096),(80,2569),(332,2528),
            (328,2570),(144,10),(148,12),(160,3),(164,20),(340,8)})
        {
            var copy=source.ToArray();
            var sm=copy.AsSpan(19*bs,bs);
            WriteUInt32LittleEndian(sm[offset..],checked((uint)value));
            FixtureChecksum(sm);
            var (src,view,cat)=Load(copy);
            var before=src.Reads;
            Require(!view.Space.Plan.Supported && view.Space.FreeBytes.HasValue,"independent layout rejection "+offset);
            Reject<NotSupportedException>(()=>view.CheckSpace(cat),"untrusted plan");
            Require(src.Reads==before,"rejected plan never reads");
        }
        var normal=Load(source.ToArray());
        Reject<ArgumentException>(()=>normal.View.CheckSpace(same.Cat),"space inspection bound to selection");
        using var stop=new CancellationTokenSource();
        Reject<OperationCanceledException>(()=>normal.View.CheckSpace(normal.Cat,stop.Token,new StopReport(stop)),
            "cancel allocation review before first pool read");
        Require(!normal.Cat.Faulted && normal.View.CheckSpace(normal.Cat).Consistent,"cancel and retry space review");
        normal.Src.ChangeByteForTest(19*bs+1024);
        Reject<IOException>(()=>normal.View.CheckSpace(normal.Cat),"manager changed under same checkpoint");
        Require(normal.Cat.Faulted,"changed manager invalidates open source");
        var volatileSource=Load(source.ToArray());
        volatileSource.Src.ReadTrace=(offset,_)=>{
            if(offset==78*bs)volatileSource.Src.ChangeByteForTest(bs+32);
        };
        Reject<InvalidDataException>(()=>volatileSource.View.CheckSpace(volatileSource.Cat),"descriptor changed during bitmap read");
        Require(volatileSource.Cat.Faulted,"descriptor changed invalidates source");
        Console.WriteLine("PASS  allocation bit order, identity, malformed maps, preserved totals, cancellation and concurrent change");
    }
}
