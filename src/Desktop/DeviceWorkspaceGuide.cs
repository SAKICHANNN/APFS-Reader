using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Apfs.Reader;

namespace Apfs.Desktop;

// The guided route offers only an independent local edit or its reopening.
// Its UI never receives a physical write path, a recovery target or a hash
// entered by hand. The normal service and worker still verify all identities.
public partial class DeviceWorkspaceDialog
{
    readonly bool guided;
    sealed record Prepared(DeviceVolume Volume,string Index,string Log,string Digest,long Revision);
    Prepared? prepared;

    void SetupGuide()
    {
        Title=Heading.Text="在本机编辑";
        string title=DriveCenter.Label(device.Model).Trim();
        Source.Text=(title.Length>0?title:"Mac 硬盘")+"  ·  "+Display.Size(device.Size)+
            (device.WindowsDriveLetter is char c?$"  ·  Windows 中显示为 {c}:":"");
        Intro.Text="原硬盘只读。新建、修改和删除只在这台电脑上生效。";
        Partition.Visibility=ActionMode.Visibility=IndexFileField.Visibility=IndexDigestField.Visibility=
            LogDigestField.Visibility=DestinationField.Visibility=UsePair.Visibility=Visibility.Collapsed;
        ReadVolumes.Content="读取磁盘";
        AutomationProperties.SetName(ReadVolumes,"只读获取可用的磁盘名称，可能需要 Windows 许可");
        ModeCaption.Text="编辑方式";
        VolumeCaption.Text="要打开的磁盘";
        GuideMode.Visibility=Visibility.Visible;
        GuideMode.SelectedIndex=0;
        CodeBox.Visibility=PasteCode.Visibility=Visibility.Collapsed;
        GuideFiles.Visibility=Visibility.Visible;
        DeviceCode.IsReadOnly=true;
        AutomationProperties.SetName(LogFile,"本机改动文件");
    }

    static string VolumeLabel(DeviceVolume item,int index,IReadOnlyList<DeviceVolume> values)
    {
        static string Name(DeviceVolume v)=>DriveCenter.Label(v.Name).Trim() is {Length:>0} n?n:"未命名磁盘";
        string name=Name(item);
        bool SameName(DeviceVolume v)=>string.Equals(Name(v),name,StringComparison.OrdinalIgnoreCase);
        if(!values.Any(v=>v.VolumeId!=item.VolumeId && SameName(v)))return name;
        string counts=item.Files is ulong files && item.Folders is ulong dirs?
            $"  ·  {files:N0} 个文件  ·  {dirs:N0} 个文件夹":"";
        bool tie=values.Any(v=>v.VolumeId!=item.VolumeId && SameName(v) &&
            (counts.Length==0 || v.Files==item.Files && v.Folders==item.Folders));
        return (tie?$"第 {index+1} 项  ·  ":"")+name+counts;
    }

    void GuideChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!initialized || !guided || changing || closed)return;
        Change(()=>{IndexFile.Clear();IndexDigest.Clear();LogFile.Clear();LogDigest.Clear();});
    }

    void RefreshGuide()
    {
        var v=Selected;
        bool ready=v!=null,again=Operation==Mode.Reopen;
        GuideMode.IsEnabled=letter!=null;
        Volumes.IsEnabled=Volumes.Items.Count>0;
        VolumeDetails.Text=!ready?Volumes.Items.Count==0?
            "请点「读取磁盘」。Windows 可能请求只读许可。这一步不会开始长时间核对。":
            "请按名称和文件数选择。无法辨认时请先只读查看。":$"将在「此电脑」中显示为 {letter}:";
        LogFileField.IsEnabled=ready;
        LogFileCaption.Text=again?"上次保存在电脑上的改动文件":"改动保存在电脑的哪个位置";
        PickLogFile.Content=again?"选择文件":"选择位置";
        DeviceCodeField.Visibility=again?Visibility.Visible:Visibility.Collapsed;
        DeviceCodeField.IsEnabled=ready && LogFile.Text.Length>0;
        CodeLoaded.Visibility=loadedName!=null?Visibility.Visible:Visibility.Collapsed;
        CodeLabel.Text=loadedName==null?"":"已选择  ·  "+DriveCenter.Label(loadedName);
        Acknowledge.Visibility=Visibility.Visible;
        Acknowledge.IsEnabled=false;
        Apply.IsEnabled=false;
        Instructions.Text=again?
            "请连接原盘，选择上次的改动文件和自己保存的最新设备凭证。不要同时在其他软件中修改原盘。":
            prepared!=null?"已核对两遍，结果一致。打开前会再次检查所选硬盘，所有改动仍只保存在本机。":
            $"首次要完整读取 {Display.Size(device.Size)} 两遍，共读 {Display.Size(2m*device.Size)}，大容量盘可能需要数小时甚至一天以上。"+
            $"辅助文件约占 {Display.Size(ops.IndexBytes)}，改动另计。若硬盘有异常，请先备份，暂勿开始。";
        ConsentText.Text=again || prepared!=null?
            "我会保留原盘和本机文件，卸载后另存设备凭证。":
            "硬盘适合长时间读取。我会保持连接，期间不修改原盘。";
        AutomationProperties.SetName(Acknowledge,ConsentText.Text);
        Apply.Content=again || prepared!=null?"打开并编辑":"核对硬盘";
        GuideFiles.Text=again?"请将同名的辅助文件留在改动文件旁。其他位置请使用高级工具。":
            "请选择另一块硬盘上的本机文件夹。这里还会保存一个同名辅助文件。";
        string index="";
        string? error=null;
        if(v!=null && LogFile.Text.Length>0)
        {
            try
            {
                index=DeviceWorkspaces.CompanionIndex(v.VolumeId,LogFile.Text);
                GuideFiles.Text=(again?"同时核对  ·  ":"辅助文件  ·  ")+DriveCenter.Label(Path.GetFileName(index));
            }
            catch(Exception ex){error=Display.Error(ex);}
        }
        changing=true;
        try{IndexFile.Text=index;}
        finally{changing=false;}
        if(Running)return;
        if(letter==null){Say("没有空闲盘符。请关闭本窗口，刷新后再试。",true);return;}
        if(!ready){Say("读取磁盘信息后再选择本机文件。");return;}
        if(GuideMode.SelectedIndex is not (0 or 1)){Say("请选择编辑方式。");return;}
        if(error!=null){Say(error,true);return;}
        if(index.Length==0){Say(again?"请选择上次的改动文件。":"请在电脑上选择新的保存位置。");return;}
        if(again && loadedName==null){Say("请选择上次另存的设备凭证。");return;}
        if(again || prepared!=null)
        {
            try{_=GuideRequest(v!);}
            catch(Exception ex){Say(Display.Error(ex),true);return;}
        }
        Acknowledge.IsEnabled=true;
        Apply.IsEnabled=Acknowledge.IsChecked==true;
        Say(Apply.IsEnabled?again || prepared!=null?"原硬盘不会被写入。关闭文件后请安全卸载。":
            "准备好后点「核对硬盘」。可随时取消读取。":"请核对所选硬盘和本机位置，再勾选确认。");
    }

    DriveRequest GuideRequest(DeviceVolume volume)
    {
        if(!guided || letter is not char drive || GuideMode.SelectedIndex is not (0 or 1) ||
            DeviceWorkspaces.CompanionIndex(volume.VolumeId,LogFile.Text)!=IndexFile.Text)
            throw new IOException("磁盘或文件位置已变化，请重新选择。");
        if(GuideMode.SelectedIndex==1 && loadedName!=null && prepared==null)return Attachment(volume);
        if(GuideMode.SelectedIndex!=0 || prepared is not {} p || p.Revision!=editVersion ||
            p.Volume!=volume || p.Log!=LogFile.Text || p.Index!=IndexFile.Text)
            throw new IOException("请重新核对硬盘和本机文件。");
        return volume.Attach(device,drive,p.Index,p.Digest,p.Log,true);
    }

    async Task ApplyGuide(DeviceVolume volume)
    {
        if(!guided || letter==null || GuideMode.SelectedIndex is not (0 or 1) ||
            !Acknowledge.IsEnabled || Acknowledge.IsChecked!=true)return;
        if(prepared!=null || GuideMode.SelectedIndex==1)
        {
            Request=GuideRequest(volume);
            DialogResult=true;
            return;
        }
        string log=LogFile.Text,index=DeviceWorkspaces.CompanionIndex(volume.VolumeId,log);
        long revision=editVersion;
        if(index!=IndexFile.Text || ops.PreviewNew is not {} previewNew)
            throw new IOException("无法核对本机保存位置。");
        bool SameSelection()=>!closed && revision==editVersion && Selected==volume && LogFile.Text==log &&
            IndexFile.Text==index && GuideMode.SelectedIndex==0;
        await Run(async (cancel,progress)=>
        {
            await Task.Run(()=>previewNew(volume,log),cancel);
            cancel.ThrowIfCancellationRequested();
            if(!SameSelection())throw new IOException("保存位置已变化，未开始读取。");
            var r=await ops.Capture(volume,index,cancel,progress);
            if(r.VolumeId!=volume.VolumeId || r.ContainerId!=volume.ContainerId || r.VolumeXid!=volume.VolumeXid ||
                r.Checkpoint!=volume.Checkpoint || r.PartitionBytes!=device.Size || r.IndexBytes!=ops.IndexBytes ||
                r.IndexSha256 is not {Length:64} digest || !digest.All(char.IsAsciiHexDigit) || digest.All(c=>c=='0'))
                throw new IOException("核对结果与所选磁盘不符。请保留原件，暂勿编辑。");
            // A cancel after publication must not hide the saved index or
            // continue to a mount. Return to a separate confirmation instead.
            remember(new("分区索引",Path.GetFileName(index),volume.VolumeId,volume.Checkpoint,digest));
            if(cancel.IsCancellationRequested || !SameSelection())
                throw new IOException("辅助文件已经保存，未打开盘符。请保留文件，可从高级工具继续。");
            prepared=new(volume,index,log,digest,revision);
            Acknowledge.IsChecked=false;
        });
    }
}
