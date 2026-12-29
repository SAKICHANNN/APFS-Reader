using Apfs.Device;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static async Task DriveStartupTests()
    {
        int before=count;
        int closed=DriveStartup.ClosedCode(true,Task.FromResult(HelperExitStatus.Confirmed));
        Require(closed is not (0 or 1 or 2 or 3) && DriveStartup.ClosedCode(false,null)==closed,
            "independent rollback code for closed and unopened channels");
        foreach(var observation in new Task<HelperExitStatus>?[]{null,Task.FromResult(HelperExitStatus.TimedOut),
            Task.FromResult(HelperExitStatus.Unconfirmed),new TaskCompletionSource<HelperExitStatus>().Task,
            Task.FromCanceled<HelperExitStatus>(new(true))})
            Require(DriveStartup.ClosedCode(true,observation)!=closed,"missing exit evidence cannot confirm rollback");

        // A canceled physical open may have started the helper without returning
        // a Session. Drive the same observer as the real failed-open path.
        foreach(bool confirm in new[]{true,false})
        {
            var child=new ExitSignal(grace:confirm?3000:50);
            var failure=new OperationCanceledException();
            child.Watch.Close(failure);
            var rollback=DriveController.CloseStartupAsync(new HostedDrive(),true,failure);
            if(confirm)
            {
                Require(!rollback.IsCompleted,"worker waits for helper even on a canceled open");
                child.Fire();
                Require(await rollback==closed,"confirmed failed-open cleanup");
            }
            else
            {
                try{await rollback;throw new Exception("worker certified a missing helper exit");}
                catch(IOException ex){Require(ex.Message.Contains("助手"),"missing helper exit prevents certification");}
            }
            await child.Released.Task.WaitAsync(TimeSpan.FromSeconds(4));
        }
        Require(await DriveController.CloseStartupAsync(new HostedDrive(),false,new IOException())==1,
            "non-device and post-commit errors keep the ordinary failure code");

        using var caller=new CancellationTokenSource();
        caller.Cancel();
        var error=new OperationCanceledException(caller.Token);
        using var channel=new MemoryStream();
        var exit=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int waits=0;
        var startup=new DriveStartup(channel,token=>
        {
            waits++;
            Require(!channel.CanRead && token.CanBeCanceled && !token.IsCancellationRequested,
                "close startup pipe before waiting with an independent deadline");
            return exit.Task;
        });
        await startup.CheckFailureAsync(error,caller.Token);
        Require(waits==0 && channel.CanRead,"no helper before device proof");
        startup.SendingProof();
        var pending=startup.CheckFailureAsync(error,caller.Token);
        Require(!pending.IsCompleted && waits==1,"manager waits for the original worker");
        exit.SetResult(closed);
        await pending;

        async Task Warn(Func<CancellationToken,Task<int>> wait,TimeSpan? budget=null)
        {
            using var pipe=new MemoryStream();
            var manager=new DriveStartup(pipe,wait);
            manager.SendingProof();
            try{await manager.CheckFailureAsync(error,caller.Token,budget).WaitAsync(TimeSpan.FromSeconds(3));}
            catch(IOException fault) when(fault.Message.Contains("请勿拔线") && !pipe.CanRead){count++;return;}
            throw new Exception("missing device shutdown warning");
        }
        foreach(int code in new[]{0,1,2,3,-1})await Warn(_=>Task.FromResult(code));
        await Warn(_=>Task.FromException<int>(new InvalidOperationException("lost worker")));
        var stalled=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Warn(_=>stalled.Task,TimeSpan.FromMilliseconds(25));
        stalled.SetResult(closed);

        using var slow=new MemoryStream();
        var deadline=new DriveStartup(slow,_=>Task.FromResult(closed));
        deadline.SendingProof();
        try{await deadline.CheckFailureAsync(error,default);throw new Exception("startup timeout swallowed");}
        catch(IOException timeout)
        {
            Require(timeout.Message.Contains("启动超时") && timeout.InnerException==error && !slow.CanRead,
                "upper deadline remains a timeout after verified rollback");
        }
        using var live=new MemoryStream();
        var committed=new DriveStartup(live,_=>throw new Exception("must not await an independent worker"));
        committed.SendingProof();
        committed.SendingCommit();
        await committed.CheckFailureAsync(error,caller.Token);
        await committed.CheckFailureAsync(new IOException("lost ready"),default);
        Require(live.CanRead,"a possibly delivered commit must not trigger rollback");
        Console.WriteLine($"PASS  {count-before} simulated device startup cancellation and rollback checks");
    }
}
