using Apfs.Reader;
using static Apfs.Reader.DrivePipe;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class NativeSteps(bool unavailable=false):IProgress<NativeSaveStep>
    {
        internal readonly List<NativeSaveStep> Items=[];
        public void Report(NativeSaveStep step)
        {
            if(unavailable)throw new ObjectDisposedException("window");
            Items.Add(step);
        }
    }

    static void NativeProgressTests(DriveStatus active,DriveStatus end,DriveStatus ordinary)
    {
        Guid id=active.SessionId;
        var plain=DriveController.DetachRequest(active);
        var sent=DriveController.DetachCommand(active,true);
        Require(DriveController.DetachCommand(active,false)==plain &&
            DriveController.DetachCommand(ordinary,true)==DriveController.DetachRequest(ordinary) &&
            !DriveController.WantsNativeSteps(plain,active) && DriveController.WantsNativeSteps(sent,active) &&
            sent==plain with{Text="workspace-sha256-v1+native-steps-v1"},"opt-in native updates only");
        Require(DriveController.FinalWait(ordinary)==TimeSpan.FromSeconds(15) &&
            DriveController.FinalWait(active)==TimeSpan.FromMinutes(2) &&
            DriveController.FinalWait(active with{Capacity=4096L<<20})==TimeSpan.FromMinutes(15) &&
            DriveController.FinalWait(active with{Capacity=16L<<30})==TimeSpan.FromMinutes(15) &&
            DriveController.FinalWait(active with{Capacity=64L<<30})==TimeSpan.FromHours(1) &&
            DriveController.FinalWait(ordinary with{Capacity=64L<<30})==TimeSpan.FromSeconds(15),
            "bounded final waits independent of updates");
        foreach(var bad in new[]{sent with{Id=Guid.NewGuid()},sent with{Kind="query"},sent with{Selected=0},
            sent with{Status=ordinary},sent with{Status=null},sent with{Status=active with{HostPid=0}}})
            Reject<InvalidDataException>(()=>DriveController.WantsNativeSteps(bad,active),"unsupported native request");
        var step1=DriveController.CheckingFiles(id);
        var step2=new Message("native-step",id,Text:"verify");
        var final=new Message("detached",id,Status:end);
        var error=new Message("error",Text:"busy");
        Message Reply(Message command,NativeSteps? listener,params Message[] replies)
        {
            using var wire=new MemoryStream();
            foreach(var msg in replies)Send(wire,msg,default).GetAwaiter().GetResult();
            wire.Position=0;
            return DriveController.ReadDetachReply(wire,command,listener,default).GetAwaiter().GetResult();
        }
        var steps=new NativeSteps();
        Require(Reply(sent,steps,final)==final && steps.Items.Count==0,"single terminal reply from older worker");
        Require(Reply(sent,steps,step1,step2,final)==final &&
            steps.Items is [NativeSaveStep.CheckingFiles,NativeSaveStep.VerifyingImage],"only the final message is terminal");
        Require(Reply(sent,new(true),step1,step2,final)==final,"failed display cannot discard the reply");
        Require(Reply(sent,new(),step1,error)==error && Reply(sent,new(),step1,step2,error)==error,
            "refusal before or after final drain");
        Reject<EndOfStreamException>(()=>Reply(sent,new(),step1,step2),"no success on lost terminal reply");
        Reject<InvalidDataException>(()=>Reply(plain,new(),step1,step2,final),"no unsolicited progress");
        Reject<InvalidDataException>(()=>Reply(sent,null,step1,step2,final),"missing observer");
        Reject<InvalidDataException>(()=>Reply(sent,new(),step1,final),"verification notice omitted");
        Reject<InvalidDataException>(()=>Reply(sent,new(),step1,step2,step2),"third update");
        foreach(var bad in new[]{step1 with{Id=Guid.NewGuid()},step1 with{Text="done"},
            step1 with{Selected=0},step1 with{Status=end},step2})
            Reject<InvalidDataException>(()=>Reply(sent,new(),bad,step2,final),"invalid first notice");
        foreach(var bad in new[]{step2 with{Id=Guid.NewGuid()},step2 with{Text="saved"},
            step2 with{Status=end},step2 with{Key=[1]},step1})
            Reject<InvalidDataException>(()=>Reply(sent,new(),step1,bad,final),"invalid second notice");
        foreach(int stage in new[]{1,2,3})
        {
            using var notice=new DropNotice(stage);
            DriveController.NotifyVerifyingAsync(notice,id).GetAwaiter().GetResult();
            if(stage==3)
            {
                notice.Position=0;
                Require(Receive(notice,default).GetAwaiter().GetResult()==step2,"verification frame from worker");
            }
            else Require(notice.Length==(stage-1)*4,"dropped channel returns to final verification");
        }
    }
}
