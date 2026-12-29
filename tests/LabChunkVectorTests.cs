using Apfs.Reader.Transactions;
using Apfs.Mount;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabChunkVectorTests(string output)
    {
        int before=count;
        using var blank=ChunkPageView.Blank(192,new("018d634e-9a52-46d9-81cd-6d672106192a"),
            new("df90bad1-4ad2-4cd8-b908-964dc927ca56"),"Vector",FreshTime);
        const int page=4096,mib=1<<20;
        long scanned=0;
        // Boundaries deliberately differ from the serializer's. A single
        // nonzero byte at either edge makes a whole page significant.
        int Fill(long at,Span<byte> bytes)
        {
            scanned+=bytes.Length;
            bytes.Clear();
            int firstPage=checked((int)(at/page));
            for(int pos=0;pos<bytes.Length;pos+=page)
            {
                int n=firstPage+pos/page;
                if(n<=257)bytes[pos+(n%2==0?0:page-1)]=(byte)(1+n%233);
                if(n==259 || n==261)bytes[pos]=42;
            }
            return bytes.Length;
        }
        const int first=511;
        long size=blank.Length-(long)(first+1)*page;
        using var source=blank.Overlay(new Dictionary<int,byte[]>(),
            [new(first,size,Fill),new(192*256-1,37,(_,bytes)=>{bytes.Fill(5);return 37;})]);

        using var packet=new MemoryStream();
        var watch=Stopwatch.StartNew();
        var result=LabChunkVector.Export(source,packet);
        watch.Stop();
        Require(scanned==size && result.Length==192L*mib && result.Bytes==packet.Length &&
            packet.Length<2*mib && packet.CanWrite,"all sparse bytes scanned, output remains open");
        Require(result.PackageSha256==Convert.ToHexString(SHA256.HashData(packet.GetBuffer().AsSpan(0,(int)packet.Length))),
            "independent package SHA-256");
        Decode(packet,source,result);
        Require(source.Sha256()==result.ImageSha256,"independent logical image SHA-256");
        using var stream=new VectorCounter();
        Require(LabChunkVector.Export(source,stream)==result && stream.Count==packet.Length &&
            stream.Digest()==result.PackageSha256,"deterministic forward-only output");
        Console.WriteLine($"VECTOR  {result.Length} bytes, {result.Runs} runs, {result.Bytes} packaged, "+
            $"{watch.Elapsed.TotalMilliseconds:F1} ms, image={result.ImageSha256}, package={result.PackageSha256}");
        VectorFailures(blank);
        Console.WriteLine($"PASS  {count-before} sparse vector checks");
    }

    // Decode with BinaryReader into a reusable zero-filled window. No
    // seeking on the decoded side or full logical image allocation.
    static void Decode(MemoryStream packet,ChunkPageView source,LabChunkVectorResult result)
    {
        packet.Position=0;
        using var r=new BinaryReader(packet,System.Text.Encoding.ASCII,true);
        Require(r.ReadBytes(8).AsSpan().SequenceEqual("APFSVEC1"u8) && r.ReadUInt64()==(ulong)source.Length,
            "magic and logical length");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var restored=new byte[1048576];
        var original=new byte[restored.Length];
        int runs=0,largest=0;
        long last=-1;
        long offset=checked((long)r.ReadUInt64());
        int count=checked((int)r.ReadUInt32());
        for(long at=0;at<source.Length;at+=restored.Length)
        {
            Array.Clear(restored);
            while(offset<at+restored.Length)
            {
                Require(offset>=at && offset>=last && offset%4096==0 && count>0 && count%4096==0 &&
                    count<=at+restored.Length-offset && (offset!=last || offset==at),
                    "ordered, aligned maximal runs confined to one window");
                var run=restored.AsSpan((int)(offset-at),count);
                packet.ReadExactly(run);
                for(int page=0;page<count;page+=4096)
                    Require(run.Slice(page,4096).ContainsAnyExcept((byte)0),"zero page must be omitted");
                largest=Math.Max(largest,count);
                runs++;
                last=offset+count;
                offset=checked((long)r.ReadUInt64());
                count=checked((int)r.ReadUInt32());
            }
            source.Read(at,original);
            Require(restored.AsSpan().SequenceEqual(original),"every byte restored including gaps");
            hash.AppendData(restored);
        }
        Require(runs==result.Runs && largest==restored.Length && last==source.Length &&
            offset==source.Length && count==0,"canonical terminal record and final page");
        var digest=r.ReadBytes(32);
        Require(digest.AsSpan().SequenceEqual(hash.GetHashAndReset()) && Convert.ToHexString(digest)==result.ImageSha256 &&
            packet.ReadByte()==-1,"raw logical digest and EOF");
    }

    // Discard dense input immediately. An over-limit test cannot create
    // a 48 MiB MemoryStream or write anything to disk.
    sealed class VectorCounter(Action<long>? after=null):Stream
    {
        readonly IncrementalHash hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        internal long Count {get;private set;}
        internal string Digest()=>Convert.ToHexString(hash.GetHashAndReset());
        public override bool CanRead=>false;
        public override bool CanSeek=>false;
        public override bool CanWrite=>true;
        public override long Length=>throw new NotSupportedException();
        public override long Position {get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long size)=>throw new NotSupportedException();
        public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override void Flush(){}
        public override void Write(byte[] buffer,int offset,int count)=>Write(buffer.AsSpan(offset,count));
        public override void Write(ReadOnlySpan<byte> bytes)
        {
            if(bytes.Length>1048576)throw new Exception("oversized window");
            hash.AppendData(bytes);
            Count+=bytes.Length;
            after?.Invoke(Count);
        }
        protected override void Dispose(bool disposing)
        {
            if(disposing)hash.Dispose();
            base.Dispose(disposing);
        }
    }

    static void VectorFailures(ChunkPageView blank)
    {
        using var reused=new MemoryStream();
        reused.WriteByte(9);
        reused.Position=0;
        Reject<ArgumentException>(()=>LabChunkVector.Export(blank,reused),"nonempty output");
        Require(reused.Length==1 && reused.ReadByte()==9,"existing output not truncated");
        using var readOnly=new MemoryStream([],false);
        Reject<ArgumentException>(()=>LabChunkVector.Export(blank,readOnly),"unwritable output");
        using var empty=new MemoryStream();
        Reject<OperationCanceledException>(()=>LabChunkVector.Export(blank,empty,new(true)),"pre-canceled");
        Require(empty.Length==0,"no header emitted after cancellation");

        using var stop=new CancellationTokenSource();
        using var canceled=new VectorCounter(n=>{if(n>=28)stop.Cancel();});
        Reject<OperationCanceledException>(()=>LabChunkVector.Export(blank,canceled,stop.Token),"cancel mid-record");
        Require(canceled.Count==28,"no payload after cancellation");
        using var fault=new VectorCounter(n=>{if(n>28)throw new IOException("simulated stream failure");});
        Reject<IOException>(()=>LabChunkVector.Export(blank,fault),"output fault");

        using var during=new CancellationTokenSource();
        using var slow=blank.Overlay(new Dictionary<int,byte[]>(),[new(2048,4096,(_,dest)=>
        {
            dest.Clear();
            during.Cancel();
            return dest.Length;
        })]);
        Reject<OperationCanceledException>(()=>LabChunkVector.Export(slow,empty,during.Token),"cancel during hole scan");
        Require(!slow.Failed && !blank.Failed,"between-read cancellation does not poison source");
        using var shortRead=blank.Overlay(new Dictionary<int,byte[]>(),
            [new(1024,4096,(_,dest)=>dest.Length-1)]);
        using var discarded=new VectorCounter();
        Reject<EndOfStreamException>(()=>LabChunkVector.Export(shortRead,discarded),"short source body");
        Require(shortRead.Failed && !blank.Failed,"fault remains local to that page view");

        const int limit=48<<20;
        using var dense=blank.Overlay(new Dictionary<int,byte[]>(),[new(512,limit,(_,dest)=>
        {
            dest.Fill(1);
            return dest.Length;
        })]);
        using var counter=new VectorCounter();
        Reject<InvalidDataException>(()=>LabChunkVector.Export(dense,counter),"48 MiB includes headers and trailer");
        Require(counter.Count<limit && counter.Count>=limit-1048576 && !dense.Failed,"bounded partial output");
    }
}
