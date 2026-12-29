using Apfs.Reader.Transactions;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Images;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabChunkVerifyTests(string output)
    {
        int before=count;
        foreach(int size in new[]{0,1,7,15,16,17,31,32,33,63,64,65,79,127,128,129,4095,4096,65535,65536,65537,524288})
        {
            var pair=new byte[2*size+2];
            Array.Fill(pair,(byte)0x85);
            for(int i=0;i<size;i++)pair[1+i]=(byte)(i*43+23);
            ChunkVerify.PrepareReadback(pair.AsSpan(1,size),pair.AsSpan(1+size,size));
            bool exact=pair[0]==0x85 && pair[^1]==0x85;
            for(int i=0;i<size;i++)exact&=pair[1+i]==(byte)(i*43+23) && pair[1+size+i]==(byte)~pair[1+i];
            Require(exact,"per-byte readback poison and exact bounds");
        }
        byte[] both=new byte[18];
        Reject<ArgumentException>(()=>ChunkVerify.PrepareReadback(both.AsSpan(0,12),both.AsSpan(6,12)),"overlap");
        Reject<ArgumentException>(()=>ChunkVerify.PrepareReadback(both.AsSpan(0,8),both.AsSpan(8,10)),"different lengths");
        using(var small=new ReadbackFixture(ChunkLayout.For(192)))small.History();
        foreach(int mib in new[]{512,1024,4096,16384,65536})
        {
            using var sparse=new ReadbackFixture(ChunkLayout.For(mib));
            sparse.Sample();
        }
        Console.WriteLine($"PASS  {count-before} independent APFS readback checks");
    }

    sealed class ReadbackFixture(ChunkLayout g):IDisposable
    {
        static readonly Guid ContainerId=new("25aac2ca-b9f2-48b9-83a0-a046a249193a");
        static readonly Guid VolumeId=new("2e0d7519-fb2d-42d7-9f82-ee191a600a3f");
        const string Label="影集 · sample";
        const int B=4096;
        const ulong T=FreshTime+37;
        ChunkPageView image=ChunkPageView.Blank(g.MiB,ContainerId,VolumeId,Label,T);
        readonly List<ChunkFrame> frames=[new(1,g.Catalog,g.First)];
        readonly List<ChunkCatalog> revisions=[];
        ulong nextOid=1030;
        long readBytes;

        public void Dispose()=>image.Dispose();
        static ulong Get(byte[] p,int at)=>ReadUInt64LittleEndian(p.AsSpan(at));
        static void Put(byte[] p,int at,ulong value)=>WriteUInt64LittleEndian(p.AsSpan(at),value);
        static byte[] Page(ISource source,int block)
        {
            var bytes=new byte[B];
            source.Read((long)block*B,bytes);
            return bytes;
        }
        static int Pattern(int version,long at,Span<byte> dest)
        {
            for(int i=0;i<dest.Length;i++)dest[i]=(byte)(((at+i)*13+version)%251);
            return dest.Length;
        }
        static ChunkItem[] Rows(int xid,long length,ChunkPageRead reader)
        {
            ulong time=T+(ulong)xid*100;
            return [new(30,2,xid==2?"work":"archive",0,null,T+1,time+1,time+2,time+3),
                new(17,30,xid<4?"报告.bin":"current.bin",length,reader,T+9,time+4,time+5,time+6),
                new(1UL<<33,2,"empty",0,(_,_)=>throw new Exception("empty provider called"),T+7,T+8,T+9,T+10)];
        }

        // Small independent assembly fixture: the providers used for the
        // view and its expected catalog are distinct. No whole-image arrays.
        void Append(long length)
        {
            int xid=frames.Count+1;
            var items=Rows(xid,length,(at,dest)=>Pattern(xid,at,dest));
            Commit(items,[new(g.VolumeStart(xid),length,(at,dest)=>
            {
                readBytes+=dest.Length;
                if(length>int.MaxValue && readBytes>65536)throw new Exception("unbounded probe");
                return Pattern(xid,at,dest);
            })]);
        }

        void Commit(ChunkItem[] items,ChunkPageExtent[] bodies)
        {
            int xid=frames.Count+1;
            var state=ChunkCatalog.Build(g,xid,T,T+(ulong)xid*1000,revisions.LastOrDefault(),items);
            var c=state.Catalog;
            var main=new Dictionary<int,byte[]>();
            int cursor=g.VolumeStart(xid)+(int)c.DataBlocks;
            int Tree(ImageTreeKind kind,IEnumerable<ImageTreeRecord> rows,out ulong[] ids)
            {
                int root=cursor;
                var tree=ImageTree.Plan(kind,rows);
                ids=new ulong[tree.PageCount];
                for(int i=0;i<ids.Length;i++)
                    ids[i]=kind==ImageTreeKind.Catalog?(i==0?1027UL:nextOid++):(ulong)(root+i);
                var pages=tree.Encode((ulong)xid,ids);
                foreach(ulong id in ids)main.Add(cursor++,pages[id]);
                return root;
            }
            ImageTreeRecord Row(ulong id,int target)
            {
                var key=new byte[16];
                var value=new byte[16];
                Put(key,0,id);Put(key,8,(ulong)xid);
                WriteInt32LittleEndian(value.AsSpan(4),B);
                Put(value,8,(ulong)target);
                return new(key,value);
            }
            int Map(int old,IEnumerable<ImageTreeRecord> rows)
            {
                int root=Tree(ImageTreeKind.ObjectMap,rows,out _);
                var page=Page(image,old);
                Put(page,8,(ulong)cursor);Put(page,16,(ulong)xid);Put(page,48,(ulong)root);
                FixtureChecksum(page);
                main.Add(cursor++,page);
                return cursor-1;
            }
            int catalog=Tree(ImageTreeKind.Catalog,c.Records,out var ids);
            int refs=Tree(ImageTreeKind.ExtentRef,c.Extents,out _);
            int map=Map(g.VolumeMap,ids.Select((id,i)=>Row(id,catalog+i)));
            int header=cursor++;
            var v=Page(image,frames[^1].End-3);
            ulong added=(ulong)(header-g.VolumeStart(xid));
            Put(v,16,(ulong)xid);Put(v,64,state.Modified+2);
            Put(v,128,(ulong)map);Put(v,144,(ulong)refs);
            Put(v,176,state.NextObjectId);Put(v,184,c.Files);Put(v,192,c.Directories);
            Put(v,224,Get(v,224)+added);Put(v,232,Get(v,232)+Get(v,88)-1);
            Put(v,88,added+1);Put(v,256,state.Modified);
            Put(v,352,state.Modified+1);Put(v,360,(ulong)xid);
            FixtureChecksum(v);
            main.Add(header,v);
            Map(g.ContainerMap,[Row(1026,header)]);
            frames.Add(new(xid,g.VolumeStart(xid),cursor));
            revisions.Add(state);
            var history=frames.TakeLast(8).ToArray();
            byte[] Read(int n)=>main.TryGetValue(n,out var p)?p:Page(image,n);
            var space=ChunkSpace.Build(g,Read,history);
            var ring=ChunkRing.Build(g,Read,history,nextOid);
            foreach(var batch in new[]{ring.Retired,space,ring.Map,ring.Checkpoint,ring.Clean})
                foreach(var pair in batch)main.Add(pair.Key,pair.Value);
            var view=image.Overlay(main,bodies);
            image.Dispose();
            image=view;
        }

        ChunkVerification Readback(ChunkReadMode mode,ISource? source=null,ChunkCatalog[]? expected=null,
            CancellationToken cancel=default)=>ChunkVerify.Verify(g,source??image,ContainerId,VolumeId,Label,T,
                expected??revisions.TakeLast(3).ToArray(),mode,cancel);

        internal void History()
        {
            const ChunkReadMode full=ChunkReadMode.Full,sample=ChunkReadMode.Sample;
            Require(Readback(full)==new ChunkVerification(1,1,0,0,0,0,full),"trusted blank");
            for(int xid=2;xid<=6;xid++)
            {
                Append(131072+xid);
                var all=Readback(full);
                long total=revisions.TakeLast(3).Sum(r=>r.Extents.Single().Length);
                int versions=Math.Min(xid-1,3);
                Require(all==new ChunkVerification(xid,Math.Min(3,xid),versions*2,versions,total,total,full),
                    "exact visible window, files, directories and byte coverage");
                Require(Readback(sample)==all with{ComparedBytes=versions*3L*B,Mode=sample},"sample coverage only");
                if(xid==2)Refusals();
                if(xid==3)
                {
                    using var old=Flip(g.Volume,304,true);
                    Reject<InvalidDataException>(()=>Readback(full,old),"initial volume still verified at XID 3");
                }
            }
            var expected=revisions.TakeLast(3).ToArray();
            Reject<InvalidDataException>(()=>Readback(full,expected:expected[1..]),"missing retained version");
            Reject<InvalidDataException>(()=>Readback(full,expected:expected.Reverse().ToArray()),"reordered history");
            var prior=expected[0].Extents.Single();
            using var corrupt=Flip(prior.Block+3,17);
            var limited=Readback(sample,corrupt);
            Require(limited.Mode==sample && limited.ComparedBytes<limited.TotalBytes,"explicit out-of-sample gap");
            Reject<InvalidDataException>(()=>Readback(full,corrupt),"unsampled byte in historical file");
            using var tail=Flip(prior.Block+32,33);
            Reject<InvalidDataException>(()=>Readback(sample,tail),"nonzero post-EOF padding");
            using var head=Flip(prior.Block,0);
            Reject<InvalidDataException>(()=>Readback(sample,head),"sampled historical byte");
            Require(Readback(full).LatestXid==6,"refused overlays did not mutate source");
            ManyFiles();
        }

        void ManyFiles()
        {
            const int many=640;
            var entries=new ChunkItem[many];
            var bodies=new ChunkPageExtent[many];
            ulong first=revisions[^1].NextObjectId;
            for(int i=0;i<many;i++)
            {
                int seed=i;
                entries[i]=new(first+(ulong)i,2,$"{i:D4}-"+new string('测',110),i+1,
                    (at,dest)=>Pattern(seed,at,dest),T,T,T,T);
                bodies[i]=new(g.VolumeStart(7)+i,i+1,(at,dest)=>Pattern(seed,at,dest));
            }
            Array.Reverse(entries);
            Commit(entries,bodies);
            var state=revisions[^1];
            int pages=ImageTree.Plan(ImageTreeKind.Catalog,state.Catalog.Records).PageCount;
            Require(pages>128 && ImageTree.Plan(ImageTreeKind.ExtentRef,state.Catalog.Extents).PageCount>1,
                "multilevel object map and extent references");
            Commit([],[]);
            Commit([],[]);
            var all=Readback(ChunkReadMode.Full);
            Require(all==new ChunkVerification(9,3,many,0,many*(many+1)/2,many*(many+1)/2,ChunkReadMode.Full),
                "multi-level trees, reused slots, all deleted");
            Require(Readback(ChunkReadMode.Sample)==all with{Mode=ChunkReadMode.Sample},
                "small files compared completely without changing requested mode");
            ulong id=state.NextObjectId;
            Commit([new(id,2,"again",1,(at,dest)=>Pattern(10,at,dest),T,T,T,T)],
                [new(g.VolumeStart(10),1,(at,dest)=>Pattern(10,at,dest))]);
            Require(Readback(ChunkReadMode.Full)==new ChunkVerification(10,3,1,0,1,1,ChunkReadMode.Full),
                "rebuild after all deleted");
        }

        ChunkPageView Flip(int block,int at,bool seal=false)
        {
            var page=Page(image,block);
            page[at]^=1;
            if(seal)FixtureChecksum(page);
            return image.Overlay(new Dictionary<int,byte[]>{{block,page}});
        }

        void Refusals()
        {
            const ChunkReadMode full=ChunkReadMode.Full;
            var state=revisions.Single();
            void Identity(Guid container,Guid volume,string label)=>
                Reject<InvalidDataException>(()=>ChunkVerify.Verify(g,image,container,volume,label,T,[state],full),
                    "foreign identity");
            var foreign=new Guid("edce9242-2db1-4997-be89-eb4b24a86f7a");
            Identity(foreign,VolumeId,Label);
            Identity(ContainerId,foreign,Label);
            Identity(ContainerId,VolumeId,Label+"x");
            Reject<InvalidDataException>(()=>ChunkVerify.Verify(g,image,ContainerId,VolumeId,Label,T+1,[state],full),
                "wrong creation time");
            Reject<InvalidDataException>(()=>Readback((ChunkReadMode)77),"unknown verification mode");
            Reject<InvalidDataException>(()=>Readback(full,expected:[]),"newer source than expected");
            Reject<OperationCanceledException>(()=>Readback(full,cancel:new CancellationToken(true)),"cancel before open");

            var rows=Rows(2,state.Extents.Single().Length,(at,dest)=>Pattern(2,at,dest));
            ChunkCatalog Alter(ChunkItem file)=>
                ChunkCatalog.Build(g,2,T,state.Modified,null,[rows[0],file,rows[2]]);
            var original=rows[1];
            foreach(var file in new[]{original with{Created=T+20},original with{Modified=T+20},
                original with{Changed=T+20},original with{Accessed=T+20},original with{Name="other"},
                original with{Parent=2},original with{Id=18},original with{Length=original.Length+1},
                original with{Read=(_,dest)=>dest.Length-1}})
            {
                var wrong=Alter(file);
                Reject<InvalidDataException>(()=>Readback(full,expected:[wrong]),"catalog does not match");
            }
            var zeros=ChunkCatalog.Build(g,2,T,state.Modified,null,
                [rows[0],original with{Read=(_,dest)=>dest.Length},rows[2]]);
            using var zeroSource=image.Overlay(new Dictionary<int,byte[]>(),
                [ChunkPageExtent.Zero(state.Extents[0].Block,original.Length)]);
            Reject<InvalidDataException>(()=>Readback(full,zeroSource,[zeros]),"unfilled expected bytes");
            var moved=Alter(original);
            moved.Catalog.DataStarts[17]++;
            Reject<InvalidDataException>(()=>Readback(full,expected:[moved]),"wrong trusted allocation");
            using var stop=new CancellationTokenSource();
            var interrupted=Alter(original with{Read=(at,dest)=>{stop.Cancel();return Pattern(2,at,dest);}});
            Reject<OperationCanceledException>(()=>Readback(full,expected:[interrupted],cancel:stop.Token),
                "cancel during body comparison");
            var fault=Alter(original with{Read=(_,_)=>throw new IOException("expected provider failure")});
            Reject<IOException>(()=>Readback(full,expected:[fault]),"provider fault");

            void Damaged(int block,int at,string what,bool seal=true)
            {
                using var bad=Flip(block,at,seal);
                Reject<InvalidDataException>(()=>Readback(full,bad),what);
            }
            int header=frames[^1].End-3;
            byte[] counters=Page(image,header);
            Put(counters,224,Get(counters,224)+1);
            Put(counters,232,Get(counters,232)+1);
            FixtureChecksum(counters);
            using var drift=image.Overlay(new Dictionary<int,byte[]>{{header,counters}});
            Reject<InvalidDataException>(()=>Readback(full,drift),"counter drift preserving net allocation");
            Damaged(g.Nx(1),16,"missing blank history");
            Damaged(header,56,"wrong case policy");
            Damaged(frames[^1].End-3,176,"wrong next inode");
            Damaged(g.Bitmap(2,0),0,"reserved page reported free",false);
            Damaged(0,984,"incomplete block zero");
            Damaged(g.Volume,304,"wrong historical creation time");
        }

        internal void Sample()
        {
            long length=g.MiB switch
            {
                16384=>(1L<<31)+65539,
                65536=>(1L<<32)+65539,
                _=>3L*B+7
            };
            Append(length);
            var receipt=Readback(ChunkReadMode.Sample);
            Require(receipt is {LatestXid:2,Checkpoints:2,Files:2,Directories:1,
                ComparedBytes:12288,Mode:ChunkReadMode.Sample} && receipt.TotalBytes==length && readBytes==3*B,
                "bounded 64-bit source reads");
            long center=(length-B)/2;
            using var mid=Flip(g.VolumeStart(2)+(int)(center/B),(int)(center%B));
            Reject<InvalidDataException>(()=>Readback(ChunkReadMode.Sample,mid),"sampled middle window");
            Console.WriteLine($"SAMPLE  {g.MiB} MiB {receipt.ComparedBytes}/{receipt.TotalBytes} bytes");
        }
    }
}
