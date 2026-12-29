using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Apfs.Mount;
using Apfs.Reader;
using static Apfs.Reader.DriveController;
using static Apfs.Reader.DrivePipe;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Duplex transcript using the real length-prefixed JSON codec. Neither
    // endpoint needs a named pipe, a mounted drive or a running worker.
    sealed class SaveScript(params Message[] replies):MemoryStream
    {
        static MemoryStream Encode(Message[] messages)
        {
            var data=new MemoryStream();
            foreach(var m in messages)Send(data,m,default).GetAwaiter().GetResult();
            data.Position=0;
            return data;
        }
        readonly MemoryStream incoming=Encode(replies);
        internal Action? AfterReplies {get;init;}
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)
        {
            var read=incoming.ReadAsync(buffer,token);
            if(incoming.Position==incoming.Length)AfterReplies?.Invoke();
            return read;
        }
        internal Message[] ReadCommands()
        {
            using var stream=new MemoryStream(ToArray());
            var commands=new List<Message>();
            while(stream.Position!=stream.Length)
                commands.Add(Receive(stream,default).GetAwaiter().GetResult());
            return [..commands];
        }
        protected override void Dispose(bool disposing)
        {
            if(disposing)incoming.Dispose();
            base.Dispose(disposing);
        }
    }

    public static void DriveSaveTests(string root)
    {
        int start=count;
        string dir=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"scratch",
            "save-session-"+Guid.NewGuid().ToString("N")))).FullName;
        string image=Path.Combine(dir,"新卷.apfs"),work=Path.Combine(dir,"改动.apfswork");
        var seed=NativeImages.Create(image,4,"新卷");
        Guid id=Guid.NewGuid();
        var state=new DriveStatus
        {
            Letter='T',HostPid=4567,SessionId=id,StartedUtc=DateTimeOffset.UtcNow,VolumeSerialNumber=123,
            SourceKind="image",SourceName=Path.GetFileName(image),VolumeId=seed.VolumeId,VolumeName=seed.Label,
            VolumeXid=1,Checkpoint=1,Partition=1,ContainerId=seed.ContainerId,Capacity=seed.Bytes,ReadOnly=false,
            WorkspaceName=Path.GetFileName(work),WorkspaceBytes=4096
        };
        string planned=Path.Combine(dir,"另存.apfs");
        Require(NativeImages.CanDetachAndSave(state) &&
            !NativeImages.CanDetachAndSave(state with{ReadOnly=true}) &&
            !NativeImages.CanDetachAndSave(state with{SourceKind="device"}) &&
            !NativeImages.CanDetachAndSave(state with{RecoveredTailBytes=123}),"expose eligible editable drives only");
        WorkspaceFileGuard.PreviewImage(planned,state.Capacity);
        Require(!File.Exists(planned) && Directory.GetFiles(dir).Length==1,"preflight creates no files");
        Reject<IOException>(()=>WorkspaceFileGuard.PreviewImage(image,state.Capacity),"existing target");
        Reject<IOException>(()=>NativeImages.PrepareSaveAsync(state with{ReadOnly=true},planned)
            .GetAwaiter().GetResult(),"readonly before negotiation");
        Reject<ArgumentOutOfRangeException>(()=>NativeImages.PrepareSaveAsync(state,planned,22)
            .GetAwaiter().GetResult(),"unsupported size before negotiation");
        Reject<OperationCanceledException>(()=>NativeImages.PrepareSaveAsync(state,planned,null,new(true))
            .GetAwaiter().GetResult(),"cancel before negotiation");
        var request=new Message(SavePrepare,id,Status:state);
        Message ready,answer;
        DriveStatus final;
        using(var session=Session.Image(image))
        {
            var view=session.Inspect(session.Layout.Single());
            var catalog=session.Read(view.Selection.Volumes.Single());
            session.CheckSpace();
            string identity=session.WorkspaceIdentity();
            using var pin=WorkspaceFileGuard.Open(work,true);
            using var log=new WorkspaceLog(pin.Stream,identity,true);
            var tree=new WorkspaceTree(catalog,log,pin.AvailableBytes);
            var source=new DriveSave(image,work,identity);
            Reject<IOException>(()=>source.CheckSource(state,session,tree,pin),"no rolling hash");
            log.StartFingerprint();
            source.CheckSource(state,session,tree,pin);
            Reject<IOException>(()=>(source with{Identity=new string('0',64)}).CheckSource(state,session,tree,pin),
                "different source binding");
            Reject<IOException>(()=>source.CheckSource(state with{ContainerId=Guid.NewGuid()},session,tree,pin),
                "different open container");
            Reject<IOException>(()=>source.CheckSource(state with{VolumeId=Guid.NewGuid()},session,tree,pin),
                "different open volume");
            using var other=WorkspaceFileGuard.Open(Path.Combine(dir,"other.apfswork"),true);
            Reject<IOException>(()=>source.CheckSource(state,session,tree,other),"different exclusive handle");
            var counters=new MountCounters();
            var file=tree.Create(@"\记录.txt",false,0);
            var current=state.SampleWorkspace(counters,log,tree.FreeBytes);
            ready=SaveOffer(request,current);
            Require(ready is {Kind:SaveReady,Text:null,Key:null,Request:null} &&
                ready.Status==current && current.WorkspaceSha256==null,"no paths before handoff");
            tree.Write(file,0,"本次提交"u8);
            source.CheckSource(state,session,tree,pin);
            Require(counters.TryDrain(),"simulated callback barrier");
            final=state.SampleWorkspace(counters,log,tree.FreeBytes,true);
            answer=SaveAnswer(current,final,source);
            Require(final.WorkspaceGeneration>current.WorkspaceGeneration && final.WorkspaceSha256!=null,
                "receipt sampled after final changes");
            Reject<IOException>(()=>SaveAnswer(current,final,source with{Workspace=image}),"sender checks paths");
            Reject<IOException>(()=>SaveAnswer(current,final with{WorkspaceSha256=null},source),"sender needs digest");
        }
        Require(final.WorkspaceSha256==Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(work))),
            "receipt binds all closed log bytes");
        using(var packet=new MemoryStream())
        {
            foreach(var message in new Message[]{new("state",id,Status:state),DetachRequest(state),
                new("detached",id,Status:final),ready})
                Send(packet,message,default).GetAwaiter().GetResult();
            Require(!Encoding.UTF8.GetString(packet.ToArray()).Contains(Path.GetFileName(dir),StringComparison.Ordinal),
                "no full paths on old protocol, query or offer");
        }
        foreach(var invalid in new DriveStatus[]{state with{SourceKind="demo"},state with{SourceKind="device"},
            state with{SourceKind="segments"},state with{ReadOnly=true},state with{Snapshot=1},state with{Checkpoint=2},
            state with{Partition=2},state with{VolumeXid=2},state with{ResourceStreams=true},
            state with{Capacity=5<<20},state with{NeedsAttention=true},state with{RecoveredTailBytes=13},
            state with{SourceName="bad.dmg"},state with{WorkspaceName=null},state with{WorkspaceSha256=final.WorkspaceSha256}})
            Reject<IOException>(()=>SaveOffer(request with{Status=invalid},invalid),"ineligible source");
        foreach(var changed in new DriveStatus[]{state with{StartedUtc=state.StartedUtc.AddSeconds(1)},
            state with{HostPid=123},state with{SessionId=Guid.NewGuid()},state with{VolumeSerialNumber=9},
            state with{Letter='U'},state with{SourceName="other.apfs"},state with{WorkspaceName="other.apfswork"},
            state with{VolumeName="different"},state with{VolumeId=Guid.NewGuid()},state with{ContainerId=Guid.NewGuid()}})
            Reject<IOException>(()=>SaveOffer(request,changed),"session or identity mismatch");
        foreach(var bad in new Message[]{DetachRequest(state),new("query"),request with{Text=image},
            request with{Key=[0]},request with{Id=Guid.NewGuid()},request with{Request=new(){Images=[image]}}})
            Reject<IOException>(()=>SaveOffer(bad,state),"no alternate operation or client paths");
        ConfirmSave(new(SaveCommit,id),id);
        foreach(var bad in new Message[]{request,DetachRequest(state),new("commit",id),new(SaveCommit,Guid.NewGuid()),
            new(SaveCommit,id,Text:image),new(SaveCommit,id,Request:new(){Workspace=work})})
            Reject<IOException>(()=>ConfirmSave(bad,id),"strict second message on the same connection");
        Reject<OperationCanceledException>(()=>DetachWorkspaceAsync(state,new(true)).GetAwaiter().GetResult(),
            "caller cancellation before any discovery");

        using(var stop=new CancellationTokenSource())
        using(var script=new SaveScript(ready){AfterReplies=stop.Cancel})
        {
            Reject<OperationCanceledException>(()=>ExchangeSave(script,state,stop.Token,_=>throw new Exception())
                .GetAwaiter().GetResult(),"cancel just before the commit");
            Require(script.ReadCommands().SequenceEqual(new[]{request}),"no commit after early cancellation");
        }
        using(var stop=new CancellationTokenSource())
        using(var script=new SaveScript(ready,answer){AfterReplies=stop.Cancel})
        {
            var result=ExchangeSave(script,state,stop.Token,t=>
            {
                Require(stop.IsCancellationRequested && !t.IsCancellationRequested,"independent confirmation deadline");
                return Task.FromResult(0);
            }).GetAwaiter().GetResult();
            Require(result.Status==final,"late cancellation cannot lose a committed handoff");
        }

        int waits=0;
        DetachedWorkspace Run(SaveScript script,int exit=0)=>ExchangeSave(script,state,default,token=>
        {
            Require(token.CanBeCanceled,"bounded wait for host exit");
            waits++;
            return Task.FromResult(exit);
        }).GetAwaiter().GetResult();
        using(var script=new SaveScript(ready,answer))
        {
            var result=Run(script);
            Require(result==new DetachedWorkspace(final,image,work) && waits==1,"complete handoff");
            Require(script.ReadCommands().SequenceEqual(new Message[]{request,new(SaveCommit,id),new("ack",id)}),
                "prepare, explicit commit and acknowledgement");
            Reject<InvalidDataException>(()=>NativeImages.SaveDetached(result with{Status=state},planned),
                "missing final digest cannot disable verification");
            foreach(var stale in new[]{final with{VolumeId=Guid.NewGuid()},final with{ContainerId=Guid.NewGuid()},
                final with{WorkspaceGeneration=final.WorkspaceGeneration-1},final with{WorkspaceBytes=final.WorkspaceBytes+4096},
                final with{VolumeName="另一个卷"},final with{Checkpoint=3,VolumeXid=3,PublishedWorkspace=true}})
            {
                Reject<InvalidDataException>(()=>NativeImages.SaveDetached(result with{Status=stale},planned),
                    "receipt must match the specific source and last committed view");
                Require(!File.Exists(planned),"mismatched handoff leaves no result");
            }
            Require(NativeImages.SaveDetached(result,planned)
                is {Files:1,DataBytes:12},"offline consumer verifies receipt and replays newest file");
        }
        foreach(var bad in new Message[]{new("error",Text:"old host"),new("state",id,Status:state),
            ready with{Id=Guid.NewGuid()},ready with{Text=image},ready with{Status=final}})
        {
            using var script=new SaveScript(bad);
            Reject<IOException>(()=>Run(script),"negotiation failed");
            Require(script.ReadCommands().All(c=>c.Kind is SavePrepare or "ack"),"no commit or fallback");
        }
        using(var busy=new SaveScript(ready,new(SaveRefused,id,Text:"忙碌")))
        {
            try{Run(busy);throw new Exception("busy detach");}
            catch(IOException ex){Require(ex.Message.Contains("未执行卸载") && ex.Message.Contains("忙碌"),"busy refusal");}
        }
        void Uncertain(SaveScript script,int exit=0)
        {
            using(script)
            {
                try{Run(script,exit);throw new Exception("missing uncertainty warning");}
                catch(IOException ex){Require(ex.Message.Contains("请保留原镜像和工作区日志"),"uncertain outcome");}
                Require(!script.ReadCommands().Any(m=>m.Kind=="detach"),"no fallback after commit");
            }
        }
        Uncertain(new(ready));
        foreach(var bad in new Message[]{new("error",Text:"failed close"),new("detached",id,Status:final),
            answer with{Id=Guid.NewGuid()},answer with{Status=state},answer with{Text="[]"},
            answer with{Status=final with{WorkspaceSha256="bad"}},answer with{Status=final with{OpenReadHandles=1}},
            answer with{Status=final with{WorkspaceGeneration=0,WorkspaceBytes=4096}},answer with{Key=[0]}})
            Uncertain(new(ready,bad));
        foreach(var paths in new string[][]{[image,work,work],[image,"改动.apfswork"],[image,image],
            [Path.Combine(dir,"x.apfs"),work],[image,Path.Combine(dir,"x.apfswork")],
            [@"\\invalid\share\新卷.apfs",work],[@"\\?\D:\新卷.apfs",work],
            [image,Path.Combine(dir,"..","改动.apfswork")],[image,work+":ads"]})
            Uncertain(new(ready,answer with{Text=JsonSerializer.Serialize(paths)}));
        Require(waits==1,"invalid receipts never accepted");
        Uncertain(new(ready,answer),1);
        Require(waits==2,"abnormal host exit invalidates receipt");
        Console.WriteLine($"PASS  {count-start} drive save checks, offline negotiation, final log and replay");
    }
}
