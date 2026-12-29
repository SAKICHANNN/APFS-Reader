using System.Security.Cryptography;
using Apfs.Device;
using Apfs.Reader;
using Guard=Apfs.Reader.WorkspaceFileGuard;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class IndexBuffer:MemoryStream
    {
        internal Action? OnRead,OnFlush;
        internal int Flushes,Reads;
        public override void Flush(){Flushes++;OnFlush?.Invoke();base.Flush();}
        public override int Read(Span<byte> buffer)
        {
            if(Flushes==0)throw new Exception("readback before flush");
            Reads++;
            OnRead?.Invoke();
            return base.Read(buffer);
        }
    }

    public static void PartitionIndexFileTests()
    {
        int before=count,published=0;
        const long M=1L<<20,Limit=16L<<40,Size=(1L<<35)+512;
        Require(PartitionIndexFile.ExpectedBytes(1)==128 && PartitionIndexFile.ExpectedBytes(M)==128 &&
            PartitionIndexFile.ExpectedBytes(M+1)==160 && PartitionIndexFile.ExpectedBytes(Limit)==536870912L+96,
            "rounded leaf count and maximum length");
        foreach(long bad in new[]{long.MinValue,-1,0,Limit+1,long.MaxValue})
            Reject<ArgumentOutOfRangeException>(()=>PartitionIndexFile.ExpectedBytes(bad),"invalid partition size");
        const string index=@"Z:\synthetic\data.apfsidx";
        Require(Guard.CheckIndexPath(index) is ["synthetic","data.apfsidx"],"literal index suffix");
        foreach(string path in new[]{@"relative.apfsidx",@"Z:\.apfsidx",@"Z:\file.apfs",@"Z:\file.apfswork",
            index+".partial",index+":stream",@"Z:\..\a.apfsidx",@"\\host\share\a.apfsidx",@"Z:\a.sparsebundle\b.apfsidx"})
            Reject<IOException>(()=>Guard.CheckIndexPath(path),"index path rejected");
        Reject<IOException>(()=>Guard.CheckPath(index),"not a workspace");
        Reject<IOException>(()=>Guard.CheckImagePath(index),"not an image");
        Require(Guard.CheckPath(index+"x.apfswork").Length==2 && Guard.CheckImagePath(index+"x.apfs").Length==2,
            "original suffix checks unchanged");
        Reject<ArgumentNullException>(()=>Guard.OpenIndexAwayFrom(index,Size,null!),"source required for opening");
        Reject<ArgumentNullException>(()=>Guard.StageIndexAwayFrom(index,Size,null!),"source required for staging");
        var selected=new Target(1,2,"fixture","USB",512,Size+4*M,M,Size,Guid.NewGuid(),Guid.NewGuid())
            {HardwareToken=Discovery.Token("fixture","fixture")};
        var source=new Guard.SourceExclusion(selected,()=>[selected]);
        Reject<IOException>(()=>Guard.StageIndexAwayFrom(index,Size+512,source),"wrong size before any path lookup");
        var map=new Guard.Mapping(45,3,1,Guid.NewGuid(),17,M,2*M,512);
        var proof=new Guard.DestinationProof(source,()=>map);
        byte[] content=new byte[PartitionIndexFile.ExpectedBytes(Size)];
        new Random(491).NextBytes(content);
        string sha=Convert.ToHexString(SHA256.HashData(content));
        PartitionIndexFile Stage(IndexBuffer file,Action<CancellationToken>? rename=null)=>
            new(file,Size,proof,rename??(_=>published++));
        var raw=new IndexBuffer();
        using(var stage=Stage(raw))
        {
            var writer=stage.Stream;
            writer.Write(content);
            writer.Flush();
            writer.Position=13;
            raw.OnRead=()=>Reject<InvalidOperationException>(()=>writer.WriteByte(7),"no reentrant writes");
            stage.Publish(sha.ToLowerInvariant());
            Require(raw.Flushes==2 && raw.Reads==2 && published==1 && !writer.CanWrite && writer.Position==0,
                "independent flush then bounded full readback");
            raw.OnRead=null;
            Require(writer.ReadByte()==content[0],"same stream remains readable");
            Reject<NotSupportedException>(()=>writer.SetLength(0),"cannot truncate sealed index");
            Reject<NotSupportedException>(()=>writer.WriteByte(0),"cannot mutate sealed index");
            Reject<NotSupportedException>(()=>stage.Publish(sha),"single publication");
        }
        Require(!raw.CanRead,"owner closes underlying stream");
        using(var input=new PartitionIndexFile(new MemoryStream(content,false),Size,proof,null))
        {
            Require(input.CanRead && input.CanSeek && !input.CanWrite && input.PartialPath.Length==0,"read-only reopen");
            input.Seek(-1,SeekOrigin.End);
            Require(input.ReadByte()==content[^1],"can read trailer");
            Reject<NotSupportedException>(()=>input.Publish(sha),"reader cannot publish");
            Reject<NotSupportedException>(()=>input.WriteByte(1),"reader cannot write");
        }
        foreach(int delta in new[]{-1,1})
        {
            using var wrong=new MemoryStream(new byte[content.Length+delta],false);
            Reject<IOException>(()=>new PartitionIndexFile(wrong,Size,proof,null),"exact reopen length");
        }
        using(var shortStage=Stage(new()))
        {
            shortStage.Write(content.AsSpan(1));
            Reject<InvalidDataException>(()=>shortStage.Publish(sha),"short index");
        }
        using(var over=Stage(new()))
        {
            over.Write(content);
            Reject<IOException>(()=>over.WriteByte(1),"prevent oversized write");
            Reject<InvalidOperationException>(()=>over.Publish(sha),"failed write poisons publication");
        }
        foreach(string bad in new[]{"",new string('!',64),new string('0',64)})
        {
            var data=new IndexBuffer();
            using var failed=Stage(data);
            failed.Write(content);
            Reject<InvalidDataException>(()=>failed.Publish(bad),"invalid or mismatched digest");
            Reject<InvalidOperationException>(()=>failed.Publish(sha),"digest failure cannot be retried");
            Require(data.ToArray().AsSpan().SequenceEqual(content),"failed bytes retained");
        }
        using(var flush=Stage(new(){OnFlush=()=>throw new IOException("flush failed")}))
        {
            flush.Write(content);
            Reject<IOException>(()=>flush.Publish(sha),"flush failure");
        }
        using(var cts=new CancellationTokenSource())
        using(var cancelled=Stage(new(){OnRead=cts.Cancel}))
        {
            cancelled.Write(content);
            Reject<OperationCanceledException>(()=>cancelled.Publish(sha,cts.Token),"cancel during readback");
        }
        using(var exists=Stage(new(),_=>throw new IOException("target exists")))
        {
            exists.Write(content);
            Reject<IOException>(()=>exists.Publish(sha),"non-replacing rename failed");
            Reject<InvalidOperationException>(()=>exists.Publish(sha),"no retry after failed rename");
        }
        using(var cts=new CancellationTokenSource())
        {
            bool read=false;
            var finalCheck=new Guard.DestinationProof(source,()=>{if(read)cts.Cancel();return map;});
            using var cancelled=new PartitionIndexFile(new IndexBuffer{OnRead=()=>read=true},Size,finalCheck,_=>published++);
            cancelled.Write(content);
            Reject<OperationCanceledException>(()=>cancelled.Publish(sha,cts.Token),"cancel during final identity check");
        }
        using(var last=Stage(new(),_=>
        {
            map=map with{Disk=selected.DiskNumber};
            Guard.AtWriteBoundary(proof,()=>++published);
        }))
        {
            last.Write(content);
            Reject<IOException>(()=>last.Publish(sha),"mapping changes at the final rename boundary");
        }
        map=map with{Disk=3};
        using(var moved=Stage(new(){OnRead=()=>map=map with{Disk=selected.DiskNumber}}))
        {
            moved.Write(content);
            Reject<IOException>(()=>moved.Publish(sha),"source disk appears before rename");
        }
        Require(published==1,"only fully verified independent publication");
        Console.WriteLine($"PASS  {count-before} memory-only partition index file checks");
    }
}
