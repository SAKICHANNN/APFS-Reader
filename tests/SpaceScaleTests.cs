using System.Diagnostics;
using static System.Buffers.Binary.BinaryPrimitives;
using Apfs.Core;
namespace Apfs.Tests;

internal static partial class Suite
{
    // A virtual source. All reads outside its declared pages fail.
    // Existing small-volume metadata is reused in RAM. No sparse disk file,
    // WinFsp mount, device handle, or administrator privileges are involved.
    sealed partial class TallSpace:ISource
    {
        const int Unit=Bs*8,Per=(Bs-40)/32,Addresses=(Bs-40)/8;
        readonly Dictionary<long,byte[]> pages=[];
        readonly byte[] prefix;
        readonly bool dense;
        public long Length {get;}
        public long Base {get;}
        public int Chunks {get;}
        public int Groups {get;}
        public int Tables {get;}
        public long MapBase=>Base+Groups+Tables;
        public int Calls,Largest;
        internal byte[] FirstTable=>pages[Base+Tables-1];

        // Relocate a real demo leaf into a chunk with no bitmap. The page
        // remains readable there, while its chunk claims to be entirely free.
        internal void MoveDemoLeaf(long block)
        {
            var map=prefix.AsSpan(24*Bs,Bs);
            for(int i=0;i<ReadUInt32LittleEndian(map[36..]);i++)
            {
                int pos=Bs-40-ReadUInt16LittleEndian(map[(58+4*i)..])+8;
                if(ReadInt64LittleEndian(map[pos..])!=29)continue;
                WriteInt64LittleEndian(map[pos..],block);
                FixtureChecksum(map);
                pages.Add(block,prefix.AsSpan(29*Bs,Bs).ToArray());
                return;
            }
            throw new InvalidDataException("Expected demo leaf 29");
        }

        // The synthetic demo has no space manager. Give it a checkpoint
        // mapping and use the same large allocation tables as the dense test.
        void DemoManager(Span<byte> sm)
        {
            var cp=prefix.AsSpan(Bs,Bs);
            WriteInt32LittleEndian(cp[36..],1);
            WriteUInt32LittleEndian(cp[40..],0x80000005);
            WriteInt32LittleEndian(cp[48..],Bs);
            WriteInt64LittleEndian(cp[64..],247);
            WriteInt64LittleEndian(cp[72..],9);
            FixtureChecksum(cp);
            sm.Clear();
            WriteInt64LittleEndian(sm[8..],247);
            WriteInt64LittleEndian(sm[16..],20);
            WriteUInt32LittleEndian(sm[24..],0x80000005);
            WriteInt32LittleEndian(sm[32..],Bs);
            WriteInt32LittleEndian(sm[36..],Unit);
            WriteInt32LittleEndian(sm[40..],Per);
            WriteInt32LittleEndian(sm[44..],Addresses);
            WriteInt32LittleEndian(sm[148..],16);
            WriteInt32LittleEndian(sm[324..],2520);
        }

        internal TallSpace(byte[] original,long bytes,int? demoFree=null)
        {
            Length=bytes;
            dense=!demoFree.HasValue;
            prefix=original.ToArray();
            long blocks=Length/Bs;
            Chunks=(int)(1+(blocks-1)/Unit);
            Groups=1+(Chunks-1)/Per;
            Tables=1+(Groups-1)/Addresses;
            int pool=3*(Chunks+Groups+Tables);
            int maps=1+(pool-1)/Unit;
            Base=blocks-pool;
            long ring=Base-maps*16;
            Require(Base>int.MaxValue && Tables>=2,"large-space test layout");
            for(int i=0;i<=8;i++)
            {
                var page=prefix.AsSpan(Bs*i,Bs);
                if(!page.Slice(32,4).SequenceEqual("NXSB"u8))continue;
                WriteInt64LittleEndian(page[40..],blocks);
                if(demoFree.HasValue)WriteInt64LittleEndian(page[152..],247);
                FixtureChecksum(page);
            }
            var sm=prefix.AsSpan(Bs*(demoFree.HasValue?9:19),Bs);
            if(demoFree.HasValue)DemoManager(sm);
            int offsets=2520+8*maps,next=(offsets+maps*2+7)&~7,top=next+32*maps;
            sm[2520..].Clear();
            WriteInt64LittleEndian(sm[48..],blocks);
            WriteInt64LittleEndian(sm[56..],Chunks);
            WriteUInt32LittleEndian(sm[64..],(uint)Groups);
            WriteUInt32LittleEndian(sm[68..],(uint)Tables);
            WriteInt64LittleEndian(sm[72..],demoFree.HasValue?(ring/Unit-1)*Unit+1:Unit+4096);
            WriteInt32LittleEndian(sm[80..],top);
            WriteInt64LittleEndian(sm[152..],pool);
            WriteInt32LittleEndian(sm[160..],maps);
            WriteInt32LittleEndian(sm[164..],maps*16);
            WriteInt64LittleEndian(sm[168..],ring);
            WriteInt64LittleEndian(sm[176..],Base);
            WriteInt32LittleEndian(sm[328..],offsets);
            WriteInt32LittleEndian(sm[332..],next);
            for(int i=0;i<maps;i++)
            {
                WriteInt64LittleEndian(sm[(2520+8*i)..],4);
                WriteUInt16LittleEndian(sm[(offsets+2*i)..],(ushort)(2*i+1));
                var data=pages[ring+2*i+1]=new byte[Bs];
                Fill(data,Math.Min(Unit,pool-Unit*i));
            }
            static void Fill(byte[] b,int size)
            {
                b.AsSpan(0,size/8).Fill(255);
                if(size%8>0)b[size/8]=(byte)((1<<(size%8))-1);
            }
            byte[] Page(long addr,int type,int id,int length)
            {
                var page=pages[addr]=new byte[Bs];
                WriteInt64LittleEndian(page.AsSpan(8),addr);
                WriteInt64LittleEndian(page.AsSpan(16),4);
                WriteInt32LittleEndian(page.AsSpan(24),type);
                WriteInt32LittleEndian(page.AsSpan(32),id);
                WriteInt32LittleEndian(page.AsSpan(36),length);
                return page;
            }
            long Group(int id)=>MapBase-id-1;
            for(int i=0;i<Tables;i++)
            {
                int count=Math.Min(Addresses,Groups-Addresses*i);
                long addr=Base+Tables-1-i;
                WriteInt64LittleEndian(sm[(top+8*i)..],addr);
                var page=Page(addr,0x40000006,i,count);
                for(int j=0;j<count;j++)WriteInt64LittleEndian(page.AsSpan(40+8*j),Group(Addresses*i+j));
                FixtureChecksum(page);
            }
            FixtureChecksum(sm);
            for(int i=0;i<Groups;i++)
            {
                int count=Math.Min(Per,Chunks-Per*i);
                var page=Page(Group(i),0x40000007,i,count);
                for(int j=0;j<count;j++)
                {
                    int index=i*Per+j;
                    long first=(long)Unit*index;
                    int width=(int)Math.Min(Unit,blocks-first);
                    var entry=page.AsSpan(40+32*j,32);
                    WriteInt64LittleEndian(entry,4);
                    WriteInt64LittleEndian(entry[8..],first);
                    WriteInt32LittleEndian(entry[16..],width);
                    if(demoFree is int marked)
                    {
                        // All complete chunks between the prefix and the pool
                        // are free. Move one free bit in the first bitmap only.
                        bool empty=index>0 && first+width<=ring;
                        WriteInt32LittleEndian(entry[20..],index==0?1:empty?width:0);
                        if(empty)continue;
                        WriteInt64LittleEndian(entry[24..],MapBase+index);
                        var bits=pages[MapBase+index]=new byte[Bs];
                        Fill(bits,width);
                        if(index==0)bits[marked/8]&=(byte)~(1<<(marked%8));
                        continue;
                    }
                    WriteInt32LittleEndian(entry[20..],index==500?Unit:index==777?4096:0);
                    if(index==500)continue;
                    long address=MapBase+index;
                    WriteInt64LittleEndian(entry[24..],address);
                    if(width<Unit || index==777)
                        Fill(pages[address]=new byte[Bs],index==777?Unit-4096:width);
                }
                FixtureChecksum(page);
            }
        }
        public void Read(long offset,Span<byte> dst)
        {
            Bounds.Require(Length,offset,dst.Length);
            Calls++;Largest=Math.Max(Largest,dst.Length);
            if(!dense)
            {
                if(offset==9L*Bs || offset>=Ring*Bs)AllocationBytes+=dst.Length;
                if(offset>=MapBase*Bs && offset<(MapBase+Chunks)*Bs)BitmapBytes+=dst.Length;
                if(payload!=0 && offset>=payload-Bs && offset+dst.Length<=payload+2L*Bs)
                {
                    for(int i=0;i<dst.Length;i++)dst[i]=(byte)((offset+i)%247);
                    return;
                }
            }
            if(offset<prefix.Length)
            {
                prefix.AsSpan((int)offset,dst.Length).CopyTo(dst);return;
            }
            if(offset%Bs!=0 || dst.Length%Bs!=0)throw new IOException("unplanned partial metadata access");
            for(long block=offset/Bs;!dst.IsEmpty;block++,dst=dst[Bs..])
            {
                if(pages.TryGetValue(block,out var page))page.CopyTo(dst[..Bs]);
                else if(dense && block>=MapBase && block<MapBase+Chunks && block!=MapBase+500)dst[..Bs].Fill(255);
                else if(block>MapBase && block<=MapBase+allocatedThrough)dst[..Bs].Fill(fill);
                else throw new IOException("unexpected block "+block);
            }
        }
        public void Dispose(){}
    }

    static void SpaceScale(byte[] original)
    {
        using var tall=new TallSpace(original,WideBytes);
        var view=new Container(tall).OpenBest();
        var cat=view.Read(view.Volumes.Single());
        var before=tall.Calls;
        var watch=Stopwatch.StartNew();
        var report=view.CheckSpace(cat);
        int calls=tall.Calls-before;
        Console.WriteLine($"SPACE virtual {WideBytes:N0} B, {calls} requests, {watch.ElapsedMilliseconds} ms, {report}");
        Require(report.Consistent && report.AddressTables==tall.Tables && report.Groups==tall.Groups &&
            report.Chunks==tall.Chunks && report.Maps==tall.Chunks-1 && report.CountedFreeBytes==(32768+4096L)*Bs &&
            report.MetadataBytes==view.Space.Plan.MaximumBytes-Bs && calls<600 && tall.Largest==MiB,
            "batched 12 TB internal pool and address table walk");
        var table=tall.FirstTable;
        WriteInt64LittleEndian(table.AsSpan(40),tall.Base);
        FixtureChecksum(table);
        var changed=new Container(tall).OpenBest();
        var failed=changed.CheckSpace(changed.Read(changed.Volumes.Single()));
        Require(!failed.Complete && failed.Maps==0,"duplicate CAB to CIB address stopped");
        using var over=new TallSpace(original,WideBytes*2);
        var tooLarge=new Container(over).OpenBest();
        var other=tooLarge.Read(tooLarge.Volumes.Single());
        int reads=over.Calls;
        Require(!tooLarge.Space.Plan.Supported && tooLarge.Space.Plan.MaximumBytes>512L*MiB,"space metadata review cap");
        Reject<NotSupportedException>(()=>tooLarge.CheckSpace(other),"excessive allocation map size");
        Require(over.Calls==reads,"budget refusal before reading any allocation tables");
    }
}
