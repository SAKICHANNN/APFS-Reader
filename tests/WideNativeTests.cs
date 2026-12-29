using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;

namespace Apfs.Tests;

internal static partial class Suite
{
    static partial class LimitCases
    {
        // The destination sees only the immutable blank and bytes actually
        // written by ChunkSink. It has no journal, expected data generator or
        // access to the transaction's overlay. Store every metadata block
        // literally. Intern identical 65528-byte suffixes of full data pages
        // only after comparing every byte, and preserve each 8-byte prefix.
        sealed class WideTarget(ISource seed,long start,long allocated):ISource
        {
            static readonly PublicationStage[] order=[
                PublicationStage.Retired,PublicationStage.Payload,PublicationStage.Objects,PublicationStage.Space,
                PublicationStage.Map,PublicationStage.Checkpoint,PublicationStage.Clean];
            readonly Dictionary<long,byte[]> metadata=[];
            readonly List<long> heads=[];
            readonly Dictionary<long,int> pending=[];
            byte[]? suffix,last;
            int phase;
            long payload,written,readBack;

            public long Length=>seed.Length;
            public void Dispose(){ }
            internal ChunkSink Sink()=>new(Length,Write,Flush,ReadBack);

            int Write(PublicationStage stage,long offset,ReadOnlySpan<byte> bytes)
            {
                int n=bytes.Length;
                Require(phase<order.Length && order[phase]==stage && n is >0 and <=524288 &&
                    offset>=0 && offset<=Length-n && offset%4096==0 && n%4096==0,
                    "bounded aligned native transfer in order");
                pending.Add(offset,n);
                written+=n;
                if(stage==PublicationStage.Payload)
                {
                    Require(start+payload==offset && payload%Page==0 && payload<=allocated-n,
                        "contiguous native payload");
                    while(bytes.Length>=Page)
                    {
                        var body=bytes[8..Page];
                        suffix??=body.ToArray();
                        Require(suffix.AsSpan().SequenceEqual(body),"literal suffix equality");
                        heads.Add(BinaryPrimitives.ReadInt64LittleEndian(bytes));
                        bytes=bytes[Page..];
                    }
                    payload+=n;
                    if(!bytes.IsEmpty)
                    {
                        Require(last==null && payload==allocated,"single stored native tail");
                        last=bytes.ToArray();
                    }
                }
                else
                {
                    Require(offset+n<=start || offset>=start+allocated,"metadata outside payload");
                    for(int i=0;i<n;i+=4096)metadata.Add(offset+i,bytes.Slice(i,4096).ToArray());
                }
                return n;
            }

            void Flush(PublicationStage stage)
            {
                Require(phase<order.Length && order[phase]==stage && (phase==0 || pending.Count>0) &&
                    (phase<1 || payload==allocated),"native publication barrier");
                phase++;
            }

            int ReadBack(PublicationStage stage,long offset,Span<byte> bytes)
            {
                Require(phase>0 && order[phase-1]==stage && pending.Remove(offset,out int n) && n==bytes.Length,
                    "post-barrier read of an exact written range");
                Read(offset,bytes);
                readBack+=bytes.Length;
                return bytes.Length;
            }

            internal void Complete(long total)
            {
                Require(phase==order.Length && pending.Count==0 && payload==allocated &&
                    (long)heads.Count*Page+last!.Length==allocated && readBack==written &&
                    total==written && written==allocated+4096L*metadata.Count,"complete native image transfer");
            }

            internal void FlipLastByte(int padding)=>last![^(padding+1)]^=1;

            public void Read(long offset,Span<byte> bytes)
            {
                Require(offset>=0 && offset<=Length-bytes.Length,"native snapshot bounds");
                Span<byte> prefix=stackalloc byte[8];
                while(!bytes.IsEmpty)
                {
                    int count;
                    if(offset>=start && offset<start+payload)
                    {
                        long relative=offset-start;
                        int index=checked((int)(relative/Page)),at=(int)(relative%Page);
                        count=(int)Math.Min(bytes.Length,Math.Min(Page-at,payload-relative));
                        if(index==heads.Count)last!.AsSpan(at,count).CopyTo(bytes);
                        else if(at<8)
                        {
                            BinaryPrimitives.WriteInt64LittleEndian(prefix,heads[index]);
                            count=Math.Min(count,8-at);
                            prefix.Slice(at,count).CopyTo(bytes);
                        }
                        else suffix!.AsSpan(at-8,count).CopyTo(bytes);
                    }
                    else
                    {
                        int at=(int)(offset%4096);
                        count=Math.Min(bytes.Length,4096-at);
                        if(metadata.TryGetValue(offset-at,out var block))block.AsSpan(at,count).CopyTo(bytes);
                        else seed.Read(offset,bytes[..count]);
                    }
                    offset+=count;
                    bytes=bytes[count..];
                }
            }
        }

        static void WideNative(ChunkVolume seed,Catalog blank,string identity,WorkspaceTree replay,
            ImportFixtureGuard handle,WorkspaceReceipt receipt,long length,string expected,Stopwatch watch,
            Action<ISource>? inspect)
        {
            var g=seed.Layout;
            Reject<InvalidDataException>(()=>ChunkWorkspace.CaptureVerified(g,blank,identity,replay,
                handle with{PartialPath="pending"}),"unpublished guard");
            var captured=ChunkWorkspace.CaptureVerified(g,blank,identity,replay,handle);
            Require(captured.Receipt==receipt && captured.Items is [{Name:"full.bin",Id:16,Parent:2}] &&
                captured.Items[0].Length==length,"sealed native source");
            Console.WriteLine($"CAPTURE  generation={captured.Generation} seconds={watch.Elapsed.TotalSeconds:F2}");
            const int padding=17;
            long start=g.Offset(g.VolumeStart(2));
            using var target=new WideTarget(seed.View,start,length+padding);
            using(var commit=seed.Next(FreshTime+2000,captured.Items))
            {
                Require(commit.Verification is {Mode:ChunkReadMode.Full,LatestXid:2,Checkpoints:2,Files:1} &&
                    commit.Verification.ComparedBytes==length,"full native plan");
                Console.WriteLine($"PLAN  bytes={length} seconds={watch.Elapsed.TotalSeconds:F2}");
                long total=commit.Apply(target.Sink());
                target.Complete(total);
                Console.WriteLine($"APPLY  bytes={total} barriers=7 seconds={watch.Elapsed.TotalSeconds:F2}");
                Require(commit.Verify(target)==commit.Verification,"full staged content, allocations and checkpoints");
                target.FlipLastByte(padding);
                Reject<InvalidDataException>(()=>commit.Verify(target,ChunkReadMode.Sample),"corrupt native tail above 4 GiB");
                target.FlipLastByte(padding);
            }

            // Reopen without the transaction, then read the file by its
            // decoded extent map. The pin was computed outside the writer.
            var box=new Container(target);
            var view=box.OpenBest();
            var tree=view.Read(view.Volumes.Single());
            var space=view.CheckSpace(tree);
            var file=tree.Root.Children.Single();
            Require(box.Latest.Xid==2 && view.Checkpoint.Xid==2 && !tree.Partial && !tree.NeedsAttention &&
                tree.Allocations is {Complete:true,Conflicts:0,Unchecked:0} && tree.VolumeSpace.Consistent &&
                space is {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} &&
                file.OriginalName=="full.bin" && file.Length==length && file.Readable &&
                file.Data is ExtentData data && data.Parts is [var run] && run.Physical==start &&
                run.Count==length+padding,"reopened exact physical mapping");
            var buffer=new byte[1024*1024-17];
            using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for(long at=0;at<length;at+=buffer.Length)
            {
                int n=(int)Math.Min(buffer.Length,length-at);
                tree.Read(file,at,buffer.AsSpan(0,n));
                digest.AppendData(buffer,0,n);
            }
            Require(Convert.ToHexString(digest.GetHashAndReset())==expected,"independent reopened file digest");
            Console.WriteLine($"PASS  native readback bytes={length} offset={start} SHA-256 {expected} in {watch.Elapsed.TotalSeconds:F2} s");
            inspect?.Invoke(target);
        }
    }
}
