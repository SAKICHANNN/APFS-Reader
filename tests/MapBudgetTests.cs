using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    // Materialize one requested block at a time. All keys are revisions of one
    // virtual object, so the mapping dictionary stays small at the real limits.
    sealed class MapSource(int leaves,int revisions,int tail=0):ISource
    {
        const int Page=4096,Fanout=100,Map=12,Root=13;
        const ulong Current=10_000_000;
        int LeafCount=>leaves+tail;
        int Parents=>LeafCount<=Fanout?0:(LeafCount+Fanout-1)/Fanout;
        int Groups=>Parents<=Fanout?0:(Parents+Fanout-1)/Fanout;
        int ParentBase=>Root+1+Groups;
        int LeafBase=>ParentBase+Parents;
        internal int Nodes=>LeafBase-Root+LeafCount;
        internal int ReadNodes,OlderReads,LastLeaf=-1;
        internal bool Missing,Duplicate,InflateTotals;
        internal ScanLog Log {get;}=new();
        public long Length=>5_000_000L*Page;
        public void Dispose(){}
        internal ObjectMap Open(ulong view=Current,CancellationToken cancel=default)=>
            new(new Blocks(this,Page,Length/Page),Map,Current,Log,cancel,null,view);

        // A one-entry leaf for each additional revision beyond the boundary.
        int Before(int i)=>(int)((long)Math.Min(i,leaves)*revisions/leaves)+Math.Max(0,i-leaves);
        static void Header(Span<byte> b,long id,ulong xid,uint type)
        {
            b.Clear();
            WriteInt64LittleEndian(b[8..],id);
            WriteUInt64LittleEndian(b[16..],xid);
            WriteUInt32LittleEndian(b[24..],type);
        }

        // Two checkpoint descriptors for the OpenBest integration case. Even
        // attempting to read the preceding checkpoint's map is observable.
        void Checkpoint(int block,Span<byte> b)
        {
            bool latest=block<=2;
            ulong xid=latest?Current:Current-1;
            if(block is 1 or 3)
            {
                Header(b,block,xid,0x4000000c);
                WriteInt32LittleEndian(b[32..],1);
            }
            else
            {
                Header(b,1,xid,0x80000001);
                "NXSB"u8.CopyTo(b[32..]);
                WriteInt32LittleEndian(b[36..],Page);
                WriteInt64LittleEndian(b[40..],Length/Page);
                WriteInt64LittleEndian(b[64..],2);
                b[72]=1;
                WriteInt32LittleEndian(b[104..],4);
                WriteInt32LittleEndian(b[108..],4);
                WriteInt64LittleEndian(b[112..],1);
                WriteInt64LittleEndian(b[120..],5);
                WriteInt32LittleEndian(b[128..],latest?2:0);
                WriteInt32LittleEndian(b[136..],latest?0:2);
                WriteInt32LittleEndian(b[140..],2);
                WriteInt64LittleEndian(b[160..],latest?Map:9);
                WriteInt32LittleEndian(b[180..],1);
                WriteInt64LittleEndian(b[184..],1026);
            }
            FixtureChecksum(b);
        }
        public void Read(long offset,Span<byte> b)
        {
            int block=checked((int)(offset/Page));
            if(offset%Page!=0 || b.Length%Page!=0)throw new Exception("Unexpected partial map read");
            if(block<5)
            {
                for(int i=0;i<b.Length;i+=Page)Checkpoint(block+i/Page,b.Slice(i,Page));
                return;
            }
            if(block==9){OlderReads++;b.Clear();return;}
            if(b.Length!=Page || block<Map || block>=LeafBase+LeafCount)
                throw new Exception("Unexpected I/O outside synthetic OMAP");
            if(block==Map)
            {
                Header(b,block,Current,0x4000000b);
                WriteInt32LittleEndian(b[40..],0x40000002);
                WriteInt64LittleEndian(b[48..],Root);
                FixtureChecksum(b);
                return;
            }
            ReadNodes++;
            bool root=block==Root,leaf=block>=LeafBase;
            int level=root?(Groups>0?3:Parents>0?2:1):block<ParentBase?2:leaf?0:1;
            int first=leaf?block-LeafBase:root?0:(block-(level==2?Root+1:ParentBase))*Fanout;
            int count=leaf?Before(first+1)-Before(first):
                Math.Min(Fanout,(level==3?Groups:level==2?Parents:LeafCount)-first);
            if(leaf)
            {
                LastLeaf=first;
                if(Missing && first==1){b.Clear();return;}
            }
            Header(b,block,Current,root?0x40000002u:0x40000003u);
            WriteInt32LittleEndian(b[28..],11);
            WriteUInt16LittleEndian(b[32..],(ushort)(4|(root?1:0)|(leaf?2:0)));
            WriteUInt16LittleEndian(b[34..],(ushort)level);
            WriteInt32LittleEndian(b[36..],count);
            int toc=(count*4+7)&~7,end=Page-(root?40:0);
            WriteUInt16LittleEndian(b[42..],(ushort)toc);
            if(root)
            {
                WriteInt32LittleEndian(b[(end+4)..],Page);
                WriteInt32LittleEndian(b[(end+8)..],16);
                WriteInt32LittleEndian(b[(end+12)..],16);
                WriteInt64LittleEndian(b[(end+24)..],InflateTotals?4_000_001:revisions+tail);
                WriteInt64LittleEndian(b[(end+32)..],InflateTotals?250_001:Nodes);
            }
            for(int i=0;i<count;i++)
            {
                int slot=first+i;
                int ordinal=leaf?Before(first)+i:Before(slot*(level==3?Fanout*Fanout:level==2?Fanout:1));
                int k=56+toc+i*16,v=(i+1)*(leaf?16:8);
                WriteUInt16LittleEndian(b[(56+i*4)..],(ushort)(i*16));
                WriteUInt16LittleEndian(b[(58+i*4)..],(ushort)v);
                WriteInt64LittleEndian(b[k..],1026);
                WriteInt64LittleEndian(b[(k+8)..],2L*(ordinal+1));
                var data=b[(end-v)..];
                if(leaf)
                {
                    WriteInt32LittleEndian(data[4..],Page);
                    WriteInt64LittleEndian(data[8..],300_000+ordinal);
                }
                else
                {
                    int child=(level==3?Root+1:level==2?ParentBase:LeafBase)+slot;
                    WriteInt64LittleEndian(data,Duplicate && level==1 && slot==1?LeafBase:child);
                }
            }
            FixtureChecksum(b);
        }
    }

    public static void MapBudgetTests()
    {
        foreach(bool missing in new[]{false,true})
        {
            using var hole=new MapSource(3,6){Missing=missing,Duplicate=!missing};
            var map=hole.Open(7);
            Require(hole.Log.Count("map.page")==1 && hole.Log.Partial && hole.LastLeaf==2,
                "missing or duplicate map child remains a local gap");
            Reject<InvalidDataException>(()=>map.Lookup(1026),"unknown newer mapping must hide older revision");
            using var before=new MapSource(3,6){Missing=missing,Duplicate=!missing};
            using var after=new MapSource(3,6){Missing=missing,Duplicate=!missing};
            Require(before.Open(5).Lookup(1026).Xid==4 && after.Open(11).Lookup(1026).Xid==10,
                "known revisions before and after missing interval");
        }
        using var mismatch=new MapSource(3,6){InflateTotals=true};
        Require(mismatch.Open().Lookup(1026).Xid==12 && mismatch.Log.Count("map.count")==1,
            "declared counts alone do not exhaust work limits");
        using var cancelled=new MapSource(3,6);
        Reject<OperationCanceledException>(()=>cancelled.Open(cancel:new CancellationToken(true)),"map cancellation");
        Require(cancelled.ReadNodes==0,"cancel before root");

        // 1 root + 25 groups + 2475 parents + 247499 leaves.
        using var exact=new MapSource(247_499,4_000_000);
        var accepted=exact.Open(7_999_999);
        Require(exact.Log.IsEmpty && accepted.Pages==250_000 && accepted.Count==1 &&
            accepted.Lookup(1026) is {Xid:7_999_998,Block:4_299_998},"inclusive map limits and as-of revision");
        Console.WriteLine("PASS  250000 map nodes, 4000000 ordered revisions, one live object");

        List<string> failures=[];
        void Stop(MapSource src,string limit,int expected,bool checkpoint=false)
        {
            string? rejected=null;
            try
            {
                if(checkpoint)new Container(src).OpenBest();
                else src.Open();
            }
            catch(NotSupportedException e){rejected=e.Message;}
            catch(InvalidDataException e){failures.Add("unexpected map error "+e.Message);}
            var evidence=$"{limit} checkpoint={checkpoint} nodes={src.ReadNodes} lastLeaf={src.LastLeaf} "+
                $"map.page={src.Log.Count("map.page")} olderReads={src.OlderReads} reason={rejected}";
            Console.WriteLine(evidence);
            if(rejected==null || !rejected.Contains(limit,StringComparison.Ordinal) || !src.Log.IsEmpty ||
                src.ReadNodes!=expected || src.OlderReads!=0)failures.Add(evidence);
        }
        using var records=new MapSource(40_000,4_000_000,2);
        Stop(records,"记录",records.Nodes-1);
        using var pages=new MapSource(247_499,247_499,2);
        Stop(pages,"页",250_000);
        using var latest=new MapSource(40_000,4_000_000,2);
        Stop(latest,"记录",latest.Nodes-1,true);
        Require(failures.Count==0,"stop at actual object map budget\n"+string.Join('\n',failures));
        Console.WriteLine("PASS  map limits abort without extra reads, missing-page notices or checkpoint fallback");
    }
}
