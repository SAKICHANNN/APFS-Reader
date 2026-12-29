using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Reader;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    // An arithmetic fixture, not a physical scan. All full blocks are zero.
    // The simulated whole-partition pin is only metadata in this test.
    const long WidePartitionBytes=(12L<<40)+17;
    sealed class WidePartition(long size=WidePartitionBytes):ISource
    {
        internal int Reads;
        public long Length=>size;
        public void Read(long offset,Span<byte> destination)
        {
            Require(offset%VerifiedSlice.Block==0 && destination.Length==Math.Min(VerifiedSlice.Block,Length-offset),
                "large partition range");
            Reads++;
            destination.Fill(offset==Length-17?(byte)0xa7:(byte)0);
        }
        public void Dispose(){}
    }

    sealed class WideIndex:Stream
    {
        const int Page=65536;
        const int Repeated=(int)((WidePartitionBytes/VerifiedSlice.Block)*32);
        readonly byte[] page=new byte[Page],tail=new byte[32+96];
        internal readonly string Pin;
        internal int Reads;
        internal WideIndex()
        {
            byte[] zero=SHA256.HashData(new byte[VerifiedSlice.Block]);
            for(int i=0;i<Page;i+=32)zero.CopyTo(page,i);
            SHA256.HashData(Enumerable.Repeat((byte)0xa7,17).ToArray()).CopyTo(tail,0);
            "APFSVSI1"u8.CopyTo(tail.AsSpan(32));
            WriteInt64LittleEndian(tail.AsSpan(40),WidePartitionBytes);
            WriteInt32LittleEndian(tail.AsSpan(48),VerifiedSlice.Block);
            WriteInt32LittleEndian(tail.AsSpan(52),Page);
            SHA256.HashData("synthetic large raw digest fixture"u8).CopyTo(tail,64);
            Convert.FromHexString(FixtureBinding).CopyTo(tail,96);
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for(int i=0;i<Repeated;i+=Page)hash.AppendData(page);
            hash.AppendData(tail);
            Pin=Convert.ToHexString(hash.GetHashAndReset());
        }
        public override long Length=>Repeated+tail.Length;
        public override long Position {get;set;}
        public override bool CanRead=>true;
        public override bool CanSeek=>true;
        public override bool CanWrite=>false;
        public override int Read(Span<byte> buffer)
        {
            Reads++;
            if(Position==Length)return 0;
            Bounds.Require(Length,Position,buffer.Length);
            var bytes=Position<Repeated?page.AsSpan((int)(Position%Page)):tail.AsSpan((int)(Position-Repeated));
            int take=Math.Min(buffer.Length,bytes.Length);
            bytes[..take].CopyTo(buffer);
            Position+=take;
            return take;
        }
        public override int Read(byte[] buffer,int offset,int count)=>Read(buffer.AsSpan(offset,count));
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void Flush(){}
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
    }

    static void LargePartitionIndex()
    {
        // Exercise the actual capture and both full reads across the first
        // 64 KiB table-page boundary without materializing the partition.
        using(var generated=new WidePartition((2L<<30)+17))
        using(var output=new MemoryStream())
        using(var capture=VerifiedSlice.OpenIndexed(generated,generated.Length,output,FixtureBinding))
        {
            Require(generated.Reads==4098 && output.Length==65536+32+96 &&
                capture.IndexSha256==Convert.ToHexString(SHA256.HashData(output.ToArray())),
                "two full passes and a final short index page");
            using var check=VerifiedSlice.Restore(generated,generated.Length,output,FixtureBinding,
                capture.IndexSha256!,capture.Sha256);
            output.GetBuffer()[65536]^=1;
            byte[] crossing=[5,6,7];
            Reject<IOException>(()=>check.Read(generated.Length-18,crossing),"mutated second page");
            Require(crossing is [0,0,0] && generated.Reads==4099,"bad second page withholds the first block");
            Console.WriteLine("PASS  two full generated 2 GiB + 17 B passes and refusal across an altered index page");
        }
        using var source=new WidePartition();
        using var stream=new WideIndex();
        Reject<ArgumentOutOfRangeException>(()=>VerifiedSlice.Restore(source,long.MaxValue,stream,
            FixtureBinding,stream.Pin),"reject unbounded length");
        using(var stop=new CancellationTokenSource())
        {
            Reject<OperationCanceledException>(()=>VerifiedSlice.Restore(source,source.Length,stream,FixtureBinding,
                stream.Pin,cancel:stop.Token,progress:new OnLocalProgress(x=>{if(x.Count>0)stop.Cancel();})),
                "interrupt large index before end");
            Require(stream.Reads is >1 and <300 && source.Reads==0,"bounded cancellation latency");
        }
        long start=GC.GetAllocatedBytesForCurrentThread();
        using var view=VerifiedSlice.Restore(source,source.Length,stream,FixtureBinding,stream.Pin);
        long allocation=GC.GetAllocatedBytesForCurrentThread()-start;
        Require(allocation<8<<20 && source.Reads==0 && view.Length==WidePartitionBytes,
            "no allocation proportional to 384 MiB index");
        byte[] tail=new byte[21];
        view.Read(view.Length-tail.Length,tail);
        Require(source.Reads==2 && !tail.AsSpan(0,4).ContainsAnyExcept((byte)0) &&
            !tail.AsSpan(4).ContainsAnyExcept((byte)0xa7),"cross final index page and partial 12 TiB block");
        Console.WriteLine($"PASS  synthetic 12 TiB + 17 B offsets, index {stream.Length} B, restore allocations {allocation} B, two tail reads");
    }
}
