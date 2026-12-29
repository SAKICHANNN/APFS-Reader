using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class RecoveryNotice(Action<ScanProgress> notify):IProgress<ScanProgress>
    {
        public void Report(ScanProgress value)=>notify(value);
    }

    sealed class RecoveryScanInput(byte[] bytes,int maximum=int.MaxValue,CancellationTokenSource? stop=null):
        MemoryStream(bytes,false)
    {
        internal int Largest,Calls;
        public override int Read(Span<byte> target)
        {
            Calls++;
            Largest=Math.Max(Largest,target.Length);
            int used=base.Read(target[..Math.Min(maximum,target.Length)]);
            stop?.Cancel();
            return used;
        }
    }

    public static void DeviceRecoveryMemoryTests()
    {
        int before=count;
        const string source=@"Z:\fixture\source.apfswork",target=@"Z:\fixture\copy.apfswork";
        string hash=new('F',64);
        DeviceRecovery.CheckRequest(source,null,null,false);
        DeviceRecovery.CheckRequest(source,target,hash,true);
        foreach(string? bad in new[]{null,"",new string('0',64),new string('B',63),new string('x',64)})
            Reject<ArgumentException>(()=>DeviceRecovery.CheckRequest(source,target,bad,true),"mandatory original digest");
        Reject<ArgumentNullException>(()=>DeviceRecovery.CheckRequest(source,null,hash,true),"no automatic target");
        Reject<ArgumentException>(()=>DeviceRecovery.CheckRequest(source,target,hash,false),"preview only");
        Reject<IOException>(()=>DeviceRecovery.CheckRequest(source,source.ToUpperInvariant(),hash,true),"no in-place repair");
        Reject<IOException>(()=>DeviceRecovery.CheckRequest(source,target+".apfs",hash,true),"workspace suffix");
        Require(DeviceRecovery.Warning(0,0).Contains("尚无完整提交") && DeviceRecovery.Warning(5,0).Contains("无法证明") &&
            DeviceRecovery.Warning(5,100).Contains("100 字节"),"no rollback proof and explicit loss");

        // Exercise the structural scan separately from WorkspaceLog's own
        // on-handle authentication of the header and seal chain.
        const int page=4096;
        static byte[] Page(ReadOnlySpan<byte> tag,int number)
        {
            byte[] bytes=new byte[page];
            tag.CopyTo(bytes);
            tag.CopyTo(bytes.AsSpan(page-8));
            WriteInt64LittleEndian(bytes.AsSpan(8),number*page);
            return bytes;
        }
        static void Seal(byte[] data)=>SHA256.HashData(data.AsSpan(0,page-40),data.AsSpan(page-40,32));
        var header=Page("APFSLOG1"u8,0);
        Convert.FromHexString(hash).CopyTo(header,8);
        Seal(header);
        var metadata=new WorkspaceManifest(WorkspaceTree.FirstNew,[],[]).Encode();
        var snap=Page("SNAP0001"u8,1);
        metadata.CopyTo(snap,16);
        var seal=Page("COMMIT01"u8,2);
        WriteInt64LittleEndian(seal.AsSpan(16),1);
        header.AsSpan(page-40,32).CopyTo(seal.AsSpan(32));
        WriteInt32LittleEndian(seal.AsSpan(64),metadata.Length);
        SHA256.HashData(metadata,seal.AsSpan(68,32));
        Seal(seal);
        var block=Page("BLOCK001"u8,3);
        WriteInt32LittleEndian(block.AsSpan(16),3);
        "abc"u8.CopyTo(block.AsSpan(52));
        SHA256.HashData("abc"u8,block.AsSpan(20,32));
        byte[] clean=[..header,..snap,..seal];
        static string Sha(byte[] x)=>Convert.ToHexString(SHA256.HashData(x));
        (string Original,string Prefix) Scan(byte[] data,long generation=1,long keep=3*page,
            CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
        {
            using var file=new MemoryStream(data,false);
            return WorkspaceRecovery.ScanRecords(file,generation,keep,cancel,progress);
        }
        foreach(byte[] data in new byte[][]{clean,[..clean,..block[..53]],[..clean,..block]})
            Require(Scan(data)==(Sha(data),Sha(clean)),"entire original vs retained prefix");
        Reject<InvalidDataException>(()=>Scan(clean,2),"wrong generation");
        Reject<InvalidDataException>(()=>Scan(clean,1,2*page),"not a seal boundary");
        Reject<InvalidDataException>(()=>Scan(clean,1,4*page),"missing retained page");
        Reject<InvalidDataException>(()=>Scan([..clean,..seal[..87]]),"no partial commit fallback");
        Reject<InvalidDataException>(()=>Scan([..clean,1,2,3]),"unknown short tail");
        var altered=clean.ToArray();
        altered[page+24]^=1;
        Reject<InvalidDataException>(()=>Scan(altered),"metadata mismatch");
        // Multiple input windows and an incomplete final block. The retained
        // boundary is inside the first window, well before its physical end.
        var many=new byte[514*page+53];
        clean.CopyTo(many,0);
        for(int i=3;i<=514;i++)
        {
            WriteInt64LittleEndian(block.AsSpan(8),i*page);
            block.AsSpan(0,i==514?53:page).CopyTo(many.AsSpan(i*page));
        }
        var expected=(Sha(many),Sha(clean));
        (string,string) ReviewMemory(RecoveryScanInput input,CancellationToken token=default)=>
            WorkspaceRecovery.ScanRecords(input,1,clean.Length,token,null);
        using(var measured=new RecoveryScanInput(many))
        {
            Require(ReviewMemory(measured)==expected,"original and retained hashes across scan windows");
            Console.WriteLine($"Recovery scan  {measured.Calls} reads, max {measured.Largest}, {measured.Position} bytes");
            Require(measured.Calls==3 && measured.Largest==1<<20 && measured.Position==many.Length,
                "bound physical reads and consume the partial final page exactly");
        }
        using(var shortReads=new RecoveryScanInput(many,8191))
            Require(ReviewMemory(shortReads)==expected,"short reads can split any logical page");
        using(var stopRead=new CancellationTokenSource())
        using(var stopped=new RecoveryScanInput(many,71,stopRead))
        {
            Reject<OperationCanceledException>(()=>ReviewMemory(stopped,stopRead.Token),"cancel during short read");
            Require(stopped.Calls==1,"do not drain the rest of a cancelled input window");
        }
        using(var empty=new RecoveryScanInput(many,0))
            Reject<EndOfStreamException>(()=>ReviewMemory(empty),"no progress must stop a window");
        foreach(int pos in new[]{(1<<20)-1,(1<<20)+52,(2<<20)+20,many.Length-53})
        {
            var damaged=many.ToArray();
            damaged[pos]^=0x20;
            Reject<InvalidDataException>(()=>Scan(damaged),"invalid record near a read boundary");
        }
        // Incomplete payload bytes are only covered by the original digest.
        var incomplete=many.ToArray();
        incomplete[^1]^=1;
        Require(Scan(incomplete)==(Sha(incomplete),Sha(clean)),"an incomplete write is never in the saved prefix");
        block[52]^=1;
        Reject<InvalidDataException>(()=>Scan([..clean,..block]),"corrupted uncommitted payload");
        using var stop=new CancellationTokenSource();
        Reject<OperationCanceledException>(()=>Scan(clean,cancel:stop.Token,
            progress:new RecoveryNotice(_=>stop.Cancel())),"cancel on final scan callback");
        Console.WriteLine($"PASS  {count-before} memory-only device recovery checks");
    }

    // Dedicated Windows integration only. Keep the existing private-root gate
    // and use an in-memory partition rather than a discovery scan or helper.
    public static void DeviceRecoveryTests()
    {
        int before=count;
        string dir=PrivatePartitionFolder();
        string At(string name)=>Path.Combine(dir,name+".apfswork");
        string index=Path.Combine(dir,"check.apfsidx");
        var target=MockDevice();
        DiscoveryReport Inventory()=>new([target],[]);
        var origin=LabCycleOrigin.Fixture(4);
        const ulong T=FreshTime;
        byte[] image=LabCycle.StartVolume(origin,[new(16,2,"base.bin",[7],T,T,T,T)]).Snapshot(LabCycleStage.Clean);
        string sha=Convert.ToHexString(SHA256.HashData(image));
        using var power=DevicePower.ForCheck(out _);
        using var channel=new SessionChannel(image);
        using var raw=PartitionSource.ForPowerCheck(channel,target,power);
        using var session=Session.FinishPhysical(raw);
        var recorded=session.CreatePartitionIndex(origin.Volume,index,sha,Inventory);
        var lease=session.RestorePartitionIndex(origin.Volume,index,recorded.IndexSha256,Inventory);
        var view=session.Inspect(session.Layout.Single());
        var tree=session.Read(view.Selection.Volumes.Single());
        string empty=At("empty"),clean=At("clean"),tail=At("tail"),copy=At("copy"),blocked=At("blocked");
        Reject<InvalidOperationException>(()=>DeviceRecovery.Preview(session,lease,empty),"space review required");
        Require(session.CheckSpace().Consistent,"healthy synthetic partition");
        string identity=session.IndexedWorkspaceIdentity(lease);
        using(var held=WorkspaceFileGuard.OpenAwayFrom(empty,true,lease.Exclusion))
        using(var log=new WorkspaceLog(held.Stream,identity,true))Require(log.Generation==0,"new header");
        var zero=DeviceRecovery.Preview(session,lease,empty);
        Require(zero.Generation==0 && zero.SourceBytes==4096 && zero.TargetBytes==4096 && zero.Blocks==0,"zero commits");
        Reject<InvalidDataException>(()=>DeviceRecovery.Recover(session,lease,empty,blocked,zero.SourceSha256),
            "no copy of header alone");
        using(var held=WorkspaceFileGuard.OpenAwayFrom(tail,true,lease.Exclusion))
        using(var log=new WorkspaceLog(held.Stream,identity,true))
        {
            var overlay=new WorkspaceTree(tree,log,held.AvailableBytes);
            var file=overlay.Create(@"\draft.bin",false,WorkspaceTree.Normal);
            overlay.Write(file,0,[2,3,4]);
            log.Append("uncommitted"u8);
        }
        var bytes=File.ReadAllBytes(tail);
        var preview=DeviceRecovery.Preview(session,lease,tail,clean);
        Require(!File.Exists(clean) && preview.RecoveredTailBytes==4096 && preview.Generation==2 &&
            preview.SourceSha256==Convert.ToHexString(SHA256.HashData(bytes)) && preview.SourceSha256!=preview.TargetSha256,
            "preview creates nothing and covers the tail");
        Reject<InvalidDataException>(()=>DeviceRecovery.Recover(session,lease,tail,blocked,preview.TargetSha256),
            "prefix hash cannot authorize full source");
        using(var held=WorkspaceFileGuard.ExamineAwayFrom(tail,lease.Exclusion))
        {
            Require(!held.Stream.CanWrite,"original read-only");
            Reject<IOException>(()=>DeviceRecovery.Preview(session,lease,tail),"exclusive original");
        }
        Require(DeviceRecovery.Recover(session,lease,tail,clean,preview.SourceSha256)==preview &&
            File.ReadAllBytes(clean).AsSpan().SequenceEqual(bytes.AsSpan(0,(int)preview.TargetBytes)),"exact sealed prefix");
        var full=DeviceRecovery.Preview(session,lease,clean);
        Require(full.SourceSha256==full.TargetSha256 && full.SourceSha256==preview.TargetSha256 &&
            full.RecoveredTailBytes==0 && full.Warning.Contains("回退"),"missing receipt does not prove freshness");
        Require(DeviceRecovery.Recover(session,lease,clean,copy,full.SourceSha256)==full &&
            File.ReadAllBytes(clean).SequenceEqual(File.ReadAllBytes(copy)),"clean copy without rewriting the log");
        Reject<IOException>(()=>DeviceRecovery.Recover(session,lease,clean,copy,full.SourceSha256),"no overwrite");
        using var cancel=new CancellationTokenSource();
        var last=new RecoveryNotice(p=>{if(p.Step.StartsWith("准备发布",StringComparison.Ordinal))cancel.Cancel();});
        Reject<OperationCanceledException>(()=>DeviceRecovery.Recover(session,lease,tail,blocked,preview.SourceSha256,
            cancel.Token,last),"late cancellation retains only a partial");
        Require(!File.Exists(blocked) && Directory.EnumerateFiles(dir,"*.partial").Count()==1 &&
            File.ReadAllBytes(tail).SequenceEqual(bytes) && Convert.ToHexString(SHA256.HashData(image))==sha,
            "original and partition retained");
        Console.WriteLine($"PASS  {count-before} indexed device recovery checks");
    }
}
