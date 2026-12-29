using Apfs.Device;

namespace Apfs.Reader;

// Only the original worker process is observed. Closing its startup pipe tells
// WatchCommit to cancel preparation, but does not itself prove helper exit.
internal sealed class DriveStartup(Stream pipe,Func<CancellationToken,Task<int>> waitForWorker)
{
    const int RolledBack=0x41504623;
    bool preparing;

    // Mark both boundaries BEFORE the write: a failed send can still have
    // reached the worker. A committed drive must be allowed to live on.
    internal void SendingProof()=>preparing=true;
    internal void SendingCommit()=>preparing=false;

    // Called only after a successful CloseAsync on a pre-commit device failure.
    // An unsuccessful physical open can carry its own helper observation.
    internal static int ClosedCode(bool openStarted,Task<HelperExitStatus>? helper)=>
        (!openStarted && helper==null || helper is {IsCompletedSuccessfully:true,Result:HelperExitStatus.Confirmed})
            ?RolledBack:1;

    internal async Task CheckFailureAsync(Exception failure,CancellationToken caller,TimeSpan? budget=null)
    {
        bool timedOut=failure is OperationCanceledException and not ChoiceCancelled && !caller.IsCancellationRequested;
        if(preparing)await ConfirmRollbackAsync(failure,budget??TimeSpan.FromSeconds(70)).ConfigureAwait(false);
        if(timedOut)throw new IOException("后台启动超时。请刷新盘符列表核对挂载状态。",failure);
    }

    async Task ConfirmRollbackAsync(Exception failure,TimeSpan budget)
    {
        Exception cause=failure;
        try
        {
            pipe.Dispose();
            // An in-flight physical read has its own 55s limit. Allow time for
            // channel close, helper observation and worker shutdown afterwards.
            using var limit=new CancellationTokenSource(budget);
            if(await waitForWorker(limit.Token).WaitAsync(limit.Token).ConfigureAwait(false)==RolledBack)return;
        }
        catch(Exception observation){cause=new AggregateException(failure,observation);}
        throw new IOException("未确认后台挂载已撤销及只读助手已退出。请勿拔线，等待 Windows 确认可安全移除。"+
            Display.Error(failure),cause);
    }
}
