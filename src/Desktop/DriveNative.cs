using System.IO;
using System.Windows;
using Apfs.Reader;
using Apfs.Mount;
using Microsoft.Win32;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    // Full paths stay in the initiating window. Another window can detach a
    // verified session but does not infer the directory from a display name.
    readonly Dictionary<Guid,(Guid Output,string Path,string Backing)> nativeTargets=[];

    readonly Dictionary<string,(string Digest,string? HistoryKey)> previousImages=new(StringComparer.OrdinalIgnoreCase);
    string? displayedDigest;

    sealed record Publication(string Name,Guid Volume,int Xid,string Digest,string? Key,NativeVolumeReceipt? Receipt,bool WholeDisk=false)
    {
        public string Label {get;}=$"{DateTimeOffset.Now:HH:mm:ss}  ·  镜像  ·  {DriveCenter.Label(Name)}  ·  检查点 {Xid}";
        public override string ToString()=>Label;
    }

    void DisplayReceipt(object item)
    {
        HistoryRows.Items.Insert(0,item);
        HistoryRows.SelectedIndex=0;
        RefreshSaved();
        DeviceHistory.Visibility=Visibility.Visible;
    }

    readonly HashSet<NativeVolumeReceipt> exported=[];
    void RefreshSaved()
    {
        if(HistoryRows.Items.Count==0)return;
        HomeSaved.Visibility=Visibility.Collapsed;
        HomeSavedTitle.Text=HomeSavedHint.Text="";
        HistoryPanel.Header=$"保存回执  ·  {HistoryRows.Items.Count} 条   关闭窗口前请另行保存";
        if(!Everyday)return;
        if(SelectedDeviceReceipt is {} pair){ShowSavedDevice(pair);return;}
        if(SelectedReceipt is not {} receipt || HistoryRows.SelectedItem is not Publication item)return;
        bool done=exported.Contains(receipt);
        HomeSaved.Visibility=Visibility.Visible;
        HomeSavedTitle.Text="已保存  ·  "+Label(item.Name);
        HomeSavedHint.Text=done?"凭证已另存。下次点「继续编辑本机盘」，选择磁盘文件和对应凭证。":
            "下次编辑需要凭证。请在关闭窗口前把它另存到可信的位置，与磁盘文件分开保管。";
        HomeExport.Content=done?"再存一份凭证":"保存编辑凭证";
        HistoryPanel.Header=$"详细信息和其他保存记录  ·  {HistoryRows.Items.Count} 条";
    }

    internal void RememberPublication(DriveStatus ended)
    {
        if(!NativeVolumes.HasPublicationReceipt(ended))
            throw new IOException("没有完整的镜像卸载回执。请保留来源和工作区。");
        DisplayReceipt(new Publication(ended.NativeTargetName!,ended.NativeVolumeId!.Value,ended.NativeXid!.Value,
            ended.NativeDiskSha256??ended.NativeSha256!,ended.NativeHistoryKey,
            ended.NativeXid is not >=2?null:ended.NativeDisk!=null?
                NativeVolumeReceipt.CaptureDisk(ended):NativeVolumeReceipt.Capture(ended),
            WholeDisk:ended.NativeDisk!=null));
        closing=false;
    }

    internal NativeVolumeReceipt? SelectedReceipt=>HistoryRows.SelectedItem is Publication {Receipt:{} receipt} image &&
        image.Digest==SavedDigest.Text && (image.Key??"")==SavedKey.Text?receipt:null;

    async void ExportReceiptClick(object sender,RoutedEventArgs e)
    {
        if(sender==HomeExport && Everyday && SelectedDeviceReceipt!=null){ExportDeviceClick(sender,e);return;}
        if(running!=null || closing || SelectedReceipt is not {} receipt)return;
        try
        {
            var picker=new SaveFileDialog
            {
                AddToRecent=false,DereferenceLinks=false,CreateTestFile=false,CreatePrompt=false,OverwritePrompt=false,
                AddExtension=true,DefaultExt=".apfsreceipt",Filter="APFS 镜像回执|*.apfsreceipt",
                FileName=$"APFS-{receipt.Xid}-{receipt.Sha256[..12]}.apfsreceipt",
                Title=Everyday?"保存编辑凭证，请与磁盘文件分开保管":"另存到可信的本机 NTFS 位置，请与镜像分开保管"
            };
            if(picker.ShowDialog(this)!=true || running!=null || closing)return;
            if(!ReferenceEquals(SelectedReceipt,receipt))throw new IOException("所选回执已变化，请重新选择。");
            await ExportVolumeReceipt(receipt,picker.FileName);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }

    internal Task ExportVolumeReceipt(NativeVolumeReceipt receipt,string path)=>Run(async cancel=>
    {
        if(!ReferenceEquals(SelectedReceipt,receipt))throw new IOException("所选回执已变化，请重新选择。");
        Say(Everyday?"正在保存和核对编辑凭证…":"正在另存并回读核对镜像回执…");
        await Task.Run(()=>receipt.SaveNew(path,cancel),cancel);
        exported.Add(receipt);
        RefreshSaved();
        Say(Everyday?"编辑凭证已另存并核对。请妥善保管。":$"已另存第 {receipt.Xid} 个检查点的回执。继续编辑时选择镜像，再点「载入回执」。");
    });

    internal string? SelectedCode=>HistoryRows.SelectedItem switch
    {
        Publication {Key:{} key} image when image.Digest==SavedDigest.Text && key==SavedKey.Text=>key,
        DeviceReceipt {Pair:{} pair} when pair.WorkspaceSha256==SavedDigest.Text && pair.Encode()==SavedKey.Text=>SavedKey.Text,
        _=>null
    };

    void CopyKeyClick(object sender,RoutedEventArgs e)
    {
        if(SelectedCode is not {} key)return;
        try{Clipboard.SetText(key);CopyKey.Content="已复制";}
        catch(System.Runtime.InteropServices.ExternalException){CopyKey.Content="重试复制";}
    }

    void CopyDigestClick(object sender,RoutedEventArgs e)
    {
        if(displayedDigest is not {Length:64} digest || !Notice.Text.Contains(digest,StringComparison.Ordinal))return;
        try{Clipboard.SetText(digest);CopyDigest.Content="已复制";}
        catch(System.Runtime.InteropServices.ExternalException){CopyDigest.Content="重试复制";}
    }

    internal NewVolumeDialog ResumeDialog()
    {
        var request=(Sources.SelectedItem as DriveChoice)?.Request;
        string image=request is {Device:null,Demo:false,Images:[var path],Checkpoint:null,Snapshot:null} &&
            (path.EndsWith(".apfs",StringComparison.OrdinalIgnoreCase) ||
             path.EndsWith(".img",StringComparison.OrdinalIgnoreCase))?path:"";
        if(Everyday)
        {
            // A saved name never establishes a directory. Preselect only
            // a unique full path already bound in this window to this output.
            image="";
            if(HistoryRows.SelectedItem is Publication saved && SelectedReceipt is {} trusted)
            {
                var paths=previousImages.Where(p=>p.Value.Digest==trusted.Sha256 &&
                    Path.GetFileName(p.Key)==saved.Name && p.Value.HistoryKey==trusted.HistoryKey).Take(2).ToArray();
                if(paths.Length==1)image=paths[0].Key;
            }
        }
        var dialog=new NewVolumeDialog(Everyday?null:SelectedLetter(),NativeVolumes.CapacityBytes,
            NativeVolumes.Preview,unverified,simple:Everyday){Owner=this};
        dialog.ContinueFrom(image,p=>previousImages.TryGetValue(p,out var saved)?saved.Digest:null,
            (p,digest)=>previousImages.TryGetValue(p,out var saved) && saved.Digest==digest?saved.HistoryKey:null);
        return dialog;
    }

    async void ContinueNativeClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing || pendingRecovery!=null)return;
        try
        {
            if(MountRuntime.Version==null)throw new IOException("请先安装 WinFsp x64 及配套组件，再打开可编辑的磁盘。");
            var dialog=ResumeDialog();
            if(dialog.ShowDialog()!=true || dialog.ResumePlan is not {} plan)return;
            await StartVolume(dialog.Destination,dialog.SizeMiB,dialog.VolumeLabel,dialog.Letter,plan,
                dialog.PreservingHistory,dialog.SelectedHistoryKey);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }

    async void NativeClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing || pendingRecovery!=null)return;
        try
        {
            if(MountRuntime.Version==null)throw new IOException("请先安装 WinFsp x64 及配套组件，再新建磁盘。");
            var dialog=new NewVolumeDialog(Everyday?null:SelectedLetter(),NativeVolumes.CapacityBytes,
                NativeVolumes.Preview,unverified,simple:Everyday){Owner=this};
            if(dialog.ShowDialog()!=true)return;
            await StartVolume(dialog.Destination,dialog.SizeMiB,dialog.VolumeLabel,dialog.Letter,
                createDisk:dialog.CreateDisk);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }

    internal Task StartVolume(string path,int size,string label,char letter,NativeResumePlan? prior=null,
        bool continueHistory=false,string? historyKey=null,bool createDisk=false)=>Run(async cancel=>
    {
        if(Everyday)EndHomeSelection();
        Say(Everyday?(prior==null?$"正在本机创建 {letter}:，请勿移动相关文件。":$"正在核对原件并创建新版本 {letter}:，请勿移动相关文件。"):continueHistory?$"正在核对 {letter}: 的原件和历史…":$"正在准备 {letter}: 的底本和可写新卷…");
        var owner=running;
        bool complete=false;
        var progress=new Progress<string>(p=>
        {
            if(!complete && !Everyday && owner==running && !cancel.IsCancellationRequested)Say(p);
        });
        DriveStatus drive;
        try
        {
            if(createDisk && (prior!=null || Everyday) || continueHistory && prior==null || !continueHistory && historyKey!=null ||
                prior!=null && (prior.MiB!=size || prior.Label!=label))
                throw new InvalidOperationException("来源卷信息已变化。请重新核对。");
            drive=createDisk?await NativeVolumes.StartDiskAsync(path,size,label,letter,cancel:cancel,progress:progress):
                prior==null?await NativeVolumes.StartAsync(path,size,label,letter,cancel,progress):
                continueHistory?await NativeVolumes.ContinueAsync(prior,path,letter,cancel,progress,historyKey):
                await NativeVolumes.ResumeAsync(prior,path,letter,cancel,progress);
        }
        catch(OperationCanceledException)
        {
            Say("已取消。请刷新盘符列表并保留来源镜像及已创建的工作区。",true);
            return;
        }
        finally{complete=true;}
        nativeTargets.Add(drive.SessionId,(drive.NativeVolumeId!.Value,path,
            continueHistory?prior!.Image:NativeVolumes.BasePath(path)));
        try
        {
            await Populate(CancellationToken.None);
            var card=Cards.Items.OfType<DriveCard>().SingleOrDefault(x=>x.Status.SessionId==drive.SessionId);
            if(card==null || !DriveController.SameConnection(drive,card.Status) || card.Status.NativeVolumeId!=drive.NativeVolumeId ||
                card.Status.VolumeSerialNumber!=drive.VolumeSerialNumber || card.Status.Letter!=letter ||
                card.Status.NativePreviousSha256!=prior?.Sha256 || card.Status.NativeDisk!=drive.NativeDisk ||
                card.Status.NativeHistoryStartXid!=(continueHistory?prior!.Xid:null))
                throw new IOException("可写盘的会话已变化。");
            Cards.UpdateLayout();
            (Cards.ItemContainerGenerator.ContainerFromItem(card) as FrameworkElement)?.BringIntoView();
            if(Everyday)
            {
                if(closing || cancel.IsCancellationRequested)
                {
                    closing=false;
                    Say($"{letter}: 已创建。可从下方打开，完成后请点「卸载并保存」。");
                    return;
                }
                await RevealChecked(card.Status,cancel);
                Say($"已请求打开 {letter}:。完成后请关闭文件，点「卸载并保存」。");
                return;
            }
            Say($"{letter}: 已挂载。可在资源管理器中编辑普通文件。关闭文件并选择「卸载并保存」后生成 {Label(Path.GetFileName(path))}。");
        }
        catch(Exception e)
        {
            closing=false;
            Say($"{letter}: 已创建，但未能确认打开。请刷新后核对磁盘。"+
                (e is OperationCanceledException?"":Display.Error(e)),true);
        }
    });

    void RememberNative(DriveStatus ended)
    {
        if(ended.NativeSha256 is not {Length:64} || !nativeTargets.Remove(ended.SessionId,out var known) ||
            ended.NativeVolumeId!=known.Output || Path.GetFileName(known.Path)!=ended.NativeTargetName)return;
        if(ended.NativeXid>=2)previousImages[known.Path]=(ended.NativeDiskSha256??ended.NativeSha256,ended.NativeHistoryKey);
        if(ended.NativeDisk!=null)return;
        string log=NativeVolumes.WorkspacePath(known.Path);
        if(NativeImages.HasImageWorkspaceReceipt(ended) && Path.GetFileName(log)==ended.WorkspaceName &&
            Path.GetFileName(known.Backing)==ended.SourceName)
            closedLogs[log]=new(known.Backing,log,ended.WorkspaceSha256);
        // A drive can also be released from Home. Do not replace an advanced
        // draft or switch views merely because its publication was verified.
        if(Everyday)return;
        AddImage(known.Path);
        LocalChanges.IsChecked=false;
        ReviewSpace.IsChecked=true;
    }
}
