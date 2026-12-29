using Apfs.Device;

namespace Apfs.Tests;

internal static partial class Suite
{
    // No process, native notification, device or pipe. Fire may be retained
    // to simulate a notification queued just before the listener detached.
    sealed class ExitSignal
    {
        internal readonly HelperExitWatch Watch;
        internal readonly TaskCompletionSource Released=new(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler? callback;
        internal int Releases;
        internal ExitSignal(int grace=2000,bool alreadyExited=false,Func<bool>? probe=null)
        {
            Watch=new(TimeSpan.FromMilliseconds(grace));
            Watch.Listen(handler=>{callback=handler;return alreadyExited;},handler=>
            {
                Require(handler==callback && Watch.Completion.IsCompleted,"exit evidence settled before release");
                Interlocked.Increment(ref Releases);
                Released.TrySetResult();
            },probe);
        }
        internal void Fire()=>callback!(this,EventArgs.Empty);
    }

    // Keep the read gate occupied until local cancellation begins. Deliver
    // an optional exit just before the read releases the gate, or precisely
    // as the channel is closed. No dependence on thread pool scheduling.
    sealed class ClosingChannel(Action? beforeClose,Action? atClose,bool eof):MemoryStream
    {
        internal readonly TaskCompletionSource Waiting=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Closes;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancel=default)
        {
            Waiting.TrySetResult();
            try{await Task.Delay(Timeout.Infinite,cancel);}
            catch(OperationCanceledException)
            {
                beforeClose?.Invoke();
                if(eof)return 0;
                throw;
            }
            throw new InvalidOperationException();
        }
        protected override void Dispose(bool disposing)
        {
            if(disposing && Interlocked.Increment(ref Closes)==1)atClose?.Invoke();
            base.Dispose(disposing);
        }
    }

    public static async Task DeviceExitChecks()
    {
        var limit=TimeSpan.FromSeconds(5);
        foreach(string fault in new[]{"exit","eof","close","late"})
        {
            var child=new ExitSignal();
            using var channel=new ClosingChannel(fault=="exit"?child.Fire:null,
                fault=="close"?child.Fire:null,fault=="eof");
            using var source=PartitionSource.ForExitCheck(channel,TestTarget(512),child.Watch);
            using var session=Apfs.Reader.Session.FinishPhysical(source);
            byte[] output=[9,8,7];
            var pending=Task.Run(()=>Reject<IOException>(()=>source.Read(0,output),"pending read canceled"));
            await channel.Waiting.Task.WaitAsync(limit);
            Require(!session.Failed,"last session sample before shutdown");
            await Task.Run(session.Dispose).WaitAsync(limit);
            await pending.WaitAsync(limit);
            bool interrupted=fault is "exit" or "eof";
            Require(source.InterruptedBeforeClose==interrupted && channel.Closes==1 &&
                output.All(b=>b==0),"source cutoff at first channel close: "+fault);
            child.Fire();
            await child.Released.Task.WaitAsync(limit);
            session.Dispose();source.Dispose();
            Require(await session.HelperExit! ==HelperExitStatus.Confirmed && channel.Closes==1 &&
                source.InterruptedBeforeClose==interrupted,"late helper exit preserves cutoff: "+fault);
        }
        foreach(string outcome in new[]{"live","exited","event","unknown"})
        {
            int probes=0;
            bool openAtProbe=false;
            using var channel=new MemoryStream();
            Action? notify=null;
            var child=new ExitSignal(probe:()=>
            {
                probes++;
                openAtProbe=channel.CanRead;
                if(outcome=="unknown")throw new InvalidOperationException("synthetic lost observer");
                if(outcome=="event")notify!();
                return outcome=="exited";
            });
            notify=child.Fire;
            using var source=PartitionSource.ForExitCheck(channel,TestTarget(512),child.Watch);
            source.Dispose();
            Require(source.InterruptedBeforeClose==(outcome!="live") && openAtProbe && !channel.CanRead && probes==1 &&
                source.HelperExit.IsCompleted==(outcome is "exited" or "event"),"pending exit notification: "+outcome);
            child.Fire();
            await child.Released.Task.WaitAsync(limit);
            source.Dispose();
            Require(source.InterruptedBeforeClose==(outcome!="live") && probes==1 &&
                await source.HelperExit==HelperExitStatus.Confirmed,"independent exit confirmation: "+outcome);
        }
        using(var power=DevicePower.ForCheck(out _))
        using(var channel=new MemoryStream())
        using(var source=PartitionSource.ForPowerCheck(channel,TestTarget(512),power))
        {
            source.Dispose();
            Require(!source.InterruptedBeforeClose && await source.HelperExit==HelperExitStatus.Unconfirmed,
                "absence of an observer alone is not an interruption");
        }
        var normal=new ExitSignal();
        using(var stream=new MemoryStream())
        using(var source=PartitionSource.ForExitCheck(stream,TestTarget(512),normal.Watch))
        {
            int calls=0;
            source.Interrupted+=()=>Interlocked.Increment(ref calls);
            var evidence=source.HelperExit;
            source.Dispose();
            Require(source.Disconnected && !stream.CanRead && !evidence.IsCompleted && normal.Releases==0,
                "closing only retires the channel");
            normal.Fire();
            await normal.Released.Task.WaitAsync(limit);
            Require(await evidence==HelperExitStatus.Confirmed && source.HelperExit==evidence &&
                normal.Releases==1 && calls==0 && !source.InterruptedBeforeClose,"normal close and independent exit");
        }

        var stuck=new ExitSignal(60);
        using(var stream=new MemoryStream())
        using(var source=PartitionSource.ForExitCheck(stream,TestTarget(512),stuck.Watch))
        {
            await Task.Delay(150);
            Require(!source.HelperExit.IsCompleted && !source.Disconnected,"no deadline while channel is active");
            byte[] bytes=[1,2,3];
            try{source.Read(0,bytes);throw new Exception("accepted unexpected EOF");}
            catch(IOException ex)
            {
                Require(PartitionSource.GetHelperExit(ex)==source.HelperExit,"read failure preserves exit evidence");
            }
            Require(!stream.CanRead && source.Disconnected && bytes.All(b=>b==0),"failed transfer retires channel");
            await stuck.Released.Task.WaitAsync(limit);
            stuck.Fire();
            source.Dispose();
            Require(await source.HelperExit==HelperExitStatus.TimedOut && stuck.Releases==1 && source.InterruptedBeforeClose,
                "bounded wait starts on broken channel, late event cannot change timeout");
        }

        foreach(bool early in new[]{true,false})
        {
            var idle=new ExitSignal(alreadyExited:early);
            using var stream=new MemoryStream();
            using var source=PartitionSource.ForExitCheck(stream,TestTarget(512),idle.Watch);
            var interrupted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls=0;
            source.Interrupted+=()=>{Interlocked.Increment(ref calls);source.Dispose();interrupted.TrySetResult();};
            if(!early)
            {
                Parallel.For(0,32,_=>idle.Fire());
                await interrupted.Task.WaitAsync(limit);
            }
            await idle.Released.Task.WaitAsync(limit);
            Require(await source.HelperExit==HelperExitStatus.Confirmed && !stream.CanRead &&
                source.Disconnected && source.InterruptedBeforeClose && idle.Releases==1 &&
                calls==(early?0:1),"early or repeated idle exit");
        }

        var canceled=new ExitSignal();
        using var cancel=new CancellationTokenSource();
        cancel.Cancel();
        async Task FailedOpen()
        {
            await Task.Yield();
            try{cancel.Token.ThrowIfCancellationRequested();}
            catch(Exception ex){canceled.Watch.Close(ex);throw;}
        }
        var opening=FailedOpen();
        try{await opening;throw new Exception("lost cancellation");}
        catch(OperationCanceledException ex)
        {
            var evidence=PartitionSource.GetHelperExit(ex);
            Require(opening.IsCanceled && ex.CancellationToken==cancel.Token && evidence==canceled.Watch.Completion &&
                !evidence.IsCompleted,"canceled open keeps its original exception and separate exit task");
            canceled.Fire();
            await canceled.Released.Task.WaitAsync(limit);
            Require(await evidence! ==HelperExitStatus.Confirmed,"caller cancellation does not cancel evidence");
        }

        var failed=new HelperExitWatch(limit);
        var failure=new InvalidOperationException("synthetic registration failure");
        int releases=0;
        try{failed.Listen(_=>throw failure,_=>releases++);throw new Exception("lost listener failure");}
        catch(InvalidOperationException ex) when(ReferenceEquals(ex,failure)){failed.Close(ex);}
        var wrapped=PartitionSource.GetHelperExit(new IOException("wrapped",failure));
        Require(wrapped!=null && await wrapped==HelperExitStatus.Unconfirmed && releases==1 &&
            PartitionSource.GetHelperExit(new OperationCanceledException())==null,"failed listener and no process");

        var slow=new ExitSignal(60);
        var timeout=new OperationCanceledException();
        slow.Watch.Close(timeout);
        var connection=PartitionSource.GetHelperExit(new IOException("connect timeout",timeout));
        await slow.Released.Task.WaitAsync(limit);
        Require(connection!=null && await connection==HelperExitStatus.TimedOut &&
            connection!=canceled.Watch.Completion,"independent observation of connection timeout");
        Console.WriteLine("PASS  synthetic helper cutoff, pending reads, exit probe, EOF, timeout, repeated events and canceled open");
    }
}
