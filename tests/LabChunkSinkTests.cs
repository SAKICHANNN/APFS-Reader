using Apfs.Mount;
using System.Security.Cryptography;
using Apfs.Reader.Images;
using Apfs.Reader.Transactions;
using static Apfs.Reader.Transactions.PublicationStage;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabChunkSinkTests(string output)
    {
        int before=count;
        foreach(int mib in new[]{192,512,1024,4096,16384,65536})
        {
            using var fixture=new StageFixture(ChunkLayout.For(mib));
            fixture.Run();
        }
        Console.WriteLine($"PASS  {count-before} synthetic staged APFS checks");
    }

    // This target holds only writes pending a flush and their subsequent
    // verification. Even high-address tests retain no whole image.
    sealed class StageTarget(long length)
    {
        static readonly PublicationStage[] Order=[Retired,Payload,Objects,Space,Map,Checkpoint,Clean];
        readonly Dictionary<long,byte[]> pending=[];
        readonly Dictionary<long,byte[]> durable=[];
        internal readonly List<PublicationStage> Barriers=[];
        internal readonly Dictionary<PublicationStage,long> Written=[];
        internal readonly List<(PublicationStage Stage,long Offset,int Count)> Writes=[];
        internal Action<PublicationStage>? OnFlush;
        internal Action<PublicationStage>? OnWrite;
        internal Action<PublicationStage>? OnRead;
        internal PublicationStage Fault;
        internal bool ShortWrite,ShortRead,Omit,Untouched;
        internal long MaxOffset;
        internal ChunkSink New()=>new(length,Write,Flush,Read);

        int Write(PublicationStage stage,long offset,ReadOnlySpan<byte> bytes)
        {
            if(Order[Barriers.Count]!=stage || durable.Count!=0 || offset<0 || offset>length-bytes.Length ||
                offset%4096!=0 || bytes.Length is <4096 or >524288 || bytes.Length%4096!=0)
                throw new Exception("out of stage, unbounded or unaligned write");
            Writes.Add((stage,offset,bytes.Length));
            OnWrite?.Invoke(stage);
            MaxOffset=Math.Max(MaxOffset,offset);
            Written[stage]=Written.GetValueOrDefault(stage)+bytes.Length;
            if(stage==Fault && ShortWrite)return bytes.Length-1;
            var copy=bytes.ToArray();
            if(stage==Fault && Omit)Array.Fill(copy,(byte)0xa5);
            pending.Add(offset,copy);
            return bytes.Length;
        }

        void Flush(PublicationStage stage)
        {
            if(Order[Barriers.Count]!=stage || durable.Count!=0)throw new Exception("flush out of order");
            Barriers.Add(stage);
            OnFlush?.Invoke(stage);
            foreach(var pair in pending)durable.Add(pair.Key,pair.Value);
            pending.Clear();
        }

        int Read(PublicationStage stage,long offset,Span<byte> bytes)
        {
            if(Barriers[^1]!=stage || pending.Count!=0 || !durable.Remove(offset,out var page) ||
                page.Length!=bytes.Length)throw new Exception("read before flush or outside staged range");
            OnRead?.Invoke(stage);
            if(stage==Fault && Untouched)return bytes.Length;
            page.CopyTo(bytes);
            if(stage==Fault && !Omit)
            {
                if(ShortRead)return bytes.Length-1;
                bytes[^1]^=1;
            }
            return bytes.Length;
        }

        internal void Complete(long total)
        {
            Require(Barriers.SequenceEqual(Order) && pending.Count==0 && durable.Count==0 &&
                total==Written.Values.Sum(),"all seven barriers, independently verified before advancing");
        }
    }

    sealed class StageFixture(ChunkLayout g):IDisposable
    {
        const int B=4096;
        ChunkPageView image=ChunkPageView.Blank(g.MiB,new("252c0fb1-6c45-4484-a2b0-2d4363aaf095"),
            new("018de723-e6fc-4a51-b966-dafda85057ac"),"Stage",FreshTime);
        readonly List<ChunkFrame> history=[new(1,g.Catalog,g.First)];
        ChunkRingPages ring=null!;
        Dictionary<int,byte[]> objects=[];
        SortedDictionary<int,byte[]> space=[];
        ChunkPageExtent[] bodies=[];
        byte[] expected=[];
        ChunkFrame[] frames=[];
        public void Dispose()=>image.Dispose();
        static ulong Get(byte[] page,int at)=>ReadUInt64LittleEndian(page.AsSpan(at));
        static void Put(byte[] page,int at,ulong n)=>WriteUInt64LittleEndian(page.AsSpan(at),n);
        static int Pattern(long at,Span<byte> dest)
        {
            if(dest.Length>524288)throw new Exception("unbounded payload request");
            for(int i=0;i<dest.Length;i++)dest[i]=(byte)((at+i)%241+1);
            return dest.Length;
        }

        // Construct a compact, real two-file publication on an immutable
        // sparse view. Each tree has just one root, including an empty one.
        void Append(long size)
        {
            long xid=history.Count+1;
            int start=g.VolumeStart(xid);
            var items=size==0?Array.Empty<FreshItem>():[NewItem(16,2,"body",size),NewItem(17,2,"tail",13)];
            var c=FreshCatalog.Build(items,(ulong)start,FreshTime);
            bodies=items.Select(i=>new ChunkPageExtent((int)c.DataStarts[i.Id],i.Length,Pattern)).ToArray();
            // Compute independently from the known pattern. The >4 GiB case
            // cancels on the very first write. Leave later digests invalid.
            expected=new byte[items.Sum(i=>checked((int)((i.Length+524287)/524288)*32))];
            int cursor=0;
            var buffer=new byte[524288];
            foreach(var item in items)
            for(long at=0;at<item.Length;at+=buffer.Length)
            {
                var bytes=buffer.AsSpan(0,(int)Math.Min(item.Length-at,buffer.Length));
                Pattern(at,bytes);
                cursor+=SHA256.HashData(bytes,expected.AsSpan(cursor,32));
                if(size>uint.MaxValue)break;
            }
            int root=start+(int)c.DataBlocks;
            objects=[];
            void Tree(int at,ImageTreeKind kind,ImageTreeRecord[] rows)
            {
                ulong id=kind==ImageTreeKind.Catalog?1027UL:(ulong)at;
                objects.Add(at,ImageTree.Plan(kind,rows).Encode((ulong)xid,[id])[id]);
            }
            void Omap(int at,int original,ulong id,int target)
            {
                var key=new byte[16];
                var value=new byte[16];
                Put(key,0,id);Put(key,8,(ulong)xid);
                WriteInt32LittleEndian(value.AsSpan(4),B);
                Put(value,8,(ulong)target);
                Tree(at,ImageTreeKind.ObjectMap,[new(key,value)]);
                var p=image.Page(original);
                Put(p,8,(ulong)at+1);Put(p,16,(ulong)xid);Put(p,48,(ulong)at);
                FixtureChecksum(p);
                objects.Add(at+1,p);
            }
            Tree(root,ImageTreeKind.Catalog,c.Records);
            Tree(root+1,ImageTreeKind.ExtentRef,c.Extents);
            Omap(root+2,g.VolumeMap,1027,root);
            var v=image.Page(history[^1].End-3);
            ulong added=c.DataBlocks+4;
            Put(v,16,(ulong)xid);Put(v,128,(ulong)root+3);Put(v,144,(ulong)root+1);
            Put(v,176,Math.Max(Get(v,176),c.NextObjectId));Put(v,184,c.Files);
            Put(v,224,Get(v,224)+added);Put(v,232,Get(v,232)+Get(v,88)-1);
            Put(v,88,added+1);
            FixtureChecksum(v);
            objects.Add(root+4,v);
            Omap(root+5,g.ContainerMap,1026,root+4);
            history.Add(new(xid,start,root+7));
            frames=history.TakeLast(8).ToArray();
            byte[] Read(int n)=>objects.TryGetValue(n,out var page)?page:image.Page(n);
            space=ChunkSpace.Build(g,Read,frames);
            ring=ChunkRing.Build(g,Read,frames,1030);
            var changed=new Dictionary<int,byte[]>(objects);
            foreach(var pages in new[]{space,ring.Retired,ring.Map,ring.Checkpoint,ring.Clean})
                foreach(var pair in pages)changed.Add(pair.Key,pair.Value);
            var after=image.Overlay(changed,bodies);
            image.Dispose();
            image=after;
        }

        long Apply(ChunkSink sink,CancellationToken cancel=default)
            =>sink.Apply(g,frames,ring,bodies,objects,space,image,expected,cancel);

        internal void Run()
        {
            Append(0);
            if(g.MiB==192)
            {
                var empty=new StageTarget(g.Length){OnFlush=stage=>
                    {if(stage==Payload)throw new IOException("empty payload");}};
                Reject<IOException>(()=>Apply(empty.New()),"empty phase can fail");
                Require(empty.Barriers.SequenceEqual([Retired,Payload]) && empty.Writes.Count==0,
                    "empty flush failure prevents object writes");
            }
            var initial=Success();
            Require(initial.Writes.All(w=>w.Stage is not (Retired or Payload)),"two empty phases");
            Append(1048576+23);
            var middle=Success();
            Require(middle.Writes.Count(w=>w.Stage==Payload)==4,"two full windows and two zero-padded EOFs");
            if(g.MiB==65536)
                Require(middle.MaxOffset>uint.MaxValue,"64-bit target position");
            Append(47);
            var retired=Success();
            Require(retired.Writes[0]==(Retired,g.Offset(g.Nx(1)),B),"oldest NX cleared first");
            if(g.MiB==192)Faults();
            if(g.MiB==65536)
            {
                Append((1L<<32)+59);
                using var stop=new CancellationTokenSource();
                var target=new StageTarget(g.Length){OnWrite=s=>{if(s==Payload)stop.Cancel();}};
                Reject<OperationCanceledException>(()=>Apply(target.New(),stop.Token),"bounded >4GiB source");
                Require(target.Writes.Last() is (Payload,>uint.MaxValue,524288) &&
                    target.Barriers.SequenceEqual([Retired]),"no huge buffer or late flush");
            }
        }

        StageTarget Success()
        {
            var target=new StageTarget(g.Length);
            var sink=target.New();
            long written=Apply(sink);
            target.Complete(written);
            int blocks=frames[^1].End-frames[^1].Start+space.Count+ring.Retired.Count+3;
            Require(written==(long)blocks*B && target.Writes[^1]==(Clean,0L,B),"exact coverage, block zero last");
            Reject<InvalidOperationException>(()=>Apply(sink),"no repeated publication");
            return target;
        }

        void Faults()
        {
            void Stop<T>(StageTarget target,PublicationStage last,CancellationToken token=default) where T:Exception
            {
                var sink=target.New();
                Reject<T>(()=>Apply(sink,token),"fault must stop publication");
                int barriers=target.Barriers.Count,writes=target.Writes.Count;
                Require(target.Barriers.LastOrDefault()==last && (last!=Blank || writes==0),
                    "last attempted barrier, no writes on a failed preflight");
                Reject<InvalidOperationException>(()=>Apply(sink),"terminal after error");
                Require(writes==target.Writes.Count && barriers==target.Barriers.Count,"no callbacks on reuse");
            }
            foreach(var stage in new[]{Retired,Payload,Objects,Space,Map,Checkpoint,Clean})
            {
                Stop<InvalidDataException>(new(g.Length){Fault=stage},stage);
                Stop<IOException>(new(g.Length){OnFlush=s=>{if(s==stage)throw new IOException("flush");}},stage);
            }
            Stop<EndOfStreamException>(new(g.Length){Fault=Map,ShortRead=true},Map);
            Stop<IOException>(new(g.Length){Fault=Checkpoint,ShortWrite=true},Map);
            Stop<InvalidDataException>(new(g.Length){Fault=Space,Omit=true},Space);
            Stop<InvalidDataException>(new(g.Length){Fault=Clean,Untouched=true},Clean);
            Stop<IOException>(new(g.Length){OnRead=s=>{if(s==Objects)throw new IOException("read");}},Objects);
            Stop<IOException>(new(g.Length){OnWrite=s=>{if(s==Clean)throw new IOException("write");}},Checkpoint);
            Stop<OperationCanceledException>(new(g.Length),Blank,new(true));
            using var stop=new CancellationTokenSource();
            Stop<OperationCanceledException>(new(g.Length){OnFlush=s=>{if(s==Map)stop.Cancel();}},Map,stop.Token);
            using var stopRead=new CancellationTokenSource();
            Stop<OperationCanceledException>(new(g.Length){OnRead=s=>{if(s==Clean)stopRead.Cancel();}},Clean,stopRead.Token);

            // Swallowing the inner failure must not allow the outer
            // publication to resume after callback reentry.
            var reentrant=new StageTarget(g.Length);
            var once=reentrant.New();
            reentrant.OnFlush=_=>Reject<InvalidOperationException>(()=>Apply(once),"nested attempt");
            Reject<InvalidOperationException>(()=>Apply(once),"outer publication poisoned");
            Require(reentrant.Barriers.SequenceEqual([Retired]),"no continuation after reentry");

            var validProof=expected;
            expected=validProof[..^1];
            Stop<InvalidDataException>(new(g.Length),Blank);
            expected=validProof.ToArray();
            expected[^1]^=1;
            Stop<InvalidDataException>(new(g.Length),Retired);
            expected=validProof;
            var reader=bodies[0];
            var old=image;
            byte[] bad=old.Page(reader.Block);
            bad[(int)reader.Length]=1;
            using(var corrupt=old.Overlay(new Dictionary<int,byte[]>{{reader.Block,bad}}))
            {
                image=corrupt;
                try{Stop<InvalidDataException>(new(g.Length),Retired);}
                finally{image=old;}
            }
            bodies[0]=reader with{Read=(_,dest)=>dest.Length-1};
            Stop<EndOfStreamException>(new(g.Length),Retired);
            bodies[0]=reader with{Read=(_,dest)=>{dest.Clear();return dest.Length;}};
            Stop<InvalidDataException>(new(g.Length),Retired);
            foreach(var wrong in new[]{reader with{Block=reader.Block+1},reader with{Length=long.MaxValue},
                reader with{Length=reader.Length-1}})
            {
                bodies[0]=wrong;
                Stop<InvalidDataException>(new(g.Length),Blank);
            }
            bodies[0]=reader;
            var valid=frames;
            frames=frames[1..];
            Stop<InvalidDataException>(new(g.Length),Blank);
            frames=valid;
            Stop<InvalidDataException>(new(g.Length-1),Blank);
            foreach(var page in new[]{objects.Values.First(),space.Values.Last(),ring.Checkpoint.Values.Single()})
            {
                page[64]^=1;
                Stop<InvalidDataException>(new(g.Length),Blank);
                page[64]^=1;
            }
            var map=ring.Map;
            ring=ring with{Map=ring.Clean};
            Stop<InvalidDataException>(new(g.Length),Blank);
            ring=ring with{Map=map};
            objects.Add(0,image.Page(0));
            Stop<InvalidDataException>(new(g.Length),Blank);
            objects.Remove(0);
            Success();
        }
    }
}
