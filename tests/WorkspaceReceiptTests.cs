using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceReceiptTests(string root)
    {
        string dir=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"scratch",
            "receipt-"+Guid.NewGuid().ToString("N")))).FullName;
        string At(string name)=>Path.Combine(dir,name+".apfswork");
        string Save(string name,ReadOnlySpan<byte> bytes)
        {
            string path=At(name);
            using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            stream.Write(bytes);
            return path;
        }
        static string Sha(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
        string id=Sha("synthetic image and directory"u8.ToArray());
        string zero=At("header");
        WorkspaceReceipt clean;
        using(var pin=WorkspaceFileGuard.Open(zero,true))
        using(var log=new WorkspaceLog(pin.Stream,id,true))
        {
            pin.Stream.Position=13;
            clean=WorkspaceReceipt.Capture(log,pin.Stream,id.ToLowerInvariant());
            Require(clean is {Generation:0,Bytes:4096} && clean.SourceId==id && pin.Stream.Position==13,
                "clean initialized log with no edits");
        }
        Require(clean.Sha256==Sha(File.ReadAllBytes(zero)),"header included in digest");

        // 首块在第二代被覆盖，物理历史仍在。其余块完全相同，清单足够大以生成差量。
        var names=Enumerable.Range(3,12).Select(n=>new WorkspaceName((ulong)n,1,new string('项',193)+n,false,false)).ToArray();
        var data=new byte[18*65536+71];
        new Random(578).NextBytes(data);
        byte[] Manifest(WorkspaceData file)=>new WorkspaceManifest(1UL<<63,names,
            [new WorkspaceContent(2,32,1,2,3,4,file)]).Encode();
        (WorkspaceReceipt Receipt,WorkspaceReceipt First) Make(string name,byte old,byte current)
        {
            using var pin=WorkspaceFileGuard.Open(At(name),true);
            using var log=new WorkspaceLog(pin.Stream,id,true);
            data[0]=old;
            var file=WorkspaceData.Original(0).Write(log,null,0,data);
            log.Commit(Manifest(file));
            var first=WorkspaceReceipt.Capture(log,pin.Stream,id);
            file=file.Write(log,null,0,[current]);
            log.Commit(Manifest(file));
            var second=WorkspaceReceipt.Capture(log,pin.Stream,id);
            Require(first.Generation==1 && second.Generation==2 && first.Bytes<second.Bytes &&
                second.Bytes==log.FileBytes && second.SourceId==id,"generation and length on live handle");
            return (second,first);
        }
        var (receipt,previous)=Make("original",4,5);
        var (other,_)=Make("other",4,6);
        var (history,_)=Make("history",9,5);
        byte[] original=File.ReadAllBytes(At("original"));
        Require(original.AsSpan(^8).SequenceEqual("COMMIT02"u8) && receipt.Sha256==Sha(original) &&
            receipt.Bytes==original.Length && receipt.Generation==other.Generation && other.Bytes==receipt.Bytes &&
            receipt.Sha256!=other.Sha256 && history.Sha256!=receipt.Sha256,"full digest distinguishes same-size revisions");
        using(var pin=WorkspaceFileGuard.Open(At("original"),false))
        using(var log=new WorkspaceLog(pin.Stream,id,false))
        using(var second=WorkspaceFileGuard.Open(At("history"),false))
        using(var different=new WorkspaceLog(second.Stream,id,false))
        {
            Require(log.Metadata!.AsSpan().SequenceEqual(different.Metadata),"same latest state with different prior history");
            pin.Stream.Position=21;
            second.Stream.Position=31;
            Require(log.Owns(pin.Stream) && !log.Owns(second.Stream),"physical stream pairing");
            Reject<InvalidOperationException>(()=>WorkspaceReceipt.Capture(log,second.Stream,id),"no mixed handles");
            Require(pin.Stream.Position==21 && second.Stream.Position==31,"mismatch checked before reads");
            Reject<InvalidDataException>(()=>WorkspaceReceipt.Capture(different,second.Stream,id,receipt.Sha256),
                "same live content, different physical history");
            Reject<InvalidDataException>(()=>WorkspaceReceipt.Capture(log,pin.Stream,id,other.Sha256),
                "another workspace at same generation and source");
            Reject<InvalidDataException>(()=>WorkspaceReceipt.Capture(log,pin.Stream,new string('e',64)),"different source");
            foreach(string value in new[]{"",id[1..],id+"0"," "+id[1..],new string('Ｆ',64),new string('z',64)})
            {
                Reject<InvalidDataException>(()=>WorkspaceReceipt.Capture(log,pin.Stream,id,value),"strict expected digest");
                Reject<InvalidDataException>(()=>WorkspaceReceipt.Capture(log,pin.Stream,value),"strict source id");
            }
            Require(!log.Faulted && pin.Stream.Position==21 && second.Stream.Position==31,"mismatch does not move or close source");
            List<ScanProgress> reports=[];
            var check=WorkspaceReceipt.Capture(log,pin.Stream,id.ToLowerInvariant(),receipt.Sha256.ToLowerInvariant(),
                progress:new OnLocalProgress(p=>{reports.Add(p);pin.Stream.Position=17;}));
            Require(check==receipt && pin.Stream.Position==21 && reports[0].Count==0 &&
                reports.Any(p=>p.Count>0 && p.Count<receipt.Bytes) && reports[^1].Count==receipt.Bytes &&
                reports.All(p=>p.Total==receipt.Bytes),"case-insensitive compare, deterministic bounded reads and position");
            foreach(int phase in new[]{0,1,2})
            {
                using var stop=new CancellationTokenSource();
                if(phase==0)stop.Cancel();
                var progress=new OnLocalProgress(p=>
                {
                    if(phase==1 && p.Count>0 && p.Count<p.Total || phase==2 && p.Count==p.Total)stop.Cancel();
                });
                Reject<OperationCanceledException>(()=>WorkspaceReceipt.Capture(log,pin.Stream,id,
                    cancel:stop.Token,progress:progress),"cancellation before, during or after byte scan");
                Require(pin.Stream.Position==21 && !log.Faulted,"cancel keeps stream and cursor");
            }
            Require(WorkspaceReceipt.Capture(log,pin.Stream,id)==receipt,"reusable after cancellation");
        }
        string shorter=Save("rollback",original.AsSpan(0,(int)previous.Bytes));
        using(var pin=WorkspaceFileGuard.Open(shorter,false))
        using(var log=new WorkspaceLog(pin.Stream,id,false))
        {
            Require(WorkspaceReceipt.Capture(log,pin.Stream,id)==previous,"valid old prefix without an external expectation");
            Reject<InvalidDataException>(()=>WorkspaceReceipt.Capture(log,pin.Stream,id,receipt.Sha256),
                "external receipt detects rollback to a valid complete prefix");
        }
        foreach(string path in new[]{Save("torn",original.AsSpan(0,original.Length-7)),Save("tail",[..original,5])})
        {
            using var pin=WorkspaceFileGuard.Open(path,false);
            using var log=new WorkspaceLog(pin.Stream,id,false);
            Require(log.RecoveredTailBytes>0,"recoverable tail fixture");
            Reject<InvalidDataException>(()=>WorkspaceReceipt.Capture(log,pin.Stream,id),"recovery not implicit");
        }
        using(var pin=WorkspaceFileGuard.Open(At("pending"),true))
        using(var log=new WorkspaceLog(pin.Stream,id,true))
        {
            log.Append([3]);
            pin.Stream.Position=37;
            Reject<InvalidDataException>(()=>WorkspaceReceipt.Capture(log,pin.Stream,id),"pending writes on same open");
            Require(pin.Stream.Position==37 && log.Faulted,"verification failure restores cursor");
        }
        using(var pin=WorkspaceFileGuard.Open(At("changed"),true))
        using(var log=new WorkspaceLog(pin.Stream,id,true))
        {
            pin.Stream.Position=42;
            var mutation=new OnLocalProgress(p=>{if(p.Count==p.Total)log.Commit(Manifest(WorkspaceData.Original(0)));});
            Reject<IOException>(()=>WorkspaceReceipt.Capture(log,pin.Stream,id,progress:mutation),"new generation at last callback");
            Require(pin.Stream.Position==42 && log.Generation==1,"no stale success after reentrant commit");
        }
        foreach(long offset in new[]{0,8,original.Length-40L})
        {
            using var file=new RepackFile(At("original"));
            using var log=new WorkspaceLog(file,id,false);
            file.Flip=offset;
            file.Position=101;
            Reject<InvalidDataException>(()=>WorkspaceReceipt.Capture(log,file,id),"recheck magic, binding and final seal");
            Require(file.Position==101 && log.Faulted,"invalid physical log locks verification");
        }
        using(var file=new WorkspaceFile(At("original")))
        using(var log=new WorkspaceLog(file,id,false))
        {
            file.Position=111;
            var failure=new OnLocalProgress(p=>{if(p.Count==0)file.FailRead=true;});
            Reject<IOException>(()=>WorkspaceReceipt.Capture(log,file,id,progress:failure),"byte scan cannot ignore read errors");
            Require(file.Position==111 && file.CanRead,"failed scan restores external cursor");
        }
        Require(File.ReadAllBytes(At("original")).AsSpan().SequenceEqual(original),"receipts never write to original");
        Console.WriteLine("PASS workspace receipt: exact identity, history, same-generation mismatch, rollback, cancellation");
    }
}
