using System.Security.Cryptography;
using System.Text;
using Apfs.Mount;
using Apfs.Reader;
using Message=Apfs.Reader.DrivePipe.Message;

namespace Apfs.Tests;

internal static partial class Suite
{
    // 仅在内存中往返实际管道消息。没有命名管道、子进程、真实盘符或 WinFsp 挂载。
    public static void DriveReceiptTests(string root)
    {
        static Message Wire(Message outbound,bool hasReceipt=false)
        {
            using var packet=new MemoryStream();
            DrivePipe.Send(packet,outbound,default).GetAwaiter().GetResult();
            string json=Encoding.UTF8.GetString(packet.ToArray().AsSpan(4));
            Require(json.Contains("\"WorkspaceSha256\"")==hasReceipt,"old wire shape when no negotiated receipt");
            packet.Position=0;
            return DrivePipe.Receive(packet,default).GetAwaiter().GetResult();
        }
        var status=new DriveStatus
        {
            SessionId=Guid.NewGuid(),HostPid=123,StartedUtc=DateTimeOffset.UtcNow,Letter='R',
            SourceKind="demo",SourceName="synthetic",ContainerId=Guid.NewGuid(),VolumeId=Guid.NewGuid(),
            VolumeName="synthetic",VolumeSerialNumber=11,VolumeXid=20,Partition=1,Checkpoint=22,
            ReadOnly=false,WorkspaceName="synthetic.apfswork"
        };
        var ro=status with{ReadOnly=true,WorkspaceName=null};
        var readOnlyRequest=Wire(DriveController.DetachRequest(ro));
        Require(readOnlyRequest is {Kind:"detach",Text:null} && readOnlyRequest.Status==ro &&
            readOnlyRequest.Id==ro.SessionId,"read-only protocol unchanged");
        var observed=new MountCounters();
        var early=ro.Sample(observed);
        Require(observed.TryOpen() && observed.TryBeginRead(),"final callback admission");
        observed.DenyData(MountDataDenial.FileRead);
        observed.Fail("synthetic callback failure");
        observed.EndRead();
        observed.Cleanup();
        Require(observed.TryDrain(),"drain after final callback");
        var late=early.Sample(observed);
        Require(late is {Errors:1,DeniedDataRequests:1,ActiveReads:0,OpenReadHandles:0} &&
            early.Errors==0 && early.DeniedDataRequests==0 &&
            Wire(new("detached",late.SessionId,Status:late)).Status==late &&
            DriveController.SameConnection(early,late),"last failure and denied request survive read-only detach protocol");
        Console.WriteLine("PASS  late read failure, denied request and original connection on detach");
        var oldRequest=Wire(new("detach",status.SessionId,Status:status));
        Require(oldRequest.Text!=DriveController.RequestWorkspaceReceipt,"old client never receives unknown fields");
        var request=Wire(DriveController.DetachRequest(status));
        Require(request is {Kind:"detach",Text:DriveController.RequestWorkspaceReceipt} &&
            request.Id==status.SessionId && request.Status==status,"new client negotiates optional receipt");
        Require(Wire(new("prepared",status.SessionId,Status:status)).Status==status,"unchanged prepare packet");
        Require(DriveController.ValidReceipt(status,true) && DriveController.ValidReceipt(ro,false),
            "old worker status without receipt remains compatible");

        string dir=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"scratch",
            "drive-receipt-"+Guid.NewGuid().ToString("N")))).FullName;
        string Sample(string name,ReadOnlySpan<byte> bytes=default)
        {
            string path=Path.Combine(dir,name+".apfswork");
            using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            file.Write(bytes);
            return path;
        }
        var host=new HostedDrive();
        Reject<IOException>(()=>host.FinishDetachAsync(status,true).GetAwaiter().GetResult(),"no receipt before drain");
        host.CloseAsync().GetAwaiter().GetResult();
        host.CloseAsync().GetAwaiter().GetResult();

        string path=Sample("drain"),id=new('a',64);
        var counters=new MountCounters();
        DriveStatus final;
        using(var file=new WorkspaceFile(path))
        using(var log=new WorkspaceLog(file,id,true))
        {
            log.StartFingerprint();
            file.BytesRead=0;
            var before=status.SampleWorkspace(counters,log,5000);
            Require(before is {WorkspaceGeneration:0,WorkspaceBytes:4096,WorkspaceSha256:null} &&
                Wire(new("state",before.SessionId,Status:before)).Status==before,"no query receipt");
            Reject<InvalidOperationException>(()=>ro.SampleWorkspace(counters,log,5000,true),"no read-only workspace receipt");
            Require(counters.TryOpen() && !counters.TryDrain(),"open handle blocks drain");
            log.Append([1,2,3]);
            log.Commit("new revision"u8);
            counters.Written(3);
            counters.Cleanup();
            Require(counters.TryDrain(),"idle barrier");
            var legacy=before.SampleWorkspace(counters,log,3000,false);
            Require(legacy is {WorkspaceGeneration:1,WorkspaceSha256:null} &&
                Wire(new("detached",legacy.SessionId,Status:legacy)).Status==legacy,"legacy detach response");
            final=before.SampleWorkspace(counters,log,3000,true);
            Require(final is {WorkspaceGeneration:1,WorkspaceSha256:{Length:64},WorkspaceFreeBytes:3000,
                Writes:1,BytesWritten:3,OpenReadHandles:0} && final.WorkspaceBytes==file.Length && file.BytesRead==0,
                "sample after final mutation without rereading log");
            var answer=Wire(new("detached",final.SessionId,Status:final),true);
            Require(answer.Status==final && answer.Id==status.SessionId &&
                DriveController.ValidReceipt(final,true),"final response round trip");
            Require(final.SampleWorkspace(counters,log,3000).WorkspaceSha256==null &&
                Wire(DriveController.DetachRequest(final)).Status==legacy,"prior hash not echoed or sampled on query");
        }
        var bytes=File.ReadAllBytes(path);
        Require(final.WorkspaceSha256==Convert.ToHexString(SHA256.HashData(bytes)),"receipt matches independently opened log");
        Require(!DriveController.ValidReceipt(final,false) &&
            !DriveController.ValidReceipt(final with{ReadOnly=true},true) &&
            !DriveController.ValidReceipt(final with{WorkspaceName=null},true) &&
            !DriveController.ValidReceipt(final with{WorkspaceSha256=new string('g',64)},true) &&
            !DriveController.ValidReceipt(final with{WorkspaceSha256="1234"},true) &&
            !DriveController.ValidReceipt(final with{WorkspaceGeneration=long.MaxValue},true) &&
            !DriveController.ValidReceipt(final with{WorkspaceBytes=4097},true),
            "reject misplaced or malformed receipt");
        string torn=Sample("torn",bytes.AsSpan(0,bytes.Length-1));
        using(var log=new WorkspaceLog(new WorkspaceFile(torn),id,false))
        {
            log.StartFingerprint();
            var sample=status with{RecoveredTailBytes=log.RecoveredTailBytes};
            Require(sample.RecoveredTailBytes>0 && sample.SampleWorkspace(counters,log,5000,true).WorkspaceSha256==null,
                "no receipt for uncommitted tail");
            log.Commit("resumed"u8);
            Require(sample.SampleWorkspace(counters,log,4000,true).WorkspaceSha256!=null,
                "receipt resumes only with a new complete seal");
        }
        Console.WriteLine("PASS drive receipts: offline negotiation, late revisions, no rescans, recovery, compatibility");
    }
}
