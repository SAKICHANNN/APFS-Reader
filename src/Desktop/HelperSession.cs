using Apfs.Device;
using Apfs.Reader;
using System.Windows;

namespace Apfs.Desktop;

public partial class MainWindow
{
    // Callback ownership must follow the session. A queued event from an old
    // source cannot clear a replacement view or change its device choice.
    Action<string>? sourceError;
    Action? sourceUnmounted;
    int deviceEpoch;
    bool redetectRequired,changingSource;
    long unresolvedConnections;
    string lastUnresolved="";

    // The caller owns this gate across chooser dialogs, cleanup and adoption.
    // Answer() hides a dialog before its asynchronous continuation disposes
    // the unused session. Re-entering Close during that gap must not exit.
    internal async Task ChangeSource(Func<Task> change)
    {
        if(changingSource || closed || closing || OverlayOpen)return;
        changingSource=true;
        try{await Protect(change);}
        finally{changingSource=false;}
    }

    const string DisconnectAdvice="请勿直接拔线。关闭使用此硬盘的其他程序，使用 Windows 的「安全删除硬件」。等待 Windows 确认可移除后再断开。";
    internal async Task<bool> CanLeave()
    {
        if(unresolvedConnections==0)return true;
        string? answer=await Ask("仍有连接未确认关闭","\uE7BA",[
            Body("之前有物理盘连接未确认关闭。本次关闭程序不会改变这些记录。"),
            Facts(("待确认连接",$"{unresolvedConnections:N0} 次"),("最近一次",lastUnresolved)),
            Body(DisconnectAdvice)], [("back","返回"),("quit","仍然关闭程序")],true,primaryAnswer:"back");
        return answer=="quit";
    }

    internal void ClearInterruptedDevice()
    {
        deviceEpoch++;
        selectedDevice=null;
        requireChoice=true;
        ShowDevices([]);
        redetectRequired=true;
        EmptyDevices.Text="请重新检测磁盘";
        HomeSubtitle.Text="上次的物理盘连接已停止。请重新检测并核对分区。";
        DeviceBadge.Text="待重新检测";
        DeviceName.Text="请重新检测磁盘";
    }

    // The Windows process and the APFS read channel have separate lifetimes.
    // A cancelled read does not cancel observation of the helper's exit.
    internal sealed record HelperReview(HelperExitStatus Status,string? Error)
    {
        internal bool Confirmed=>Error==null && Status==HelperExitStatus.Confirmed;
    }
    internal static async Task<HelperReview> ObserveHelper(Task<HelperExitStatus> exit,Action? release)
    {
        string? failure=null;
        if(release!=null)
        {
            try{await Task.Run(release).ConfigureAwait(false);}
            catch(Exception ex){failure=Display.Error(ex);}
        }
        HelperExitStatus status;
        try{status=await exit.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);}
        catch(TimeoutException){status=HelperExitStatus.TimedOut;}
        catch(Exception){status=HelperExitStatus.Unconfirmed;}
        return new(status,failure);
    }

    internal async Task<bool> FinishHelper(string location,Task<HelperExitStatus> exit,Action? release=null,bool leaving=false)
    {
        // Begin disposal independently of rendering the progress dialog.
        var observation=ObserveHelper(exit,release);
        HelperReview review;
        try
        {
            review=await Work("正在关闭物理盘连接","正在确认本次读取助手是否已退出。请暂时保留硬盘连接。",
                (_,_)=>observation,false);
        }
        catch
        {
            if(!(await observation).Confirmed){unresolvedConnections++;lastUnresolved=location;}
            throw;
        }
        if(review.Confirmed)return !leaving || await CanLeave();
        unresolvedConnections++;
        lastUnresolved=location;
        string title=review.Error!=null?"关闭物理盘时遇到问题":"尚未确认读取助手退出";
        string detail=review.Status switch
        {
            HelperExitStatus.TimedOut=>"已结束等待，未收到助手退出的确认。",
            HelperExitStatus.Confirmed=>"读取助手已退出，但关闭连接时出现异常。",
            _=>"无法确认读取助手的进程状态。关闭盘符不代表进程已退出。"
        };
        var button=await Ask(title,"\uE7BA",[
            Body(detail),Facts(("原连接",location),("关闭结果",review.Error??"未能确认进程退出")),
            Body("关闭程序不会自动弹出硬盘，也不会强制结束读取助手。"),
            Body((unresolvedConnections>1?$"本次运行中，共有 {unresolvedConnections:N0} 次连接未确认关闭。":"")+DisconnectAdvice)],
            leaving?[("back","返回"),("quit","仍然关闭程序")]:[("back","知道了")],true,primaryAnswer:"back");
        // Closing the app is the user's decision. Never treat it as evidence
        // that the helper exited or as permission to disconnect the hardware.
        return leaving && button=="quit";
    }

    async Task<bool> CloseConnection(Session session,bool leaving=false)
    {
        if(session.HelperExit is {} exit)
        {
            bool failed=session.Failed;
            try{return await FinishHelper(session.Location,exit,session.Dispose,leaving);}
            finally
            {
                // A physical interruption can precede its queued UI callback.
                // Do not invalidate a different, newly selected target.
                if((failed || session.InterruptionReason!=null) && !redetectRequired &&
                    (selectedDevice==null || session.Device?.Matches(selectedDevice)==true))
                    ClearInterruptedDevice();
            }
        }
        session.Dispose();
        return !leaving || await CanLeave();
    }

    async Task ReleaseWithNotice()
    {
        bool physical=Reader?.Device!=null;
        if(!await ReleaseSession())return;
        Toast(unresolvedConnections>0?"当前来源已关闭。仍有早先的物理盘连接未确认关闭，请勿拔线。":
            physical?"本次读取助手已退出。拔线前请使用 Windows 的「安全删除硬件」。":"已关闭当前来源。");
    }
}
