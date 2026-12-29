using Apfs.Reader.Transactions;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Images;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabChunkRingTests(string root)
    {
        int before=count;
        foreach(int mib in new[]{192,512,1024,4096,16384,65536})
        {
            using var image=new RingImage(ChunkLayout.For(mib));
            image.Run(mib switch {192=>81,4096=>37,_=>9});
        }
        Console.WriteLine($"PASS  {count-before} multi-chunk ring checks");
    }

    // Sparse, memory-only fixture. The normal container parser sees the
    // actual descriptor area across each individual publication boundary.
    sealed class RingImage(ChunkLayout g):ISource
    {
        const int B=4096;
        readonly FreshImage seed=Fresh(g.MiB,[],(_,_,_)=>throw new Exception("unexpected body"));
        readonly Dictionary<int,byte[]> overlay=[];
        readonly List<ChunkFrame> frames=[new(1,g.Catalog,g.First)];
        readonly List<long> sizes=[0,0];
        ulong high=1030;
        public long Length=>seed.Length;
        public void Dispose()=>seed.Dispose();
        public void Read(long at,Span<byte> dest)
        {
            Bounds.Require(Length,at,dest.Length);
            while(!dest.IsEmpty)
            {
                int index=(int)(at/B),within=(int)(at%B),take=Math.Min(B-within,dest.Length);
                if(overlay.TryGetValue(index,out var page))page.AsSpan(within,take).CopyTo(dest);
                else seed.Read(at,dest[..take]);
                at+=take;
                dest=dest[take..];
            }
        }
        byte[] Block(int n)
        {
            var p=new byte[B];
            Read((long)n*B,p);
            return p;
        }

        static void Put(byte[] p,int at,ulong v)=>WriteUInt64LittleEndian(p.AsSpan(at),v);
        static ulong Long(byte[] p,int at)=>ReadUInt64LittleEndian(p.AsSpan(at));
        static int Word(byte[] p,int at)=>ReadInt32LittleEndian(p.AsSpan(at));
        static ImageTreeRecord Row(ulong id,int xid,int address)
        {
            var key=new byte[16];
            var value=new byte[16];
            Put(key,0,id);Put(key,8,(ulong)xid);
            WriteInt32LittleEndian(value.AsSpan(4),B);
            Put(value,8,(ulong)address);
            return new(key,value);
        }

        // A fresh one-run catalog with independent trees. Use a large body
        // only on the initial allocation, and force a multilevel volume OMAP
        // exactly where the 35-page ring transitions from block 35 to 1.
        int AddMain(int xid)
        {
            int start=g.VolumeStart(xid);
            int blocks=xid==2?g.VolumeWidth-32:1+xid%3;
            long length=(long)blocks*B-13;
            sizes.Add(length);
            overlay[start]=new byte[B];
            overlay[start+blocks-1]=new byte[B];
            overlay[start][0]=(byte)xid;
            overlay[start+blocks-1][B-14]=(byte)(xid+1);
            List<FreshItem> items=[NewItem(16,2,"data",length)];
            if(g.MiB==4096 && xid==18)
                for(int i=0;i<600;i++)items.Add(NewItem((ulong)(17+i),2,new string('卷',119)+(char)(0x4e00+i),0));
            var c=FreshCatalog.Build(items,(ulong)start,seed.Created);
            int cursor=start+blocks;
            int Tree(ImageTreeKind kind,IEnumerable<ImageTreeRecord> rows,out ulong[] ids)
            {
                var tree=ImageTree.Plan(kind,rows);
                int first=cursor;
                ids=new ulong[tree.PageCount];
                for(int i=0;i<ids.Length;i++)
                    ids[i]=kind==ImageTreeKind.Catalog?(i==0?1027UL:high++):(ulong)(first+i);
                var pages=tree.Encode((ulong)xid,ids);
                foreach(ulong id in ids)overlay[cursor++]=pages[id];
                return first;
            }
            int Header(int source,int root)
            {
                var p=Block(source);
                Put(p,8,(ulong)cursor);Put(p,16,(ulong)xid);Put(p,48,(ulong)root);
                FixtureChecksum(p);
                overlay[cursor]=p;
                return cursor++;
            }

            int catalog=Tree(ImageTreeKind.Catalog,c.Records,out var ids);
            int refs=Tree(ImageTreeKind.ExtentRef,c.Extents,out _);
            int mapRoot=Tree(ImageTreeKind.ObjectMap,ids.Select((id,i)=>Row(id,xid,catalog+i)),out _);
            if(items.Count>1)Require(cursor-mapRoot>1,"multi-page volume map");
            int map=Header(g.VolumeMap,mapRoot);
            var v=Block(frames[^1].End-3);
            int volume=cursor++;
            ulong owned=(ulong)(volume-start);
            Put(v,16,(ulong)xid);
            Put(v,128,(ulong)map);Put(v,144,(ulong)refs);
            Put(v,176,Math.Max(c.NextObjectId,Long(v,176)));Put(v,184,c.Files);
            Put(v,224,Long(v,224)+owned);Put(v,232,Long(v,232)+Long(v,88)-1);
            Put(v,88,owned+1);
            FixtureChecksum(v);
            overlay[volume]=v;
            int root=Tree(ImageTreeKind.ObjectMap,[Row(1026,xid,volume)],out _);
            Header(g.ContainerMap,root);
            frames.Add(new(xid,start,cursor));
            return cursor-catalog;
        }

        internal void Run(int last)
        {
            g.ValidateBlank(seed);
            ChunkRing.Verify(g,Block,frames);
            Reject<InvalidDataException>(()=>ChunkRing.Build(g,Block,frames,high),"missing new generation");
            ulong seals=0;
            for(int xid=2;xid<=last;xid++)
            {
                int objects=AddMain(xid);
                var h=frames.TakeLast(8).ToArray();
                var space=ChunkSpace.Build(g,Block,h);
                var stages=ChunkRing.Build(g,Block,h,high);
                if(xid==2 || xid==7 || xid==18)Faults(h,xid);
                int map=1+(2*xid-2)%g.DescriptorCount,nx=1+(2*xid-1)%g.DescriptorCount;
                int data=g.DataStart+(4*xid-4)%g.DataCount;
                Require(stages.Map.Keys.Single()==map && stages.Checkpoint.Keys.Single()==nx &&
                    stages.Clean.Keys.Single()==0 && stages.Retired.Count==(xid>=4?1:0),"separate publication stages");
                if(xid>=4)
                {
                    var old=stages.Retired.Single();
                    Require(old.Key==1+(2*(xid-3)-1)%g.DescriptorCount &&
                        !old.Value.AsSpan().ContainsAnyExcept((byte)0),"retire only oldest NX");
                }
                var cp=stages.Map[map];
                Require(Long(cp,8)==(ulong)map && Long(cp,16)==(ulong)xid && Word(cp,36)==4,"CPMap identity");
                for(int i=0;i<4;i++)
                    Require(Long(cp,72+40*i)==(ulong)(data+i) && Long(cp,64+40*i)==Long(space[data+i],8),
                        "CPMap refers to the four generated space pages");
                seals+=(ulong)(objects+g.Cibs+6);
                var sb=stages.Checkpoint[nx];
                Require(Long(sb,984)==seals && Long(stages.Clean[0],984)==seals+1 &&
                    Word(sb,180)==g.MaxVolumes && Word(sb,128)==nx%g.DescriptorCount &&
                    Word(sb,132)==4*xid%g.DataCount && Long(sb,88)==high,"exact seals and ring high water");
                seals++;
                foreach(var pair in stages.Retired)overlay[pair.Key]=pair.Value;
                Views(xid-1,Math.Min(2,xid-1),false);
                foreach(var pair in space)overlay[pair.Key]=pair.Value;
                overlay[map]=cp;
                Views(xid-1,Math.Min(2,xid-1),true);
                overlay[nx]=sb;
                Views(xid,Math.Min(3,xid),false);
                Reject<InvalidDataException>(()=>ChunkRing.Verify(g,Block,h),"unclean block zero");
                overlay[0]=stages.Clean[0];
                ChunkRing.Verify(g,Block,h);
                ChunkSpace.Verify(g,Block,h);
                Views(xid,Math.Min(3,xid),true);
            }
            Console.WriteLine($"RING  {g.MiB} MiB XID {last}, {seals} seals, next OID {high}");
        }

        void Views(int latest,int count,bool full)
        {
            var box=new Container(this);
            Require(box.Latest.Xid==(ulong)latest && box.Checkpoints.Count==count &&
                box.Uuid==seed.ContainerId,"exact selectable window");
            if(!full)return;
            var probe=new byte[1];
            foreach(var cp in box.Checkpoints)
            {
                int xid=(int)cp.Xid;
                var view=box.Inspect(cp);
                var tree=view.Read(view.Volumes.Single());
                var space=view.CheckSpace(tree);
                Require(tree.Volume.Xid==cp.Xid && tree.Volume.Uuid==seed.VolumeUuid &&
                    !tree.Partial && tree.VolumeSpace.Consistent && space is {Complete:true,Consistent:true} &&
                    tree.Allocations is {Complete:true,Conflicts:0,Unchecked:0},"retained catalog and space");
                if(xid==1)Require(tree.Root.Children.Count==0,"real blank predecessor");
                else
                {
                    var file=tree.Root.Children.Single(e=>e.OriginalName=="data");
                    Require(file.Readable && file.Length==sizes[xid],"file length in each view");
                    tree.Read(file,0,probe);
                    Require(probe[0]==xid,"first payload byte");
                    tree.Read(file,file.Length-1,probe);
                    Require(probe[0]==xid+1,"last payload byte");
                }
                tree.Verify();
            }
        }

        void Faults(ChunkFrame[] h,int xid)
        {
            void Bad(int block,int offset)
            {
                var p=Block(block);
                p[offset]^=1;
                FixtureChecksum(p);
                Require(Bytes.Valid(p),"resealed candidate");
                Reject<InvalidDataException>(()=>ChunkRing.Build(g,n=>n==block?p:Block(n),h,high),
                    $"invalid {block}:{offset}");
            }
            Reject<InvalidDataException>(()=>ChunkRing.Build(g,Block,h,high+1),"wrong next virtual OID");
            Reject<InvalidDataException>(()=>ChunkRing.Build(g,Block,h[..^1].Append(
                h[^1] with{Start=h[^1].Start+1}).ToArray(),high),"unplanned slot");
            Reject<InvalidDataException>(()=>ChunkRing.Build(g,_=>new byte[B-1],h,high),"short source");
            Bad(0,984);
            Bad(0,72);
            Bad(g.Snapshot,36);
            for(int old=Math.Max(1,xid-3);old<xid;old++)
            {
                Bad(g.Map(old),112);
                foreach(int at in new[]{88,128,132,144,160,180,984})Bad(g.Nx(old),at);
            }
            int end=h[^1].End;
            Bad(end-1,48);
            Bad(end-2,4048);
            foreach(int at in new[]{88,128,136,144,152,240})Bad(end-3,at);
            Bad(end-4,48);
            var v=Block(end-3);
            int refs=(int)Long(v,144),map=(int)Long(Block(end-4),48);
            Bad(refs,4088);
            Bad(map,4080);
            if(xid==7)
            {
                Bad(g.Nx(3),32); // previously retired NX
                Bad(g.Map(3),40); // surviving older map
                // Modifying the full visible chain by the same amount
                // preserves deltas, including the block-zero increment.
                foreach(bool highCount in new[]{false,true})
                {
                    byte[] Forged(int n)
                    {
                        var page=Block(n);
                        if(n==0 || n==g.Nx(4) || n==g.Nx(5) || n==g.Nx(6))
                        {
                            ulong value=Long(page,984);
                            Put(page,984,highCount?value+(1UL<<40):value-1);
                            FixtureChecksum(page);
                        }
                        return page;
                    }
                    Reject<InvalidDataException>(()=>ChunkRing.Build(g,Forged,h,high),"impossible absolute counter");
                }
            }
        }
    }
}
