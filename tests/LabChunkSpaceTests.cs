using Apfs.Reader.Transactions;
using Apfs.Core;
using Apfs.Mount;
using System.Numerics;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabChunkSpaceTests(string root)
    {
        int before=count;
        foreach(int mib in new[]{192,512,1024,4096,16384,65536})
            new ChunkSpaceOracle(ChunkLayout.For(mib)).Run(mib switch {192=>161,4096=>37,_=>21});
        Console.WriteLine($"PASS  {count-before} multi-chunk allocation checks");
    }

    // Independent decoder. Only actual pages of the three selectable
    // views are available. Retired data-ring records cannot be consulted.
    sealed class ChunkSpaceOracle(ChunkLayout g)
    {
        const int B=4096,Chunk=32768;
        readonly List<ChunkFrame> frames=[];
        readonly List<int> poolSizes=[0];
        readonly Dictionary<int,SortedDictionary<int,byte[]>> views=[];
        static int Short(byte[] p,int i)=>ReadUInt16LittleEndian(p.AsSpan(i));
        static int Word(byte[] p,int i)=>ReadInt32LittleEndian(p.AsSpan(i));
        static long Long(byte[] p,int i)=>ReadInt64LittleEndian(p.AsSpan(i));
        static int Block(byte[] p,int i)=>checked((int)Long(p,i));

        byte[] Read(int block)
        {
            foreach(var pages in views.Values)
                if(pages.TryGetValue(block,out var bytes))return bytes;
            throw new Exception("unplanned access to block "+block);
        }

        internal void Run(int last)
        {
            using var blank=Fresh(g.MiB,[],(_,_,_)=>throw new Exception("unexpected body read"));
            g.ValidateBlank(blank);
            frames.Add(new(1,g.Catalog,g.First));
            var source=views[1]=[];
            foreach(int n in g.InitialPages().Where(n=>n>=g.DataStart && n<g.Catalog))
            {
                var page=source[n]=new byte[B];
                blank.Read((long)n*B,page);
            }
            ChunkSpace.Verify(g,Read,frames);
            Reject<InvalidDataException>(()=>ChunkSpace.Build(g,Read,frames),"no new frame");
            Inspect(1);
            int cross=0;
            for(int xid=2;xid<=last;xid++)
            {
                int start=g.First+(xid-2)%6*g.VolumeWidth;
                int length=(xid%7) switch
                {
                    0 or 2 or 5=>g.VolumeWidth,
                    1=>7,
                    3=>Math.Max(7,g.VolumeWidth/2),
                    4=>Math.Clamp(Chunk-start%Chunk,7,g.VolumeWidth),
                    _=>Math.Min(Chunk+11,g.VolumeWidth)
                };
                if(start/Chunk!=(start+length-1)/Chunk)cross++;
                frames.Add(new(xid,start,start+length));
                var history=frames.TakeLast(8).ToArray();
                if(xid==2 || xid==11 || xid==18)Failures(history,xid);
                var pages=ChunkSpace.Build(g,Read,history);
                Require(pages.Keys.SequenceEqual(pages.Keys.OrderBy(n=>n)) &&
                    pages.Values.Distinct(ReferenceEqualityComparer.Instance).Count()==pages.Count,
                    "sorted, detached allocation pages");
                if(xid==11)
                {
                    pages[g.Slot(xid)][0]^=1;
                    pages=ChunkSpace.Build(g,Read,history);
                }
                views.Remove(xid-3);
                Require(views.Values.All(old=>!old.Keys.Intersect(pages.Keys).Any()),"no retained live page overwritten");
                views.Add(xid,pages);
                ChunkSpace.Verify(g,Read,history);
                Inspect(xid);
                if(xid==18 && g.MiB==4096)
                    Require(g.Map(xid)==35 && g.Nx(xid)==1 && pages.Keys.All(n=>n>=36),"odd ring stays separate");
            }
            Require(cross>0 && poolSizes.Skip(1).Distinct().Count()>1,"real chunk crossing and pool size changes");
            Console.WriteLine($"SPACE  {g.MiB} MiB XID {last}, {cross} cross-chunk runs, peak IP {poolSizes.Max()}");
        }

        readonly record struct Range(int At,int Count,long Since=0);

        // The full history is retained only in the test oracle. Use the
        // actual sizes observed on earlier versions for IP retirements.
        void Inspect(int xid)
        {
            var pages=views[xid];
            int data=g.DataStart+4*((xid-1)%(g.DataCount/4));
            int slot=g.PoolMap+(xid-1)%16,pool=g.Pool+(xid-1)%3*g.PoolWidth;
            byte[] Object(int n,long id,uint type,int subtype=0)
            {
                var p=pages[n];
                Require(p.Length==B && Bytes.Valid(p) && Long(p,8)==id && Long(p,16)==xid &&
                    ReadUInt32LittleEndian(p.AsSpan(24))==type && Word(p,28)==subtype,"physical or ephemeral object");
                return p;
            }
            var reaper=Object(data,1025,0x80000011);
            Require(Long(reaper,32)==1 && Word(reaper,64)==1,"empty reaper");
            var sm=Object(data+1,1024,0x80000005);
            Require(Long(sm,48)==g.Blocks && Long(sm,56)==g.Chunks && Word(sm,64)==g.Cibs &&
                Word(sm,68)==0 && Long(sm,152)==g.PoolCount && Long(sm,168)==g.PoolMap &&
                Long(sm,176)==g.Pool && Long(sm,336)==xid && Short(sm,344)==slot-g.PoolMap,
                "manager geometry and active internal slot");
            int freeSlot=Short(sm,320);
            for(int i=1;i<=15;i++)
            {
                Require(freeSlot==(slot-g.PoolMap+i)%16 && (i<15 || Short(sm,322)==freeSlot),"slot FIFO");
                freeSlot=Short(sm,352+2*freeSlot);
            }
            Require(freeSlot==65535 && Short(sm,352+2*(slot-g.PoolMap))==65535,"terminated free slots");

            List<Range> claims=[new(0,g.Catalog),new(g.Snapshot,1)],deferred=[],ip=[];
            for(int old=Math.Max(1,xid-2);old<xid;old++)
            {
                if(old==1)
                {
                    deferred.Add(new(g.Catalog,2,2));
                    deferred.Add(new(g.Catalog+3,5,2));
                }
                else
                {
                    var f=frames[old-1];
                    deferred.Add(new(f.Start,f.End-f.Start,old+1));
                }
                ip.Add(new(g.Pool+(old-1)%3*g.PoolWidth,poolSizes[old],old+1));
            }
            claims.AddRange(deferred);
            if(xid==1)claims=[new(0,g.First)];
            else claims.Add(new(frames[^1].Start,frames[^1].End-frames[^1].Start));
            CheckQueue(Object(data+2,1028,0x80000002,9),sm,200,ip,g.PoolQueueLimit);
            CheckQueue(Object(data+3,1029,0x80000002,9),sm,240,deferred,g.MainQueueLimit);

            int free=0,usedPool=g.Cibs;
            for(int i=0;i<g.Cibs;i++)
            {
                int address=Block(sm,Word(sm,80)+8*i);
                var cib=Object(address,address,0x40000007);
                int rows=Math.Min(126,g.Chunks-126*i);
                Require(address==pool+i && Word(cib,32)==i && Word(cib,36)==rows,"CIB list and tail length");
                for(int j=0;j<rows;j++)
                {
                    int at=40+32*j,first=(126*i+j)*Chunk,n=Math.Min(Chunk,g.Blocks-first);
                    int map=Block(cib,at+24);
                    int used=Bitmap(map==0?null:pages[map],first,n,claims);
                    Require(Long(cib,at)==xid && Long(cib,at+8)==first && Word(cib,at+16)==n &&
                        Word(cib,at+20)==n-used && map==(used==0?0:pool+usedPool),"chunk and dense bitmap address");
                    if(used>0)usedPool++;
                    free+=n-used;
                }
            }
            Require(free==g.Blocks-claims.Sum(r=>r.Count) && Long(sm,72)==free &&
                pages.Count==usedPool+5 && usedPool<=g.PoolWidth,"complete write set and free counters");
            poolSizes.Add(usedPool);
            ip.Add(new(pool,usedPool));
            Bitmap(pages[slot],g.Pool,g.PoolCount,ip);
        }

        static int Bitmap(byte[]? bits,int origin,int length,List<Range> claims)
        {
            int total=0;
            foreach(var run in claims)
            {
                int start=Math.Max(origin,run.At)-origin;
                int end=Math.Min(origin+length,run.At+run.Count)-origin;
                if(start>=end)continue;
                if(bits==null)throw new Exception("missing nonempty bitmap");
                total+=end-start;
                for(int n=start;n<end;n++)
                    if((bits[n/8]&(1<<(n%8)))==0)throw new Exception("missing claim "+(origin+n));
            }
            int ones=0;
            if(bits!=null)for(int i=0;i<B;i+=8)ones+=BitOperations.PopCount(ReadUInt64LittleEndian(bits.AsSpan(i)));
            Require(total==ones && (bits==null)==(total==0),"exact bitmap coverage and zero padding");
            return total;
        }

        static void CheckQueue(byte[] root,byte[] sm,int field,List<Range> expected,int limit)
        {
            int n=expected.Count,keys=56+Short(root,42);
            Require(Short(root,32)==7 && Short(root,34)==0 && Word(root,36)==n && keys==632 &&
                Short(root,44)==16*n && Short(root,46)==4056-keys-24*n && Long(root,4080)==n &&
                Long(root,4088)==1 && Long(root,8)==Long(sm,field+8) && Short(sm,field+24)==limit &&
                Long(sm,field)==expected.Sum(r=>r.Count) && Long(sm,field+16)==(n==0?0:expected[0].Since),
                "free queue root and summary");
            for(int i=0;i<n;i++)
            {
                int key=keys+Short(root,56+4*i),value=4056-Short(root,58+4*i);
                Require(new Range(Block(root,key+8),Block(root,value),Long(root,key))==expected[i],
                    "exact deferred range and release XID");
            }
        }

        void Failures(ChunkFrame[] history,int xid)
        {
            void RejectHistory(ChunkFrame[] changed)=>Reject<InvalidDataException>(
                ()=>ChunkSpace.Build(g,_=>throw new Exception("must reject before reading"),changed),"bad history");
            RejectHistory([]);
            RejectHistory(history[1..]);
            RejectHistory([.. history,history[^1]]);
            var f=history[^1];
            foreach(var wrong in new[]{f with{Start=f.Start-1},f with{End=f.Start+6},
                f with{End=f.Start+g.VolumeWidth+1},f with{End=int.MinValue},f with{Xid=long.MaxValue}})
                RejectHistory([..history[..^1],wrong]);
            RejectHistory([history[0] with{Xid=0},..history[1..]]);
            RejectHistory([history[0] with{Start=history[0].Start+1},..history[1..]]);
            if(xid==11 && g.MiB>=4096)
            {
                // XID 4 still fits its slot, but changing it from a single
                // partial chunk to full width changes the IP length of XID 6.
                // Only the oldest selectable predecessor (XID 8) can tell.
                var wrong=history.ToArray();
                wrong[0]=wrong[0] with{End=wrong[0].Start+g.VolumeWidth};
                var visited=new HashSet<int>();
                byte[] Track(int block){visited.Add(block);return Read(block);}
                Reject<InvalidDataException>(()=>ChunkSpace.Build(g,Track,wrong),"false G-7 allocation history");
                Require(views[8].Keys.Any(visited.Contains) && views[9].Keys.All(visited.Contains) &&
                    views[10].Keys.All(visited.Contains),"detected by the oldest IP allocation proof");
            }
            Reject<InvalidDataException>(()=>ChunkSpace.Build(g,_=>new byte[B-1],history),"short source");
            Reject<IOException>(()=>ChunkSpace.Build(g,_=>throw new IOException("read"),history),"read failure preserved");

            void Corrupt(int block,int at,bool seal=true)
            {
                var corrupt=Read(block).ToArray();
                corrupt[at]^=1;
                if(seal)
                {
                    FixtureChecksum(corrupt);
                    Require(Bytes.Valid(corrupt),"resealed metadata");
                }
                byte[] Changed(int n)=>n==block?corrupt:Read(n);
                Reject<InvalidDataException>(()=>ChunkSpace.Build(g,Changed,history),"corrupt predecessor");
                Reject<InvalidDataException>(()=>ChunkSpace.Verify(g,Changed,frames.SkipLast(1).TakeLast(8).ToArray()),
                    "damaged live view");
            }
            for(int old=Math.Max(1,xid-3);old<xid;old++)
            {
                int data=g.Data(old);
                Corrupt(data,64);
                Corrupt(data+1,72);
                Corrupt(data+1,384+(g.Cibs-1)*8);
                Corrupt(data+2,old==1?36:4056-8);
                Corrupt(data+3,old==1?36:632);
                Corrupt(g.Slot(old),0,false);
                Corrupt(g.Cib(old,g.Cibs-1),60);
                Corrupt(g.Cib(old,0),64);
                Corrupt(g.Bitmap(old,0),0,false);
            }
        }
    }
}
