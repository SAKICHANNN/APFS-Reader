using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class TestResource:Content
    {
        internal override string Description=>"Synthetic fork";
        internal override void Read(ISource source,long offset,Span<byte> data)=>source.Read(offset,data);
    }
    static void ResourceBlocks()
    {
        const int n=39,unit=65536,head=256,skipped=127;
        var rng=new Random(8183);
        var expected=new byte[n*unit-1137];
        rng.NextBytes(expected);
        foreach(bool old in new[]{true,false})
        {
            int table=old?head+8:0;
            int first=old?table+n*8:(n+1)*4;
            int gapStart=first+5*(unit+1),gap=old?skipped:0;
            int total=first+n+expected.Length+gap;
            byte[] data=new byte[total];
            void Big(int at,int value)=>WriteInt32BigEndian(data.AsSpan(at),value);
            void Little(int at,int value)=>WriteInt32LittleEndian(data.AsSpan(at),value);
            if(old)
            {
                Big(0,head);Big(4,total);Big(8,total-head);Big(12,0);
                Big(head,total-head-4);Little(head+4,n);
                data.AsSpan(gapStart,gap).Fill(0x23);
            }
            int pos=first;
            for(int i=0;i<n;i++)
            {
                if(i==5)pos+=gap;
                int size=Math.Min(unit,expected.Length-i*unit);
                data[pos]=(byte)(old?0xff:0xcc);
                expected.AsSpan(i*unit,size).CopyTo(data.AsSpan(pos+1,size));
                if(old){Little(table+i*8,pos-head-4);Little(table+i*8+4,size+1);}
                else Little(i*4,pos);
                pos+=size+1;
            }
            if(!old)Little(n*4,pos);
            var c=new Compression(old?4:10,new TestResource(),data.Length,expected.Length);
            var src=new BufferSource(data);
            src.ReadTrace=(p,len)=>{
                if(old && p<gapStart+gap && p+len>gapStart)
                    throw new Exception("Read crossed an unrelated gap");
            };
            var actual=new byte[expected.Length];
            c.Read(src,0,actual);
            Require(expected.AsSpan().SequenceEqual(actual) && src.Largest<=1048576 && src.Reads<=12,"read coalescing, no gap access");
            Console.WriteLine($"PASS  {n} chunks, legacy={old}, {src.Reads} source requests, largest {src.Largest}");
            foreach(int start in new[]{1,unit-3,unit,4*unit+50,15*unit,16*unit-1,17*unit-20,32*unit,expected.Length-33})
            {
                var got=actual.AsSpan(start);
                got.Clear();
                c.Read(src,start,got);
                Require(got.SequenceEqual(expected.AsSpan(start)),"multi-window offset "+start);
            }
            src.ReadTrace=null;
            void Bad(int at,int value,bool big=false,int member=0)
            {
                byte[] before=data.AsSpan(at,4).ToArray();
                if(big)Big(at,value);else Little(at,value);
                Reject<InvalidDataException>(()=>c.Read(src,member*unit,actual.AsSpan(0,1)),"map boundary "+at);
                before.CopyTo(data,at);
            }
            if(old)
            {
                Bad(0,0,true);Bad(8,total,true);Bad(12,1,true);
                Bad(head,total,true);Bad(head+4,33);
                Bad(table,0);Bad(table+4,0);Bad(table+4,unit+4097);
                Bad(table+8,first-head-4); // 2 extents with same bytes
                Bad(table+16*8,first-head-4,false,15); // immediately after a read window
                Bad(table+15*8+4,unit+2,false,16); // preceding block overlaps this one
                Bad(table+(n-1)*8+4,unit,false,n-1);
            }
            else
            {
                Bad(0,first-1);Bad(0,first+1);Bad(4,first);Bad(4,first+unit+4097);
                Bad(n*4,total+1,false,n-1);Bad(n*4,total-1,false,n-1);
                Bad(16*4,first,false,16);
            }
            Require(src.Largest<=1048576,"bound even after invalid headers");
            c.Read(src,0,actual);
            Require(expected.AsSpan().SequenceEqual(actual),"no stale reused table");
        }
    }
}
