using System.IO;
using System.Windows;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    // These are the verified objects captured at detach, not the editable text
    // or the current selection. Loose digests and live sessions are not keys.
    sealed record PendingReceipt(object Receipt,string Title,string Name)
    {
        internal void Save(ReceiptFolder folder,CancellationToken cancel)
        {
            if(Receipt is NativeVolumeReceipt volume)folder.SaveNew(Name,volume,cancel);
            else folder.SaveNew(Name,(DeviceWorkspaceReceipt)Receipt,cancel);
        }
    }

    PendingReceipt[] pending=[];
    CancellationTokenSource? savingReceipts;
    bool dismissReceipts,pickingFolder;
    int saveAttempt;
    internal bool ReviewingReceipts=>ExitPane.Visibility==Visibility.Visible;
    internal string[] PendingNames=>pending.Select(row=>row.Name).ToArray();

    IEnumerable<(object Receipt,string Type,string File)> Unsaved()
    {
        foreach(object row in HistoryRows.Items)
        {
            if(row is Publication {Receipt:{} volume} image && !exported.Contains(volume))
                yield return (volume,"本机盘",image.Name);
            if(row is DeviceReceipt {Pair:{} pair} device && !deviceExports.Contains(pair))
                yield return (pair,"硬盘的本机改动",device.FileName);
        }
    }

    bool CurrentReceipts()=>Unsaved().Select(e=>e.Receipt).SequenceEqual(pending.Select(e=>e.Receipt),
        ReferenceEqualityComparer.Instance);

    void ReviewReceipts(string? warning=null)
    {
        closing=true;
        string stamp=DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss",System.Globalization.CultureInfo.InvariantCulture);
        string attempt=saveAttempt==0?"":$" ({saveAttempt+1})";
        pending=Unsaved().Select((item,index)=>
        {
            // Never use a disk label, workspace or image name as a path.
            // Include only a short, visible, alphanumeric hint after our prefix.
            bool image=item.Receipt is NativeVolumeReceipt;
            string hint=string.Concat(Path.GetFileNameWithoutExtension(item.File).Where(char.IsLetterOrDigit).Take(22));
            if(hint.Length==0)hint=image?"本机盘":"硬盘";
            string suffix=image?"apfsreceipt":"apfsdevice";
            return new PendingReceipt(item.Receipt,item.Type+"  ·  "+Label(item.File),
                $"APFS-{hint} {stamp}-{index+1:00}{attempt}.{suffix}");
        }).ToArray();
        ManagerSurface.IsEnabled=false;
        ManagerSurface.Visibility=Visibility.Collapsed;
        ExitPane.Visibility=Visibility.Visible;
        ExitTitle.Text=$"还有 {pending.Length} 份编辑凭证未保存";
        ExitHint.Text="改动已保存在电脑上。下次继续编辑还需要下列凭证。请选一个可信的本机文件夹，与原件分开保管。"+
            "关窗后不能再从这里取回凭证。";
        ExitItems.ItemsSource=pending;
        ExitSave.Content=pending.Length==1?"保存凭证并关闭…":"全部保存并关闭…";
        ExitMessage(warning);
        ExitSave.Focus();
    }

    void ExitMessage(string? text)
    {
        ExitNotice.Text=text??"";
        ExitNotice.Visibility=text==null?Visibility.Collapsed:Visibility.Visible;
    }

    bool ShouldReviewReceipts()
    {
        if(ReviewingReceipts)return !(dismissReceipts && savingReceipts==null && !pickingFolder && CurrentReceipts());
        if(!Unsaved().Any())return false;
        ReviewReceipts();
        return true;
    }

    void ExitBackClick(object sender,RoutedEventArgs e)
    {
        if(!ReviewingReceipts || pickingFolder)return;
        if(savingReceipts!=null)
        {
            ExitBack.IsEnabled=false;
            ExitMessage("正在停止。已保存的凭证会保留。");
            savingReceipts.Cancel();
            return;
        }
        ExitItems.ItemsSource=null;
        pending=[];
        closing=false;
        ExitPane.Visibility=Visibility.Collapsed;
        ManagerSurface.Visibility=Visibility.Visible;
        ManagerSurface.IsEnabled=true;
        RefreshSaved();
        if(HomeExport.IsVisible)HomeExport.Focus();
        else if(DeviceHistory.IsVisible)HistoryPanel.Focus();
        else RefreshList.Focus();
    }

    void ExitWithoutClick(object sender,RoutedEventArgs e)
    {
        if(!ReviewingReceipts || pickingFolder || savingReceipts!=null)return;
        if(!CurrentReceipts()){ReviewReceipts("待保存的记录已变化，请重新确认。");return;}
        dismissReceipts=true;
        try{Close();}
        finally{dismissReceipts=false;}
    }

    async void ExitSaveClick(object sender,RoutedEventArgs e)
    {
        if(!ReviewingReceipts || pickingFolder || savingReceipts!=null)return;
        try
        {
            var picker=new OpenFolderDialog
            {
                Title="将列出的凭证另存到本机文件夹，与原件分开保管",
                Multiselect=false,DereferenceLinks=false,AddToRecent=false
            };
            pickingFolder=true;
            try{if(picker.ShowDialog(this)!=true)return;}
            finally{pickingFolder=false;}
            await SaveBeforeClose(picker.FolderName);
        }
        catch(Exception ex){ExitMessage(Display.Error(ex));}
    }

    internal async Task SaveBeforeClose(string directory)
    {
        if(!ReviewingReceipts || pickingFolder || savingReceipts!=null)return;
        if(!CurrentReceipts()){ReviewReceipts("待保存的记录已变化，请重新选择位置。");return;}
        var rows=pending;
        using var stop=new CancellationTokenSource();
        savingReceipts=stop;
        ExitSave.IsEnabled=ExitWithout.IsEnabled=false;
        ExitBack.Content="停止保存";
        ExitMessage("正在保存和核对凭证…");
        string? warning=null;
        int done=0;
        try
        {
            await Task.Run(()=>
            {
                stop.Token.ThrowIfCancellationRequested();
                using var folder=new ReceiptFolder(directory);
                foreach(var row in rows)
                {
                    row.Save(folder,stop.Token);
                    done++;
                }
            });
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested){warning="已停止。";}
        catch(Exception ex){warning=Display.Error(ex);}
        finally
        {
            // A cancellation or a collision cannot undo a completed publish.
            // Mark only the prefix that passed readback AND final rename.
            foreach(var row in rows.Take(done))
            {
                if(row.Receipt is NativeVolumeReceipt volume)exported.Add(volume);
                else deviceExports.Add((DeviceWorkspaceReceipt)row.Receipt);
            }
            savingReceipts=null;
            ExitSave.IsEnabled=ExitBack.IsEnabled=ExitWithout.IsEnabled=true;
            ExitBack.Content="返回";
        }
        if(Unsaved().Any())
        {
            saveAttempt++;
            ReviewReceipts((done==0?"":$"已保存 {done} 份。")+(warning??"待保存的记录已变化。")+
                (stop.IsCancellationRequested?"":"上方仅列出还没保存的凭证。"));
            return;
        }
        ExitBackClick(this,new());
        if(warning!=null || stop.IsCancellationRequested)
            Say("所有凭证都已保存，窗口已保留。"+warning,warning!=null);
        else Close();
    }
}
