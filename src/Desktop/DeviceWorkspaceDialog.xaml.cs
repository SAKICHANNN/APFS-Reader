using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Apfs.Core;
using Apfs.Device;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

// No enumeration or elevation until the user explicitly asks to read the
// selected partition. The offscreen checks supply memory-only operations.
internal sealed record DeviceDialogOperations(long IndexBytes,
    Func<CancellationToken,IProgress<ScanProgress>,Task<IReadOnlyList<DeviceVolume>>> Volumes,
    Func<DeviceVolume,string,CancellationToken,IProgress<ScanProgress>,Task<PartitionIndexReceipt>> Capture,
    Func<DeviceRecoveryRequest,DeviceVolume,CancellationToken,IProgress<ScanProgress>,Task<WorkspaceRecoveryResult>> Preview,
    Func<DeviceRecoveryRequest,DeviceVolume,CancellationToken,IProgress<ScanProgress>,Task<WorkspaceRecoveryResult>> Recover)
{
    internal Action<DeviceVolume,string>? PreviewNew {get;init;}
    internal static DeviceDialogOperations For(Target target)
    {
        var service=new DeviceWorkspaces(target);
        return new(service.IndexBytes,service.VolumesAsync,(v,path,c,p)=>service.CaptureAsync(v,path,null,c,p),
            service.PreviewAsync,service.RecoverAsync){PreviewNew=service.PreviewNewPair};
    }
}

internal sealed record DeviceReceipt(string Kind,string FileName,Guid Volume,ulong Checkpoint,string Sha256,
    DeviceWorkspaceReceipt? Pair=null)
{
    public DateTimeOffset Created {get;}=DateTimeOffset.Now;
    public string Label=>$"{Created:HH:mm:ss}  ·  {Kind}  ·  {DriveCenter.Label(FileName)}  ·  检查点 {Checkpoint}";
    public override string ToString()=>Label;
}

public partial class DeviceWorkspaceDialog:Window
{
    enum Mode { Index,Create,Reopen,Review }
    sealed record Choice(DeviceVolume Volume,string? Caption=null)
    {
        public string Label=>Caption??$"{DriveCenter.Label(Volume.Name)}  ·  版本 {Volume.VolumeXid}";
        public string Hint=>$"{Label}\n{Volume.VolumeId:D}";
        public override string ToString()=>Label;
    }

    readonly Target device;
    readonly char? letter;
    readonly DeviceDialogOperations ops;
    readonly Action<DeviceReceipt> remember;
    bool initialized,changing,closed,closeAfter;
    CancellationTokenSource? busy;
    Mode Operation=>guided?(GuideMode.SelectedIndex==1?Mode.Reopen:prepared!=null?Mode.Create:Mode.Index):
        (Mode)ActionMode.SelectedIndex;
    bool Paired=>Operation==Mode.Reopen && (guided || UsePair.IsChecked==true);
    DeviceVolume? Selected=>(Volumes.SelectedItem as Choice)?.Volume;
    internal DriveRequest? Request {get;private set;}
    internal bool Running=>busy!=null;

    internal DeviceWorkspaceDialog(Target device,char? letter,DeviceVolume? current,Action<DeviceReceipt> remember,
        DeviceDialogOperations? operations=null,bool guided=false)
    {
        this.guided=guided;
        this.device=device;
        this.letter=letter;
        this.remember=remember;
        ops=operations??DeviceDialogOperations.For(device);
        InitializeComponent();
        var area=SystemParameters.WorkArea;
        MinWidth=Math.Min(MinWidth,Math.Max(420,area.Width-20));
        MinHeight=Math.Min(MinHeight,Math.Max(320,area.Height-20));
        Width=Math.Clamp(area.Width-48,MinWidth,Math.Max(MinWidth,Width));
        Height=Math.Clamp(area.Height-55,MinHeight,Math.Max(MinHeight,Height));
        Source.Text=$"{DriveCenter.Label(device.ToString())}  ·  {Display.Size(device.Size)}";
        Source.ToolTip=Source.Text;
        Partition.Text=$"分区  {device.PartitionId:D}";
        ActionMode.SelectedIndex=0;
        if(guided)SetupGuide();
        if(current!=null && current.PartitionId==device.PartitionId)
            SetVolumes([current]);
        initialized=true;
        ApplyContrast(SystemParameters.HighContrast);
        SourceInitialized+=(_,_)=>SystemParameters.StaticPropertyChanged+=SystemChanged;
        Closed+=(_,_)=>{closed=true;SystemParameters.StaticPropertyChanged-=SystemChanged;};
        Loaded+=(_,_)=>{if(Selected==null)ReadVolumes.Focus();else ActionMode.Focus();};
        Refresh();
    }

    void SystemChanged(object? sender,PropertyChangedEventArgs e)
    {
        if(e.PropertyName==nameof(SystemParameters.HighContrast) && !closed)ApplyContrast(SystemParameters.HighContrast);
    }

    internal void ApplyContrast(bool high)
    {
        foreach(string key in new[]{"Ink","Muted","Amber","Accent","Rule","Paper"})
        {
            if(high)Resources[key]=key=="Paper"?SystemColors.WindowBrush:SystemColors.WindowTextBrush;
            else Resources.Remove(key);
        }
        Resources["Sheet"]=high?SystemColors.WindowBrush:Brushes.White;
        Resources["IconTile"]=high?SystemColors.WindowBrush:new SolidColorBrush(Color.FromRgb(227,237,255));
        foreach(var control in new Control[]{ReadVolumes,Volumes,ActionMode,GuideMode,IndexFile,PickIndexFile,IndexDigest,
            UsePair,PickCode,PasteCode,DeviceCode,LogFile,PickLogFile,LogDigest,Destination,PickDestination,Acknowledge,Receipt,Copy,Use,Apply,Back})
        {
            if(high)control.Style=new Style(control.GetType());
            else if(control==Apply)control.Style=(Style)FindResource("Primary");
            else control.ClearValue(StyleProperty);
        }
        foreach(var combo in new[]{Volumes,ActionMode,GuideMode})
            combo.ItemContainerStyle=high?new Style(typeof(ComboBoxItem)):null;
    }

    void SetVolumes(IReadOnlyList<DeviceVolume> values)
    {
        if(values.Any(v=>v.PartitionId!=device.PartitionId || v.VolumeId==Guid.Empty) ||
            values.DistinctBy(v=>v.VolumeId).Count()!=values.Count)
            throw new IOException("收到的卷列表与分区不符或有重复标识。请重新检测。");
        Volumes.ItemsSource=values.Select((v,i)=>new Choice(v,guided?VolumeLabel(v,i,values):null)).ToArray();
        Volumes.SelectedIndex=values.Count==1?0:-1;
    }

    void SelectVolume(object sender,SelectionChangedEventArgs e)
    {
        if(!initialized || changing)return;
        Change(()=>{IndexFile.Clear();IndexDigest.Clear();LogFile.Clear();LogDigest.Clear();Destination.Clear();});
    }

    void SelectMode(object sender,SelectionChangedEventArgs e)
    {
        if(!initialized || changing)return;
        Change(()=>
        {
            if(Operation==Mode.Index || e.RemovedItems.Contains(ActionMode.Items[0]))
            {
                IndexFile.Clear();
                IndexDigest.Clear();
            }
            if(Operation is Mode.Index or Mode.Create || e.RemovedItems.Contains(ActionMode.Items[1]))LogFile.Clear();
            LogDigest.Clear();
            Destination.Clear();
        });
    }

    void Edit(object sender,TextChangedEventArgs e)
    {
        if(!initialized || changing)return;
        Change(()=>
        {
            if(sender==IndexFile)IndexDigest.Clear();
            if(sender==IndexFile || sender==LogFile || sender==IndexDigest)LogDigest.Clear();
        },sender==DeviceCode);
    }

    void PairMode(object sender,RoutedEventArgs e)
    {
        if(!initialized || changing || closed || Running)return;
        Change(()=>{IndexDigest.Clear();LogDigest.Clear();});
    }

    void Change(Action change,bool keepCode=false)
    {
        editVersion++;
        changing=true;
        try
        {
            loadedName=null;
            prepared=null;
            ResetResult();
            Acknowledge.IsChecked=false;
            if(!keepCode)DeviceCode.Clear();
            if(Operation!=Mode.Reopen)UsePair.IsChecked=false;
            change();
        }
        finally{changing=false;}
        Refresh();
    }

    void Consent(object sender,RoutedEventArgs e)
    {
        if(initialized && !changing && !Running)Refresh();
    }

    void BrowseClick(object sender,RoutedEventArgs e)
    {
        if(Running || closed)return;
        bool index=sender==PickIndexFile,copy=sender==PickDestination;
        var box=index?IndexFile:copy?Destination:LogFile;
        bool save=index?Operation==Mode.Index:copy || Operation==Mode.Create || guided && Operation==Mode.Index;
        string ext=index?".apfsidx":".apfswork";
        try
        {
            FileDialog picker=save?new SaveFileDialog
            {
                CreateTestFile=false,CreatePrompt=false,OverwritePrompt=false,AddExtension=true,
                FileName=(index?"分区索引":copy?"恢复副本":"本地改动")+ext
            }:new OpenFileDialog{Multiselect=false,CheckFileExists=true};
            picker.Title=save?"选择新文件名，已有文件不会被覆盖":index?"选择已核对的分区索引":"选择已有工作区";
            picker.DereferenceLinks=false;
            picker.AddToRecent=false;
            picker.DefaultExt=ext;
            picker.Filter=(index?"分区索引|*":"本地工作区|*")+ext;
            if(picker.ShowDialog(this)==true)box.Text=picker.FileName;
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    void Say(string text,bool warning=false)
    {
        Message.SetResourceReference(TextBlock.ForegroundProperty,warning?"Amber":"Muted");
        Message.Text=DriveCenter.Label(text);
    }

    DeviceRecoveryRequest Recovery(DeviceVolume volume)=>new(volume.VolumeId,IndexFile.Text,
        IndexDigest.Text,LogFile.Text,Destination.Text.Length==0?null:Destination.Text);

    DriveRequest Attachment(DeviceVolume volume)
    {
        if(letter==null)throw new ArgumentException("请返回盘符管理，选择空闲盘符并检查 WinFsp。");
        if(Paired)
        {
            var receipt=DeviceWorkspaceReceipt.Parse(DeviceCode.Text);
            if(!receipt.Matches(device,volume))
                throw new ArgumentException("回执与分区、容器、当前卷或版本不符。请核对原盘及上次卸载的回执。");
            return receipt.Reopen(device,volume.VolumeId,letter.Value,IndexFile.Text,LogFile.Text);
        }
        return volume.Attach(device,letter.Value,IndexFile.Text,IndexDigest.Text,LogFile.Text,
            Operation==Mode.Create,Operation==Mode.Create?null:LogDigest.Text);
    }

    void Refresh()
    {
        if(!initialized || changing || closed)return;
        if(guided){RefreshGuide();return;}
        bool index=Operation==Mode.Index,create=Operation==Mode.Create,review=Operation==Mode.Review;
        bool publishing=preview is {Result.Generation:>0,Source.Destination:not null};
        bool ready=Selected!=null;
        IndexFileField.IsEnabled=LogFileField.IsEnabled=IndexDigestField.IsEnabled=LogDigestField.IsEnabled=
            DestinationField.IsEnabled=ready;
        Acknowledge.IsEnabled=ready && !completed;
        IndexFileCaption.Text=index?"新索引的保存位置":"已核对的分区索引";
        PickIndexFile.Content=index?"保存位置":"选择索引";
        LogFileCaption.Text=create?"新工作区的保存位置":"已有工作区";
        PickLogFile.Content=create?"保存位置":"选择文件";
        UsePair.Visibility=Operation==Mode.Reopen?Visibility.Visible:Visibility.Collapsed;
        UsePair.IsEnabled=ready;
        DeviceCodeField.Visibility=Paired?Visibility.Visible:Visibility.Collapsed;
        CodeBox.Visibility=loadedName==null?Visibility.Visible:Visibility.Collapsed;
        CodeLoaded.Visibility=loadedName!=null?Visibility.Visible:Visibility.Collapsed;
        CodeLabel.Text=loadedName==null?"":"已选择  ·  "+DriveCenter.Label(loadedName);
        DeviceCodeField.IsEnabled=ready && IndexFile.Text.Length>0 && LogFile.Text.Length>0;
        LogFileField.Visibility=index?Visibility.Collapsed:Visibility.Visible;
        IndexDigestField.Visibility=index || Paired?Visibility.Collapsed:Visibility.Visible;
        LogDigestField.Visibility=Operation==Mode.Reopen && !Paired?Visibility.Visible:Visibility.Collapsed;
        DestinationField.Visibility=review?Visibility.Visible:Visibility.Collapsed;
        DestinationCaption.Text="恢复副本的新路径（仅检查可留空）";
        Volumes.IsEnabled=Volumes.Items.Count>0;
        VolumeDetails.Text=Selected is {} v?$"卷  {v.VolumeId:D}   ·   检查点 {v.Checkpoint}":
            Volumes.Items.Count==0?"点击「读取卷列表」，在 Windows 提示时确认只读访问。":"分区中有多个当前卷，请明确选择一个。";
        Instructions.Text=Operation switch
        {
            Mode.Index=>$"分区大小 {Display.Size(device.Size)}，将完整读取两遍，共读 {Display.Size(2m*device.Size)}。索引约占 {Display.Size(ops.IndexBytes)}。"+
                "大容量盘可能需要数小时或更久。若硬盘有异常，请先抢救重要文件。索引用于复核源数据，不能代替备份。",
            Mode.Create=>"只在本地工作区记录增删改。使用未改变的原盘，编辑期间请勿通过其他程序写入原分区。",
            Mode.Reopen when Paired=>"选择原索引和工作区，再选择上次保存的设备凭证或粘贴回执。请使用自己保管的最新凭证。",
            Mode.Reopen=>"请使用建索引和上次卸载时分别保存的摘要。缺少工作区摘要时，可以先选「检查与恢复」。",
            _=>"预览会完整复读原工作区。另存仅保留完整提交，最后的编辑可能缺失。保留原件和索引，摘要无法证明日志未回退。"
        };
        Acknowledge.Visibility=review && !publishing?Visibility.Collapsed:Visibility.Visible;
        ConsentText.Text=index?"我已确认硬盘适合长时间读取，建索引期间不会修改原盘。":
            review?"我已核对预览，接受可能缺少最近的编辑，另存到新的工作区。":
            "保留原盘、索引和工作区。我会在卸载后另行保存回执或两项摘要。";
        Apply.Content=Operation switch
        {
            Mode.Index=>"核对并建立索引",
            Mode.Review=>publishing?"另存恢复副本":"只读预览",
            _=>letter==null?"挂载工作区":$"挂载到 {letter}:"
        };
        Apply.IsEnabled=false;
        if(Running)return;
        if(completed)
        {
            Say("请将本次摘要另行保存。关闭本窗口后，仍可在盘符管理中查看本次回执。");
            return;
        }
        if(!ready)
        {
            Say(Volumes.Items.Count==0?"读取卷列表只检查卷信息，不会自动创建索引或挂载。":"请确认卷名和版本，再选择文件。");
            return;
        }
        try
        {
            if(!CanProceed())return;
            if(Acknowledge.Visibility==Visibility.Visible && Acknowledge.IsChecked!=true)
            {
                Say(Paired?"回执与所选卷版本一致。挂载前还会核对索引和工作区。请确认选择。":"请核对所选操作和文件，并勾选确认。");
                return;
            }
            Apply.IsEnabled=true;
            Say(review && !publishing?"预览只核对现有文件，不创建副本。":Operation==Mode.Reopen?
                "原盘只读。挂载后对文件的修改将追加到所选本地工作区。":"将请求 Windows 确认只读访问。已有文件不会被覆盖。");
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    bool CanProceed()
    {
        var volume=Selected??throw new ArgumentException("请先选择一个当前卷。");
        if(IndexFile.Text.Length==0)
        {
            Say(Operation==Mode.Index?"请选择新的 .apfsidx 文件位置。":"请选择保存的 .apfsidx 文件。");
            return false;
        }
        Session.ValidatePartitionIndexRequest(volume.VolumeId,IndexFile.Text);
        if(Operation==Mode.Index)return true;
        if(!Paired && IndexDigest.Text.Length==0){Say("请输入建索引时保存的完整 SHA-256。");return false;}
        if(LogFile.Text.Length==0){Say("请选择 .apfswork 文件。");return false;}
        if(Operation==Mode.Review)
        {
            var current=Recovery(volume);
            current.Validate(false);
            if(preview==null)return true;
            if(preview.Source!=current || preview.Volume!=volume)throw new IOException("选择已改变，请重新预览。");
            if(preview.Result.Generation==0){Say("工作区只有文件头，没有可另存的提交。");return false;}
            if(current.Destination==null){Say("已完成只读检查。如需另存，请指定新的工作区文件并重新预览。");return false;}
            (current with{ExpectedWorkspace=preview.Result.SourceSha256}).Validate(true);
            return true;
        }
        if(Paired && DeviceCode.Text.Length==0){Say("请选择上次保存的设备凭证，或粘贴完整回执。");return false;}
        if(!Paired && Operation==Mode.Reopen && LogDigest.Text.Length==0){Say("请输入上次卸载时保存的工作区 SHA-256。");return false;}
        _=Attachment(volume);
        return true;
    }
}
