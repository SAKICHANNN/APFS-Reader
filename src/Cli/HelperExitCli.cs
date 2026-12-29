using Apfs.Device;
using Apfs.Reader;
namespace Apfs.Cli;

// One command, one physical session. Exit confirmation is independent of the
// command token: Ctrl+C stops reading but cannot establish helper termination.
internal sealed class HelperExitCli(Action<string> warning)
{
    Session? physical;
    Task<HelperExitStatus>? evidence;
    string? reported;

    internal void Track(Session session)
    {
        physical=session;
        evidence=session.HelperExit;
    }

    internal void ObserveFailure(Exception error)=>evidence??=Session.GetHelperExit(error);

    internal void Report(string message)
    {
        if(physical?.InterruptionReason==message && Interlocked.Exchange(ref reported,message)==message)return;
        warning(message);
    }

    internal async Task<int> FinishAsync(int code)
    {
        if(physical!=null)
        {
            var reason=physical.InterruptionReason;
            try{physical.Dispose();}
            catch(Exception ex)
            {
                warning("关闭物理盘会话失败。"+Display.Error(ex));
                if(code==0)code=1;
            }
            if((physical.InterruptionReason??reason) is string interrupted)
            {
                Report(interrupted);
                if(code==0)code=3;
            }
            else if(physical.InterruptedBeforeClose)
            {
                warning("关闭只读通道前无法确认助手仍在正常运行，不能确认本次读取结果。");
                if(code==0)code=3;
            }
        }
        if(evidence==null)return code;
        try
        {
            // Device observation normally settles within two seconds of closing
            // the pipe. Keep an outer bound even if teardown itself failed.
            if(await evidence.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false)==HelperExitStatus.Confirmed)
                return code;
        }
        catch(Exception) { /* Canceled, faulted or late evidence is inconclusive. */ }
        warning("尚未确认物理盘读取助手已退出。请勿直接拔线。请等待 Windows 确认可以安全移除设备。");
        return code==0?3:code;
    }
}
