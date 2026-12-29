using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

public partial class NewVolumeDialog:Window
{
    sealed record SizeChoice(int MiB,long Bytes,bool Simple)
    {
        public override string ToString()=>Simple?Space(Bytes):MiB>=1024 && MiB%1024==0?$"{MiB/1024} GiB":$"{MiB} MiB";
    }
    sealed record Selection(string Target,string Label,char Drive,int MiB,bool Continue,string? HistoryKey,bool Disk);

    static readonly UTF8Encoding Strict=new(false,true);
    readonly Action<string,int> preflight;
    readonly List<SizeChoice> sizes=[];
    Selection? selection;
    internal bool CreateDisk {get;private set;}
    bool initialized,checking,closed;
    internal string Destination {get;private set;}="";
    internal string VolumeLabel {get;private set;}="";
    internal int SizeMiB {get;private set;}
    internal char Letter {get;private set;}

    // capacity returns usable bytes for a size in MiB. The only filesystem
    // checks (including the injected flat image preflight) must never create or mount.
    readonly HashSet<char> excluded;
    internal NewVolumeDialog(char? preferred,Func<int,long> capacity,Action<string,int> preflight,
        IReadOnlySet<char>? unverified=null,bool simple=false)
    {
        excluded=unverified==null?[]:new(unverified);
        ArgumentNullException.ThrowIfNull(capacity);
        this.preflight=preflight??throw new ArgumentNullException(nameof(preflight));
        this.simple=simple;
        InitializeComponent();
        if(simple)SimpleLabels();
        else DiskMode.Visibility=Visibility.Visible;
        var work=SystemParameters.WorkArea;
        MinWidth=Math.Min(MinWidth,Math.Max(430,work.Width-18));
        MinHeight=Math.Min(MinHeight,Math.Max(340,work.Height-18));
        Width=Math.Clamp(work.Width-52,MinWidth,Math.Max(MinWidth,Width));
        Height=Math.Clamp(work.Height-65,MinHeight,Math.Max(MinHeight,Height));
        foreach(int mib in NativeVolumes.SizesMiB)
        {
            long bytes=capacity(mib);
            if(bytes<=0 || bytes%4096!=0 || bytes>((long)mib<<20))
                throw new InvalidDataException("无法确认新卷可用空间，已停止新建。");
            sizes.Add(new SizeChoice(mib,bytes,simple));
        }
        Capacity.ItemsSource=sizes;
        if(simple)Capacity.SelectedItem=Capacity.Items.Cast<SizeChoice>().Single(c=>c.MiB==512);
        else Capacity.SelectedIndex=1;
        RefreshLetters(preferred,initial:true);
        Colors();
        Loaded+=(_,_)=>{if(SelectingPrevious)FocusPrevious();else if(simple)ChoosePath.Focus();else FullPath.Focus();};
        Closed+=(_,_)=>checkingSource?.Cancel();
        Closed+=(_,_)=>{closed=true;SystemParameters.StaticPropertyChanged-=SystemChanged;};
        initialized=true;
        ValidateFields();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        SystemParameters.StaticPropertyChanged+=SystemChanged;
        Colors();
    }

    void SystemChanged(object? sender,PropertyChangedEventArgs e)
    {
        if(e.PropertyName==nameof(SystemParameters.HighContrast) && !closed)Colors();
    }

    void Colors()=>ApplyContrast(SystemParameters.HighContrast);

    internal void ApplyContrast(bool high)
    {
        // The application templates contain fixed colours. In high contrast
        // let the system draw input, focus, disabled and selection states.
        foreach(string key in new[]{"Ink","Muted","Amber","Accent","Rule","Paper"})
        {
            if(high)Resources[key]=key=="Paper"?SystemColors.WindowBrush:SystemColors.WindowTextBrush;
            else Resources.Remove(key);
        }
        Resources["Sheet"]=high?SystemColors.WindowBrush:Brushes.White;
        Resources["IconTile"]=high?SystemColors.WindowBrush:new SolidColorBrush(Color.FromRgb(227,237,255));
        foreach(var control in new Control[]{FullPath,ChoosePath,LabelInput,Letters,Capacity,BasePath,WorkspacePath,Back,Apply,
            ChoosePrevious,ChooseReceipt,Original,OriginalHash,PreviousLocation,Reselect,KeepHistory,HistoryKey,DiskMode})
        {
            if(high)control.Style=new Style(control.GetType());
            else if(control==Apply)control.Style=(Style)FindResource("Primary");
            else control.ClearValue(StyleProperty);
        }
        ExtraFiles.Style=high?new Style(typeof(Button)):(Style)FindResource("Flat");
        foreach(var combo in new[]{Letters,Capacity})
            combo.ItemContainerStyle=high?new Style(typeof(ComboBoxItem)):null;
    }

    char? ChosenLetter=>Letters.SelectedItem is string {Length:2} text?text[0]:null;
    void LettersOpened(object? sender,EventArgs e)=>RefreshLetters(ChosenLetter,initial:false);
    void RefreshLetters(char? preferred,bool initial)
    {
        var choices=DriveLetters.Choices().Where(c=>!excluded.Contains(c)).Select(c=>c+":").ToArray();
        if(Letters.ItemsSource is string[] old && choices.SequenceEqual(old))return;
        Letters.ItemsSource=choices;
        Letters.SelectedIndex=preferred is char c?Array.IndexOf(choices,char.ToUpperInvariant(c)+":"):
            initial && choices.Length>0?0:-1;
    }

    void Edited(object sender,RoutedEventArgs e)
    {
        if(!initialized)return;
        Confirm.IsChecked=false;
        ValidateFields();
    }

    void Consent(object sender,RoutedEventArgs e)
    {
        if(initialized && !SelectingPrevious)Apply.IsEnabled=!checking && selection!=null && Confirm.IsChecked==true;
    }

    bool SavingDisk=>ResumePlan?.Disk!=null || !simple && knownReceipt==null && DiskMode.IsChecked==true;
    void DiskModeChanged(object sender,RoutedEventArgs e)
    {
        if(!initialized || simple || knownReceipt!=null)return;
        var size=Capacity.SelectedItem as SizeChoice;
        Capacity.ItemsSource=SavingDisk?sizes.Where(s=>NativeVolumes.DiskSizesMiB.Contains(s.MiB)).ToList():sizes;
        Capacity.SelectedItem=size!=null && Capacity.Items.Contains(size)?size:null;
        SpaceCaption.Text=SavingDisk?"分区容量":"镜像容量";
        AutomationProperties.SetName(Capacity,SpaceCaption.Text);
        DestinationHint.Text=SavingDisk?
            "选择本机固定 NTFS 盘上的新 .img 文件。分区表和对齐空间另占 2 MiB。":
            "选择本机固定 NTFS 盘上的新 .apfs 文件，或粘贴完整路径。已有文件不会被覆盖。";
        Edited(sender,e);
    }
    long RequiredSpace(int mib)=>SavingDisk && NativeVolumes.DiskSizesMiB.Contains(mib)?
        NativeVolumes.MinimumDiskFreeBytes(mib):NativeVolumes.MinimumFreeBytes(mib,Continuing);
    void CheckPath(string path)
    {
        if(Continuing){NativeVolumes.CheckContinuationPaths(path);return;}
        // Syntax only. The longer derived name also bounds the .apfswork
        // component and path. Do not resolve, normalize or probe typed paths.
        if(SavingDisk)NativeVolumes.CheckDiskPath(path);
        else NativeImages.ValidateTargetPath(path);
        try{NativeImages.ValidateTargetPath(path+".base.apfs");}
        catch(IOException ex)
        {
            throw new IOException("底本需要追加 .base.apfs 后缀。请缩短文件名或保存路径。",ex);
        }
    }

    static bool ValidLabel(string label)
    {
        if(string.IsNullOrWhiteSpace(label) || label.Length>255 || label!=label.Trim() ||
            WindowsNames.HasDisplayControl(label) || label.AsSpan().ContainsAny('/','\\',':'))return false;
        try{return Strict.GetByteCount(label)<=255;}
        catch(EncoderFallbackException){return false;}
    }

    static string Usable(long bytes)=>bytes>=1L<<30?$"{bytes/(double)(1L<<30):0.##} GiB":
        bytes>=1L<<20?$"{bytes/(double)(1L<<20):0.##} MiB":$"{bytes/1024} KiB";

    void ValidateFields()
    {
        if(SelectingPrevious){CheckPreviousFields();return;}
        selection=null;
        string path=FullPath.Text,label=LabelInput.Text;
        var size=Capacity.SelectedItem as SizeChoice;
        SizeHint.Text=simple?SpaceSummary(size):size==null?"选择镜像容量。":
            (ResumePlan is {} source?$"{(Continuing?"接续":"导入")}后约剩 {Usable(source.RemainingBytes)}（{source.RemainingBytes/4096} × 4096 字节）。":
                $"文件可用约 {Usable(size.Bytes)}（{size.Bytes/4096} × 4096 字节）。")+
            "每个文件或文件夹另占 4 KiB。"+
            $"\n本机至少需 {Math.Ceiling(RequiredSpace(size.MiB)/(1024d*1024))} MiB 可用空间。"+
            (size.MiB==16384?(Continuing?"成品":"底本和成品")+"采用稀疏存储，请选择未压缩、未加密目录。":
             size.MiB==4096 && !Continuing?"空白底本采用稀疏存储，请选择未压缩、未加密目录。":
                "后续修改会增加工作区占用。");
        string? error=null;
        if(path.Length!=0)
        {
            try{CheckPath(path);}
            catch(Exception ex){error=Display.Error(ex);}
        }
        if(SavingDisk && (size==null || !NativeVolumes.DiskSizesMiB.Contains(size.MiB)))
            error??="请重新选择支持的分区容量。";
        if(ResumePlan is {} prior)
        {
            string? historyError=ConfigureHistory(prior);
            error??=historyError;
            if(prior.MiB!=size?.MiB || prior.Label!=label)
                error??="容量和卷名必须与已核对的版本一致。请重新选择成品。";
            if(prior.Image.Equals(path,StringComparison.OrdinalIgnoreCase) ||
                prior.Image.Equals(NativeVolumes.BasePath(path),StringComparison.OrdinalIgnoreCase))
                error??="请选择新文件名，原镜像及其路径需要保留。";
        }
        string stem=error==null && path.Length!=0?path:"目标完整路径";
        BasePath.Text=Continuing?ResumePlan!.Image:stem+".base.apfs";
        WorkspacePath.Text=stem+".apfswork";
        if(!ValidLabel(label))
            error??=simple?"请填写简短的磁盘名称，不要包含斜杠、冒号或首尾空格。":"卷名不能含首尾空白、控制字符、斜杠、反斜杠或冒号，UTF-8 编码最多 255 字节。";
        if(ChosenLetter==null)error??=Letters.Items.Count==0?"没有空闲盘符。释放盘符后请重新展开列表。":
            "请重新选择空闲盘符。";
        if(error==null && path.Length!=0 && size!=null && ChosenLetter is char drive)
            selection=new(path,label,drive,size.MiB,Continuing,ChosenKey,SavingDisk);
        Confirm.IsEnabled=selection!=null;
        Apply.IsEnabled=!checking && selection!=null && Confirm.IsChecked==true;
        Status(error);
    }

    void Status(string? error)
    {
        StatusLine.SetResourceReference(TextBlock.ForegroundProperty,checking?"Muted":"Amber");
        StatusLine.Text=DriveCenter.Label(error??"");
        StatusLine.Visibility=string.IsNullOrEmpty(error)?Visibility.Collapsed:Visibility.Visible;
        Notice.ScrollToTop();
    }

    void ChooseClick(object sender,RoutedEventArgs e)
    {
        if(checking)return;
        try
        {
            var picker=new SaveFileDialog
            {
                AddToRecent=false,DereferenceLinks=false,CreateTestFile=false,CreatePrompt=false,
                OverwritePrompt=false,AddExtension=true,DefaultExt=SavingDisk?".img":".apfs",
                Filter=SavingDisk?"整盘镜像文件|*.img":"APFS 镜像文件|*.apfs",
                FileName=SavingDisk?(ResumePlan!=null?"新版本.img":"本机盘.img"):ResumePlan!=null?"新版本.apfs":simple?"我的文件.apfs":"可写盘.apfs",
                Title=simple?"选择磁盘文件的保存位置":"选择安全卸载后生成的成品位置"
            };
            if(picker.ShowDialog(this)==true)SetDestination(picker.FileName);
        }
        catch(Exception ex)
        {
            FullPath.Text="";
            Status(Display.Error(ex));
        }
    }

    internal void SetDestination(string path)
    {
        if(checking || closed)throw new InvalidOperationException();
        FullPath.Text=path;
        CheckPath(path);
    }

    async void ApplyClick(object sender,RoutedEventArgs e)
    {
        if(SelectingPrevious){await InspectSelected();return;}
        if(checking || !Apply.IsEnabled || Confirm.IsChecked!=true || selection is not {} choice)return;
        var prior=ResumePlan;
        checking=true;
        Fields.IsEnabled=Apply.IsEnabled=false;
        Status(simple?"正在检查保存位置、可用空间和盘符…":choice.Continue?"正在核对新镜像和工作区的保存位置与盘符…":"正在核对所选位置、三个文件名和盘符…");
        try
        {
            static void RequireFree(char drive)
            {
                if(!DriveLetters.Free(drive))throw new IOException($"盘符 {drive}: 已被占用。请重新选择空闲盘符。");
            }
            RequireFree(choice.Drive);
            await Task.Run(()=>
            {
                if(choice.Continue)NativeVolumes.PreviewContinuation(prior!,choice.Target,choice.HistoryKey);
                else if(prior!=null)NativeVolumes.PreviewResume(prior,choice.Target);
                else if(choice.Disk)NativeVolumes.PreviewDisk(choice.Target,choice.MiB);
                else preflight(choice.Target,choice.MiB);
            });
            if(closed)return;
            RequireFree(choice.Drive);
            if(prior!=ResumePlan || choice!=selection || Confirm.IsChecked!=true)throw new IOException("参数已更改，请重新确认。");
            PreservingHistory=choice.Continue;
            SelectedHistoryKey=choice.HistoryKey;
            CreateDisk=choice.Disk && prior==null;
            Destination=choice.Target;
            VolumeLabel=choice.Label;
            SizeMiB=choice.MiB;
            Letter=choice.Drive;
            DialogResult=true;
        }
        catch(Exception ex)
        {
            if(closed)return;
            checking=false;
            Fields.IsEnabled=true;
            Confirm.IsChecked=false;
            RefreshLetters(choice.Drive,initial:false);
            if(SelectingPrevious)CheckPreviousFields();
            Status(Display.Error(ex));
        }
    }

    void BackClick(object sender,RoutedEventArgs e)=>Close();
    void Shortcuts(object sender,KeyEventArgs e)
    {
        if(Capacity.IsDropDownOpen || Letters.IsDropDownOpen)return;
        if(e.Key==Key.Escape){e.Handled=true;Close();}
        else if(e.Key==Key.L && Keyboard.Modifiers==ModifierKeys.Control && !checking)
        {
            e.Handled=true;
            var field=SelectingPrevious?Original:FullPath;
            field.Focus();
            field.SelectAll();
        }
    }
}
