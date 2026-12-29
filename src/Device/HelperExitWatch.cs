using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Apfs.Device;

/// Only Confirmed establishes process termination, regardless of exit code.
/// Neither a closed pipe nor this result establishes that a disk is safe to remove.
public enum HelperExitStatus { Unconfirmed, Confirmed, TimedOut }

// One observer follows the original Process from startup through channel shutdown.
// No lookup by PID, no dependency on the caller's cancellation token.
internal sealed class HelperExitWatch(TimeSpan grace)
{
    static readonly ConditionalWeakTable<Exception,Task<HelperExitStatus>> failures=new();
    readonly TaskCompletionSource<HelperExitStatus> result=new(TaskCreationOptions.RunContinuationsAsynchronously);
    Action<EventHandler>? release;
    Func<bool>? probe;
    int closing;
    internal Task<HelperExitStatus> Completion=>result.Task;

    internal void Listen(Process child)=>Listen(handler=>
    {
        child.Exited+=handler;
        child.EnableRaisingEvents=true;
        return child.HasExited;
    },handler=>
    {
        try{child.Exited-=handler;}
        finally{child.Dispose();}
    },()=>child.HasExited);

    internal void Listen(Func<EventHandler,bool> subscribe,Action<EventHandler> detach,Func<bool>? hasExited=null)
    {
        release=detach;
        probe=hasExited;
        try
        {
            // The process may have exited before the subscription took effect.
            if(subscribe(Exited))result.TrySetResult(HelperExitStatus.Confirmed);
        }
        catch
        {
            result.TrySetResult(HelperExitStatus.Unconfirmed);
            throw;
        }
    }
    void Exited(object? sender,EventArgs args)=>result.TrySetResult(HelperExitStatus.Confirmed);

    // Called once while the original process is still held. The Exited event
    // may be queued even though the process handle is already signaled.
    internal bool CheckExitAtClose()
    {
        if(!Completion.IsCompleted && probe is {} hasExited)
        {
            try{if(hasExited())result.TrySetResult(HelperExitStatus.Confirmed);}
            catch(Exception)
            {
                // A failed probe must neither prevent channel release nor
                // turn uncertainty into a confirmed process exit.
                return true;
            }
        }
        return Completion.IsCompletedSuccessfully && Completion.Result==HelperExitStatus.Confirmed;
    }

    internal static Task<HelperExitStatus>? FromFailure(Exception? error)
    {
        for(;error!=null;error=error.InnerException)
            if(failures.TryGetValue(error,out var task))return task;
        return null;
    }
    internal void Close(Exception? failure=null)
    {
        // Preserve the original exception, including cancellation and any wrappers.
        if(failure!=null)failures.AddOrUpdate(failure,Completion);
        if(Interlocked.Exchange(ref closing,1)==0)_=ReleaseAsync();
    }
    async Task ReleaseAsync()
    {
        try{await Completion.WaitAsync(grace).ConfigureAwait(false);}
        catch(TimeoutException){result.TrySetResult(HelperExitStatus.TimedOut);}
        // Settle the evidence before detaching. Late events can never rewrite it.
        var detach=release;
        release=null;
        probe=null;
        try{detach?.Invoke(Exited);}
        catch(Exception ex)
        {
            // A cleanup error must not replace an open/cancellation error or
            // turn a timeout into evidence of exit.
            Trace.TraceWarning("释放助手进程观察资源失败（{0}）。",ex.GetType().Name);
        }
    }
}
