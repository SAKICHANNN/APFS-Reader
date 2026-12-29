using Apfs.Reader.Transactions;
using Apfs.Core;
using Apfs.Mount;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabPageViewTests(string root)
    {
        int before=count;
        PageViewCases.Transactions();
        PageViewCases.LongBodies();
        PageViewCases.LargeHash();
        PageViewCases.Projection();
        PageViewCases.Lifetime();
        PageViewCases.Rejections();
        Console.WriteLine($"PASS  {count-before} sparse page-view checks");
    }

    static class PageViewCases
    {
        const int B=4096;
        static readonly IReadOnlyDictionary<int,byte[]> Empty=new Dictionary<int,byte[]>();
        static ChunkPageView Blank(int mib=4)
        {
            var origin=LabCycleOrigin.Fixture(4);
            return ChunkPageView.Blank(mib,origin.Container,origin.Volume,origin.Label,origin.Created);
        }

        static ChunkPageExtent Fill(int start,long length,byte value)=>new(start,length,(_,dest)=>
        {
            dest.Fill(value);
            return dest.Length;
        });

        internal static void Transactions()
        {
            using var blank=Blank();
            Require(blank.Sha256()==LabCycle.BlankSha256(4) && blank.RangeCount==0,"canonical blank");
            LabCycle? plan=null;
            var current=blank;
            for(int xid=2;xid<=9;xid++)
            {
                byte[] payload=new byte[xid*B+3];
                new Random(70+xid).NextBytes(payload);
                LabCycleEntry[] entries=[new(2,"目录",null),new(16,"file",payload)];
                plan=plan==null?new LabCycle(4,entries):plan.Advance(entries);
                var pages=plan.Plan().SelectMany(b=>b.Pages).ToDictionary(p=>p.Block,p=>p.After.ToArray());
                var next=current.Overlay(pages);
                foreach(var page in pages.Values)page.AsSpan().Clear();
                pages.Clear();
                Require(current.Sha256()==plan.PreviousSha256,"overlay did not modify predecessor");
                current.Dispose();
                current=next;
                var header=current.Page(0);
                header.AsSpan().Clear();
                Require(current.Sha256()==plan.FinalSha256,"detached pages and input ownership");
                var box=new Container(current);
                var view=box.OpenBest();
                var tree=view.Read(view.Volumes.Single());
                var actual=new byte[payload.Length];
                tree.Read(tree.Root.Children.Single().Children.Single(),0,actual);
                Require(box.Latest.Xid==(ulong)xid && actual.AsSpan().SequenceEqual(payload) &&
                    view.CheckSpace(tree).Consistent,"transaction data, geometry and allocation");
            }
            current.Dispose();
        }

        internal static void LongBodies()
        {
            using var blank=Blank(16384);
            const int block=600000,n=1<<20;
            const long origin=(long)block*B,length=(long)n*B+31;
            var calls=new List<(long Offset,int Length)>();
            static byte Value(long at)=>(byte)(at%251+1);
            int Body(long offset,Span<byte> dest)
            {
                calls.Add((offset,dest.Length));
                for(int i=0;i<dest.Length;i++)dest[i]=Value(offset+i);
                return dest.Length;
            }
            ChunkPageExtent[] extents=[Fill(block+n+1,B+5,0xdd),new(block,length,Body)];
            using var view=blank.Overlay(Empty,extents);
            extents[1]=ChunkPageExtent.Zero(block,length);
            long at=(3L<<30)+333;
            var buffer=new byte[(1<<20)+19];
            view.Read(origin+at,buffer);
            Require(calls.SequenceEqual([(at,buffer.Length)]) &&
                buffer.AsSpan().SequenceEqual(Enumerable.Range(0,buffer.Length).Select(i=>Value(at+i)).ToArray()),
                "merged body with physical and logical offsets above 2 GiB");
            calls.Clear();
            var tail=buffer.AsSpan(0,3*B+43);
            view.Read(origin+length-74,tail);
            Require(calls.SequenceEqual([(length-74,74)]) && tail[73]==Value(length-1) &&
                !tail[74..(B+43)].ContainsAnyExcept((byte)0) &&
                !tail.Slice(B+43,B+5).ContainsAnyExcept((byte)0xdd) &&
                !tail[(B+43+B+5)..].ContainsAnyExcept((byte)0),"stream boundary and final page slack");
            calls.Clear();
            using var shorter=view.Overlay(Empty,[Fill(block,B+1,0x71)]);
            var second=shorter.Page(block+1);
            Require(second[0]==0x71 && !second.AsSpan(1).ContainsAnyExcept((byte)0) && calls.Count==0,
                "short replacement suppresses old tail of last page");
            Require(shorter.Page(block+2)[0]==Value(2*B) && calls.SequenceEqual([(2L*B,B)]),
                "uncovered old pages retain original relative position");
            calls.Clear();
            using var cleared=shorter.Overlay(Empty,[ChunkPageExtent.Zero(block+2,length-2L*B)]);
            Require(!cleared.Page(block+n).AsSpan().ContainsAnyExcept((byte)0) && calls.Count==0 &&
                view.Page(block+n)[0]==Value(length-31),"explicit clearing, historical extent retained");
            Console.WriteLine($"PAGEVIEW  length={view.Length} extent={length} highOffset={origin+at} wide={buffer.Length}");
        }

        internal static void LargeHash()
        {
            // Independent differently chunked digest above Int32.MaxValue.
            const int mib=4096,start=500003;
            const long first=(long)start*B,length=(2L<<30)+103;
            long position=0;
            int calls=0;
            int Read(long at,Span<byte> dest)
            {
                if(position!=at || dest.IsEmpty || dest.Length>length-at)
                    throw new InvalidDataException("large digest crossed an extent boundary");
                calls++;
                dest.Fill(0x8b);
                position+=dest.Length;
                return dest.Length;
            }
            using var blank=Blank(mib);
            using var image=blank.Overlay(Empty,[new ChunkPageExtent(start,length,Read)]);
            using var control=Fresh(mib,[],(_,_,_)=>throw new InvalidOperationException("blank payload"));
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer=new byte[(1<<20)-13];
            for(long at=0;at<control.Length;at+=buffer.Length)
            {
                var part=buffer.AsSpan(0,(int)Math.Min(buffer.Length,control.Length-at));
                control.Read(at,part);
                long begin=Math.Max(at,first),end=Math.Min(at+part.Length,first+length);
                if(begin<end)part.Slice((int)(begin-at),(int)(end-begin)).Fill(0x8b);
                hash.AppendData(part);
            }
            long before=GC.GetAllocatedBytesForCurrentThread();
            string digest=image.Sha256();
            long allocated=GC.GetAllocatedBytesForCurrentThread()-before;
            Require(digest==Convert.ToHexString(hash.GetHashAndReset()) && position==length &&
                calls==2049 && allocated<2<<20,"4 GiB streaming digest and contiguous calls");
            Console.WriteLine($"PAGEVIEW  digestBytes={image.Length} calls={calls} allocated={allocated} {digest}");
        }

        // Byte-array oracle confined to a small window. Split old extents,
        // overwrite multiple intervals at once and preserve arbitrary gaps.
        internal static void Projection()
        {
            const int start=300,width=64;
            var random=new Random(377);
            var expected=new byte[width*B];
            var actual=new byte[expected.Length];
            var current=Blank();
            for(int iteration=0;iteration<400;iteration++)
            {
                var changes=new List<ChunkPageExtent>();
                var pages=new Dictionary<int,byte[]>();
                for(int n=random.Next(0,6);n<width;)
                {
                    int size=random.Next(1,Math.Min(12,width-n)+1);
                    byte value=(byte)random.Next(1,256);
                    int length=size*B-random.Next(B);
                    if(size==1 && random.Next(2)==0)
                    {
                        length=B;
                        pages.Add(start+n,Enumerable.Repeat(value,B).ToArray());
                    }
                    else changes.Add(Fill(start+n,length,value));
                    var run=expected.AsSpan(n*B,size*B);
                    run[..length].Fill(value);
                    run[length..].Clear();
                    n+=size+random.Next(0,8);
                }
                changes.Reverse();
                var next=current.Overlay(pages,changes);
                foreach(var page in pages.Values)page.AsSpan().Clear();
                changes.Clear();
                current.Dispose();
                current=next;
                actual.AsSpan().Fill(0x5a);
                current.Read((long)start*B,actual);
                Require(current.RangeCount<=width && actual.AsSpan().SequenceEqual(expected),"merged ranges "+iteration);
            }
            current.Dispose();
        }

        internal static void Lifetime()
        {
            const int iterations=20000;
            var current=Blank(65536);
            using var ancestor=current.Overlay(Empty,[Fill(100000,4*B,0x93)]);
            current.Dispose();
            current=ancestor.Overlay(Empty);
            long initial=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<iterations;i++)
            {
                var changed=Fill(100000+i%6*4,4*B,(byte)(i%251));
                var next=current.Overlay(Empty,[changed]);
                current.Dispose();
                current=next;
            }
            long allocated=GC.GetAllocatedBytesForCurrentThread()-initial;
            Require(allocated<64L<<20 && current.RangeCount==6 && current.Length==64L<<30,
                "bounded flat index after six-region reuse");
            Require(ancestor.Page(100000)[0]==0x93 && current.Page(0).AsSpan().SequenceEqual(ancestor.Page(0)),
                "old view detached, blank metadata still alive");
            for(int k=1;k<=6;k++)
            {
                int i=iterations-k;
                Require(current.Page(100000+i%6*4)[17]==(byte)(i%251),"last visible region "+i);
            }
            Console.WriteLine($"PAGEVIEW  versions={iterations} ranges={current.RangeCount} allocated={allocated}");
            current.Dispose();
        }

        internal static void Rejections()
        {
            using var blank=Blank();
            Reject<InvalidDataException>(()=>blank.Overlay(new Dictionary<int,byte[]>{{0,new byte[B-1]}}),"partial page");
            Reject<InvalidDataException>(()=>blank.Overlay(new Dictionary<int,byte[]>{{-1,new byte[B]}}),"negative page");
            Reject<InvalidDataException>(()=>blank.Overlay(new Dictionary<int,byte[]>{{1024,new byte[B]}}),"page at end");
            Reject<InvalidDataException>(()=>blank.Overlay(new Dictionary<int,byte[]>{{4,new byte[B]}},
                [Fill(3,B+1,1)]),"overlap with last padded page");
            Reject<InvalidDataException>(()=>blank.Overlay(Empty,[Fill(3,B,2),Fill(3,B,1)]),"duplicate stream");
            foreach(var invalid in new[]{Fill(2,0,1),Fill(-1,B,1),Fill(1,long.MaxValue,1),Fill(1023,B+1,1),
                new ChunkPageExtent(1,1,null!)})
                Reject<InvalidDataException>(()=>blank.Overlay(Empty,[invalid]),"invalid extent");

            var data=new byte[3*B];
            void Failure<T>(ChunkPageRead body) where T:Exception
            {
                using var v=blank.Overlay(Empty,[Fill(22,B,0x12),new ChunkPageExtent(23,B,body)]);
                data.AsSpan().Fill(0xff);
                Reject<T>(()=>v.Read(22*B,data),"faulting extent");
                Require(v.Failed && !data.AsSpan().ContainsAnyExcept((byte)0),"whole destination cleared");
                Reject<InvalidDataException>(()=>v.Page(0),"failure blocks page reads");
                Reject<InvalidDataException>(()=>v.Overlay(Empty),"failure blocks further versions");
            }
            Failure<EndOfStreamException>((_,dest)=>dest.Length-1);
            Failure<EndOfStreamException>((_,dest)=>dest.Length+1);
            Failure<IOException>((_,dest)=>{dest.Fill(1);throw new IOException();});
            Failure<OperationCanceledException>((_,_)=>throw new OperationCanceledException());

            ChunkPageView? recursive=null;
            using(var live=blank.Overlay(Empty,[new ChunkPageExtent(0,B,(_,dest)=>
            {
                try{recursive!.Page(0);}catch(InvalidOperationException){}
                dest.Fill(0x7d);
                return dest.Length;
            })]))
            {
                recursive=live;
                Reject<InvalidDataException>(()=>live.Read(0,data),"swallowed recursion");
                Require(live.Failed && !data.AsSpan().ContainsAnyExcept((byte)0),"recursive failure locked");
            }
            using(var live=blank.Overlay(Empty,[new ChunkPageExtent(0,B,(_,dest)=>
            {
                recursive!.Dispose();
                dest.Fill(0x7d);
                return dest.Length;
            })]))
            {
                recursive=live;
                Reject<ObjectDisposedException>(()=>live.Read(0,data),"release during read");
                Require(live.Failed && !data.AsSpan().ContainsAnyExcept((byte)0),"release failure locked");
            }

            using var cancel=new CancellationTokenSource();
            using var v=blank.Overlay(Empty,[new ChunkPageExtent(8,B,(_,dest)=>
            {
                cancel.Cancel();
                dest.Clear();
                return dest.Length;
            })]);
            Reject<OperationCanceledException>(()=>v.Sha256(cancel.Token),"cancel while scanning");
            Reject<OperationCanceledException>(()=>v.Sha256(cancel.Token),"cancel before scanning");
            var copy=new byte[v.Length];
            v.Read(0,copy);
            Require(!v.Failed && !blank.Failed && v.Sha256()==Convert.ToHexString(SHA256.HashData(copy)),
                "cancelled verification pass can be retried");

            using var invalidView=blank.Overlay(Empty);
            invalidView.Read(invalidView.Length,[]);
            data.AsSpan().Fill(1);
            Reject<ArgumentOutOfRangeException>(()=>invalidView.Read(long.MaxValue,data),"overflowing read");
            Require(invalidView.Failed && !data.AsSpan().ContainsAnyExcept((byte)0),"invalid read locked");
            using var closed=blank.Overlay(Empty);
            closed.Dispose();
            data.AsSpan().Fill(1);
            Reject<ObjectDisposedException>(()=>closed.Read(0,data),"disposed view");
            Require(!data.AsSpan().ContainsAnyExcept((byte)0),"disposed read cleared");
        }
    }
}
