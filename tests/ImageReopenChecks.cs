using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;
using Message=Apfs.Reader.DrivePipe.Message;

namespace Apfs.Tests;

internal static partial class Suite
{
    // File-backed journal and the real message codec. No host, drive
    // letter, device discovery or Windows mount operation is started.
    public static void ImageReopenChecks()
    {
        int before=count;
        using var art=new InputPath(Path.GetFullPath("artifacts"));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
        using var folder=new InputPath(CycleCases.CreateWorkspaceDirectory());
        string PathOf(string name)=>Path.Combine(folder.Folder,name);
        string path=PathOf("current.apfswork"),id=new('A',64);
        static string Sha(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
        static void NewFile(string path,ReadOnlySpan<byte> bytes)
        {
            using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            file.Write(bytes);
        }
        NewFile(path,[]);
        using(var log=new WorkspaceLog(new WorkspaceFile(path),id,true))
        {
            log.Commit("old"u8);
            log.VerifyCommitted();
        }
        var first=File.ReadAllBytes(path);
        using(var log=new WorkspaceLog(new WorkspaceFile(path),id,false))
        {
            log.Append(new byte[65536]);
            log.Commit("current"u8);
            log.VerifyCommitted();
        }
        byte[] current=File.ReadAllBytes(path);
        string expected=Sha(current);
        Require(current.AsSpan().StartsWith(first) && Sha(first)!=expected,"earlier complete prefix");
        void Check(string name,byte[] data,string? pin,bool allowed)
        {
            string target=PathOf(name+".apfswork");
            NewFile(target,data);
            using(var file=new WorkspaceFile(target))
            using(var log=new WorkspaceLog(file,id,false))
            {
                file.BytesRead=0;
                string? Observe()=>ImageWorkspaceOpen.Observe(log,pin,default);
                if(allowed)
                {
                    string? proof=Observe();
                    Require(proof==pin && log.Fingerprint==Sha(data),"same opening and running digest");
                }
                else Reject<InvalidDataException>(()=>Observe(),"stale or incomplete "+name);
                Require(file.BytesRead==data.Length,"one full fingerprint pass");
            }
            Require(data.AsSpan().SequenceEqual(File.ReadAllBytes(target)),"untouched input "+name);
        }
        Check("matching",current,expected,true);
        Check("declined",first,expected,false);
        Check("newer",current,Sha(first),false);
        // An unreferenced block is outside the latest manifest. Opening
        // on the seal chain alone would accept this same-length change.
        var changed=(byte[])current.Clone();
        changed[first.Length+128]^=1;
        Check("same-length",changed,expected,false);
        Check("ordinary",first,null,true);
        var torn=current[..^1];
        Check("incomplete",torn,Sha(torn),false);
        using(var log=new WorkspaceLog(new WorkspaceFile(path),id,false))
        {
            Reject<OperationCanceledException>(()=>ImageWorkspaceOpen.Observe(log,expected,new(true)),"cancel");
            Require(log.Fingerprint==null,"no claim after cancellation");
            var observed=ImageWorkspaceOpen.Observe(log,expected,default);
            log.Commit("later"u8);
            Require(observed==expected && observed!=log.Fingerprint,"opening proof is not a closing receipt");
        }

        static Message Wire(Message value)
        {
            using var buffer=new MemoryStream();
            DrivePipe.Send(buffer,value,default).GetAwaiter().GetResult();
            buffer.Position=0;
            return DrivePipe.Receive(buffer,default).GetAwaiter().GetResult();
        }
        Guid nonce=Guid.NewGuid();
        var request=new DriveRequest{Images=[PathOf("Base.apfs")],Workspace=path};
        var start=Wire(ImageWorkspaceOpen.Begin(nonce,request,false,expected.ToLowerInvariant()));
        var decoded=ImageWorkspaceOpen.Parse(start,nonce,out var digest);
        Require(digest==expected && decoded.CheckSpace && decoded.Workspace==path &&
            decoded.Images.SequenceEqual(request.Images),"retain checked image request");
        var basic=Wire(ImageWorkspaceOpen.Begin(nonce,request,false,null));
        var readOnly=Wire(ImageWorkspaceOpen.Begin(nonce,request with{Workspace=null},true,null));
        Require(readOnly.Kind=="open-current" && readOnly.Text==null &&
            ImageWorkspaceOpen.Parse(readOnly,nonce,out var none).Workspace==null && none==null,"read-only unchanged");
        Require(basic.Kind=="start" && basic.Text==null &&
            ImageWorkspaceOpen.Parse(basic,nonce,out var ignored).Workspace==path && ignored==null,"unchanged start");
        Reject<ArgumentException>(()=>ImageWorkspaceOpen.Begin(nonce,request,true,expected),"volume chooser");
        foreach(string bad in new[]{expected[..63],expected+"a",new string('0',64),new string('G',64)})
            Reject<ArgumentException>(()=>ImageWorkspaceOpen.Parse(start with{Text=bad},nonce,out _),"invalid digest");
        foreach(var bad in new[]{start with{Kind="start"},start with{Text=null},start with{Kind="open-current"},
            start with{Id=Guid.NewGuid()},start with{Selected=1},start with{Key=[1]}})
            Reject<InvalidDataException>(()=>ImageWorkspaceOpen.Parse(bad,nonce,out _),"conflicting start flags");
        foreach(var invalid in new[]{request with{Demo=true,Images=[]},request with{CreateWorkspace=true},
            request with{Workspace=null},request with{NativeTarget=PathOf("new.apfs")},
            request with{Images=[..request.Images,PathOf("second.img")]},request with{ExpectedWorkspace=expected},
            request with{PartitionIndex=PathOf("test.apfsidx")},request with{ResourceStreams=true},
            request with{Snapshot=22},request with{AllowPartial=true}})
            Reject<ArgumentException>(()=>ImageWorkspaceOpen.Normalize(invalid,expected),"wrong workspace mode");

        var status=new DriveStatus
        {
            SessionId=Guid.NewGuid(),HostPid=123,StartedUtc=DateTimeOffset.UtcNow,Letter='R',
            SourceKind="image",SourceName="Base.apfs",ContainerId=Guid.NewGuid(),VolumeId=Guid.NewGuid(),
            VolumeName="Studio",VolumeSerialNumber=11,VolumeXid=20,Partition=1,Checkpoint=22,
            ReadOnly=false,WorkspaceName="current.apfswork"
        };
        var ready=Wire(new("prepared",status.SessionId,Status:status,Text:expected));
        Require(ImageWorkspaceOpen.Confirmed(ready,expected) && !ImageWorkspaceOpen.Confirmed(ready,null) &&
            ImageWorkspaceOpen.Confirmed(ready with{Text=null},null),"only the requested mode");
        foreach(var bad in new[]{ready with{Text=Sha(first)},ready with{Text=null},ready with{Id=Guid.Empty},
            ready with{Kind="progress"},ready with{Request=request},ready with{Status=status with{RecoveredTailBytes=1}},
            ready with{Status=status with{ReadOnly=true}},ready with{Status=status with{SourceKind="device"}},
            ready with{Status=status with{WorkspaceSha256=expected}}})
            Require(!ImageWorkspaceOpen.Confirmed(bad,expected),"no commit on a missing or unrelated acknowledgment");
        Console.WriteLine($"PASS  {count-before} workspace reopen checks, clean prefix rollback and one fingerprint pass");
    }
}
