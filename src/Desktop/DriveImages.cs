using System.IO;
using System.Windows;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    readonly Dictionary<Guid,ImageInputs> localSessions=[];
    readonly Dictionary<string,ImageInputs> closedLogs=new(StringComparer.OrdinalIgnoreCase);

    sealed record ImageLog(string Image,string File,Guid Volume,long Generation,string Digest)
    {
        public string Label {get;}=$"{DateTimeOffset.Now:HH:mm:ss}  ·  镜像工作区  ·  {DriveCenter.Label(File)}  ·  第 {Generation:N0} 次提交";
        public override string ToString()=>Label;
    }

    internal void RememberImageLog(DriveStatus status)
    {
        if(!NativeImages.HasImageWorkspaceReceipt(status))
            throw new IOException("这次卸载未能确认工作区摘要。请保留原件和工作区。");
        DisplayReceipt(new ImageLog(status.SourceName,status.WorkspaceName!,status.VolumeId,
            status.WorkspaceGeneration,status.WorkspaceSha256!));
        closing=false;
    }

    ImageInputs? CurrentImage()
    {
        if(Sources.SelectedItem is not DriveChoice {Review:false,Request:var request} ||
            request.Demo || request.Device!=null || request.Images.Length!=1 || request.Snapshot!=null ||
            request.Checkpoint is 0 or >int.MaxValue ||
            request.ExpectedVolumeXid!=null && request.ExpectedVolumeXid!=request.Checkpoint ||
            createLog || logPath==null || LocalChanges.IsChecked!=true)
            return null;
        string image=request.Images[0];
        if(!Path.IsPathFullyQualified(image) || !image.EndsWith(".apfs",StringComparison.OrdinalIgnoreCase))
            return null;
        if(closedLogs.TryGetValue(logPath,out var bound) &&
            image.Equals(bound.Image,StringComparison.OrdinalIgnoreCase))return bound;
        return new(image,logPath);
    }

    void RefreshImageAction()
    {
        var pair=CurrentImage();
        SaveImage.Visibility=pair==null?Visibility.Collapsed:Visibility.Visible;
        SaveImage.ToolTip=pair?.Expected==null?
            "先卸载，再将本程序创建的标准新卷和工作区另存为独立的 APFS 镜像。":
            "已保留上次卸载的摘要。会在另存前再次核对完整工作区。";
    }

    void StartedImage(DriveStatus status)
    {
        if(!status.ReadOnly && CurrentImage() is {} pair)
        {
            closedLogs.Remove(pair.Workspace);
            localSessions[status.SessionId]=pair with{Expected=null};
        }
    }

    internal bool RememberFinal(DriveStatus status)
    {
        if(status.ReadOnly || status.WorkspaceSha256 is not {Length:64} digest ||
            !digest.All(char.IsAsciiHexDigit) || !localSessions.Remove(status.SessionId,out var pair))
            return false;
        closedLogs[pair.Workspace]=pair with{Expected=digest};
        RefreshImageAction();
        return true;
    }

    internal ImageDialog NewImageDialog(bool save)
    {
        var pair=save?CurrentImage()??throw new IOException("请先选择本程序创建的原镜像和已卸载的工作区。"):null;
        return new(pair){Owner=this};
    }

    internal ImageDialog NewSaveDialog(DriveStatus drive)
    {
        if(!NativeImages.CanDetachAndSave(drive))
            throw new IOException("该盘符不符合另存条件。请先刷新盘符列表。");
        return new(new(drive.SourceName,drive.WorkspaceName!,Live:drive)){Owner=this};
    }

    async void DetachAndSaveClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing || sender is not FrameworkElement{DataContext:DriveCard card})return;
        try
        {
            var dialog=NewSaveDialog(card.Status);
            bool choose=dialog.ShowDialog()==true;
            await AfterSave(dialog,choose);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }

    internal Task AfterSave(ImageDialog dialog,bool choose)=>Run(async _=>
    {
        string? outcome=null;
        bool reminder=false;
        if(dialog.Detached is {} pair)
        {
            RememberImageLog(pair.Status);
            localSessions.Remove(pair.Status.SessionId);
            closedLogs[pair.Workspace]=new(pair.Image,pair.Workspace,pair.Status.WorkspaceSha256);
            if(choose && dialog.Result is {} result)ChooseResult(result);
            else if(dialog.Result==null)
            {
                // Recover the offline pair even if the window that originally
                // mounted this drive was closed. Never reconnect it automatically.
                AddImage(pair.Image);
                LocalChanges.IsChecked=true;
                SelectLog(pair.Workspace,false);
                outcome=$"{pair.Status.Letter}: 已卸载，未完成另存。原镜像和工作区已选中，可点「另存 APFS 镜像」重试。";
            }
            else outcome=$"{pair.Status.Letter}: 已卸载，新镜像已核验并保存在 {Label(dialog.Result.Path)}。";
            reminder=DriveCard.ReviewHint(pair.Status)!="";
            if(reminder)outcome=WithReadReminder(pair.Status,outcome??Notice.Text);
        }
        try
        {
            await Populate(CancellationToken.None);
            if(outcome!=null)Say(outcome,reminder || dialog.Result==null);
        }
        catch(Exception ex){Say((outcome??"")+"列表更新失败。"+Display.Error(ex),true);}
    },false);

    internal void ChooseResult(ImageResult result)
    {
        AddImage(result.Path);
        bool blank=result.Generation==null;
        LocalChanges.IsChecked=blank;
        Say(blank?"新镜像已核验。请点「新建工作区」，选好本地改动文件后即可挂载编辑。":
            "新镜像已核验。可以直接只读挂载，或新建工作区继续编辑。");
        if(blank)NewLog.Focus();
        else Sources.Focus();
    }

    void ImageClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing)return;
        try
        {
            var dialog=NewImageDialog(sender==SaveImage);
            if(dialog.ShowDialog()==true && dialog.Result is {} result)ChooseResult(result);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }
}
