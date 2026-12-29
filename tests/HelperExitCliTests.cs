using System.Reflection;
using Apfs.Device;
using Apfs.Reader;
namespace Apfs.Tests;

internal static partial class Suite
{
    // The test project does not reference the CLI executable. Supply its
    // already built assembly. Never invoke Main, Start or any device API.
    public static async Task HelperExitCliChecks(Assembly cli)
    {
        var type=cli.GetType("Apfs.Cli.HelperExitCli",true)!;
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var output=new List<string>();
        object Command()
        {
            output.Clear();
            return Activator.CreateInstance(type,[(Action<string>)output.Add])!;
        }
        void Track(object cmd,Session session)=>type.GetMethod("Track",flags)!.Invoke(cmd,[session]);
        void Failed(object cmd,Exception error)=>type.GetMethod("ObserveFailure",flags)!.Invoke(cmd,[error]);
        Task<int> End(object cmd,int code)=>(Task<int>)type.GetMethod("FinishAsync",flags)!.Invoke(cmd,[code])!;
        bool Warned()=>output.Count==1 && output[0].Contains("尚未确认") && output[0].Contains("请勿直接拔线");
        var limit=TimeSpan.FromSeconds(6);
        foreach(int code in new[]{0,1,2,3,4,130})
        {
            var none=Command();
            Failed(none,new OperationCanceledException());
            Require(await End(none,code)==code && output.Count==0,"no evidence, no helper warning");

            var command=Command();
            var child=new ExitSignal();
            using var channel=new MemoryStream();
            using var source=PartitionSource.ForExitCheck(channel,TestTarget(512),child.Watch);
            using var session=Session.FinishPhysical(source);
            Track(command,session);
            var ending=End(command,code);
            Require(!channel.CanRead && !ending.IsCompleted,"close before waiting, no false confirmation");
            child.Fire();
            Require(await ending.WaitAsync(limit)==code && output.Count==0,"confirmed exit preserves result");

            var failed=Command();
            var watch=new HelperExitWatch(limit);
            var error=new InvalidOperationException("synthetic observer unavailable");
            try{watch.Listen(_=>throw error,_=>{});}
            catch(InvalidOperationException ex){watch.Close(ex);}
            Failed(failed,new IOException("wrapped",error));
            Require(await End(failed,code)==(code==0?3:code) && Warned(),"unconfirmed preserves failures");
        }

        var canceled=Command();
        var delayed=new ExitSignal(60);
        using(var pipe=new MemoryStream())
        using(var source=PartitionSource.ForExitCheck(pipe,TestTarget(512),delayed.Watch))
        {
            try{using var unexpected=Session.FinishPhysical(source,new CancellationToken(true));}
            catch(OperationCanceledException ex){Failed(canceled,ex);}
            Require(await End(canceled,130).WaitAsync(limit)==130 && Warned(),"startup cancellation plus timeout");
        }

        foreach(bool alreadyReported in new[]{false,true})
        using(var power=DevicePower.ForCheck(out var send))
        using(var pipe=new MemoryStream())
        {
            var interrupted=Command();
            var child=new ExitSignal();
            using var source=PartitionSource.ForExitCheck(pipe,TestTarget(512),child.Watch,power);
            using var session=Session.FinishPhysical(source);
            Track(interrupted,session);
            send(18);
            if(alreadyReported)type.GetMethod("Report",flags)!.Invoke(interrupted,[DevicePower.Message]);
            var ending=End(interrupted,0);
            child.Fire();
            Require(await ending.WaitAsync(limit)==3 && output.SequenceEqual(new[]{DevicePower.Message}),
                "interrupted command cannot silently return success even with confirmed exit");
        }

        // A queued process event can leave InterruptionReason empty. The
        // before-close probe and the independent exit task must both agree.
        foreach(bool unavailable in new[]{false,true})
        {
            var checkedCommand=Command();
            var child=new ExitSignal(probe:()=>unavailable?throw new InvalidOperationException():true);
            using var channel=new MemoryStream();
            using var source=PartitionSource.ForExitCheck(channel,TestTarget(512),child.Watch);
            using var session=Session.FinishPhysical(source);
            Track(checkedCommand,session);
            var ending=End(checkedCommand,0);
            child.Fire();
            Require(await ending.WaitAsync(limit)==3 && session.InterruptedBeforeClose &&
                output.Count==1 && output[0].Contains("关闭只读通道前"),"no success on late or inconclusive exit");
        }

        var hanging=Command();
        var late=new ExitSignal(30000);
        var failure=new IOException("synthetic open failure");
        late.Watch.Close(failure);
        Failed(hanging,failure);
        try
        {
            Require(await End(hanging,4).WaitAsync(limit)==4 && Warned(),"independent CLI wait bound");
        }
        finally{late.Fire();}
        Console.WriteLine("PASS  CLI helper evidence, startup cancellation, interruption, timeout and exit code precedence");
    }
}
