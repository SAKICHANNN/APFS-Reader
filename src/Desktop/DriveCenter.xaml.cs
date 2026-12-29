using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Desktop;

internal sealed record DriveChoice(string Name,string Hint,DriveRequest Request,string Warning="",bool Review=false)
{
    internal DeviceVolume? CurrentDeviceVolume {get;init;}
    public override string ToString()=>Name;
}

internal sealed class DriveCard(DriveStatus status,bool home=false,string? hardware=null)
{
    public DriveStatus Status {get;}=status;
    public string Letter=>Status.Letter+":";
    public string Volume=>DriveCenter.Label(Status.VolumeName);
    bool Native=>Status.NativeTargetName!=null;
    public string DetailsTitle=>home?"详细信息":"卷信息与读取统计";
    public string Mode=>home?(Status.ReadOnly?"只读":Native?"可编辑":"改动保存在本机"):Status.ReadOnly?"只读":Status.NativeHistoryStartXid!=null?"接续原卷":Status.NativePreviousSha256!=null?"继续编辑":Native?"可写新卷":Status.DeviceWorkspace!=null?"原盘只读 · 本地编辑":"本地改动";
    public string Details=>home?(Native?$"剩余空间 {Display.Size(Status.NativeFreeBytes??0)}":
        (Status.SourceKind=="demo"?"示例盘":Status.SourceKind=="device"?
            DriveCenter.Label(string.IsNullOrWhiteSpace(hardware)?"Mac 硬盘":hardware):DriveCenter.Label(Status.SourceName))+"  ·  "+Display.Size(Status.Capacity)):Native?$"可用 {Display.Size(Status.NativeFreeBytes??0)} / {Display.Size(Status.NativeCapacityBytes??0)}"+
        $"  ·  检查点 {Status.NativeXid}":DriveCenter.Label(Status.SourceName)+"  ·  "+
        (Status.Snapshot is {} sx?"快照 "+sx:"版本 "+Status.VolumeXid)+"  ·  "+Display.Size(Status.Capacity);
    public string Activity=>home?(Status.OpenReadHandles+Status.ActiveReads>0?
        "正在使用。卸载前请关闭文件，等待复制完成。":ReviewHint(Status)!=""?
        "卸载前请等复制结束，再关闭文件。":Status.ReadOnly?"可以查看和复制文件，原盘不会改变。":
        Native?"关闭文件后点「卸载并保存」。":"原盘保持只读，编辑的内容只在这台电脑上可见。"):(Status.OpenReadHandles+Status.ActiveReads>0?
        $"使用中，{Status.OpenReadHandles} 个文件句柄，{Status.ActiveReads} 个读取请求":
        Status.LastReadAgo.HasValue?"当前未见读取请求":"尚未收到文件读取请求")+
        $"   ·   已读取 {Display.Size(Status.BytesRead)}"+(Status.ResourceStreams?"   ·   含资源分支":"");
    public Visibility ShowLocal=>Status.ReadOnly?Visibility.Collapsed:Visibility.Visible;
    public Visibility ShowSave=>NativeImages.CanDetachAndSave(Status)?Visibility.Visible:Visibility.Collapsed;
    public string SaveId=>"Save-"+Session;
    public string SaveAction=>$"卸载 {Letter} 并另存为 APFS 镜像";
    string NativeState=>Status.NativeGeneration==Status.WorkspaceGeneration?
        $"已核对第 {Status.NativeGeneration:N0} 次提交":"有新改动，下次刷新文件或卸载时写入";
    public string LocalState=>Status.ReadOnly?"":home?(Native?$"将保存为 {DriveCenter.Label(Status.NativeTargetName!)}":
        $"请保留原件和本机的 {DriveCenter.Label(Status.WorkspaceName??"")}"):Native?
        $"{NativeState}   ·   卸载后生成 {DriveCenter.Label(Status.NativeTargetName!)}":
        $"{DriveCenter.Label(Status.WorkspaceName??"")}   ·   "+
        $"第 {Status.WorkspaceGeneration:N0} 次提交   ·   本地文件 {Display.Size(Status.WorkspaceBytes)}";
    // Counters describe requests to this connection, never a count of affected files.
    // A preview can fail even when a later independent copy succeeds.
    internal static string ReviewHint(DriveStatus status)
    {
        if(status.Errors>0)return "处理文件时遇到异常。请保留原件，核对已复制的文件。";
        return status.DeniedDataRequests>0?"有内容未能读取，可能来自预览或复制。请保留原件，核对副本。":"";
    }
    public string Warning
    {
        get
        {
            var note=DriveCenter.Label(Status.Warning);
            var hint=ReviewHint(Status);
            return string.IsNullOrWhiteSpace(note)?hint:hint==""?note:hint+" "+note;
        }
    }
    public Visibility ShowWarning=>string.IsNullOrWhiteSpace(Warning)?Visibility.Collapsed:Visibility.Visible;
    public string Technical=>string.Join('\n',
        Native?$"{(Status.NativeHistoryStartXid!=null?"沿用卷标识":"新卷标识")}  {Status.NativeVolumeId:D}    成品容量 {Display.Size(Status.Capacity)}":
            $"卷标识  {Status.VolumeId:D}",
        Native?$"底本  {DriveCenter.Label(Status.SourceName)}\n工作区  {DriveCenter.Label(Status.WorkspaceName!)}"+
            $"\n本地提交 {Status.WorkspaceGeneration:N0} 次    APFS 已核对至第 {Status.NativeGeneration:N0} 次提交":
            (Status.DeviceWorkspace is {} device?$"GPT 分区 {device.PartitionNumber}    {device.PartitionId:D}\n"+
                $"索引 SHA-256  {device.IndexSha256}\n":$"分区 {Status.Partition}    ")+
            $"检查点 {Status.Checkpoint}    卷版本 {Status.VolumeXid}"+
            (Status.FreeBytes is long n?$"    容器可用 {Display.Size(n)}":""),
        $"读取 {Status.Reads:N0} 次    数据请求被拒 {Status.DeniedDataRequests:N0} 次    异常 {Status.Errors:N0} 次",
        $"开始于 {Status.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}    后台进程 {Status.HostPid}",
        $"挂载会话  {Status.SessionId:D}"+(Status.ReadOnly?"":
            $"\n应用写入 {Display.Size(Status.BytesWritten)}    工作区可用 {Display.Size(Status.WorkspaceFreeBytes??0)}    "+
            (Status.DeviceWorkspace==null?"原始镜像保持只读":"原 APFS 分区保持只读")),
        "统计仅涵盖送达此盘符的请求，Windows 缓存可能直接返回数据。");
    public string OpenAction=>$"在资源管理器中打开 {Letter}";
    public string Session=>Status.SessionId.ToString("D");
    public string StopLabel=>Native?"卸载并保存":home?"安全卸载":"卸载";
    public string StopAction=>$"{StopLabel} {Letter}";
}

public partial class DriveCenter:Window
{
    readonly ObservableCollection<DriveChoice> choices=[];
    readonly Func<CancellationToken,Task<IReadOnlyList<DriveStatus>>> list;
    readonly Func<IReadOnlyList<char>> letters;
    CancellationTokenSource? running;
    bool closing;
    string? logPath;
    bool createLog;

    internal static string Label(string text)=>string.Concat(text.EnumerateRunes().Select(r=>
        Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.LineSeparator or
            UnicodeCategory.ParagraphSeparator or UnicodeCategory.Format?" ":r.ToString()));

    internal DriveCenter(DriveChoice? current=null,char? prefer=null,bool resources=false,
        Func<CancellationToken,Task<IReadOnlyList<DriveStatus>>>? list=null,Func<IReadOnlyList<char>>? letters=null)
    {
        InitializeComponent();
        var work=SystemParameters.WorkArea;
        MinWidth=Math.Min(MinWidth,Math.Max(640,work.Width-18));
        MinHeight=Math.Min(MinHeight,Math.Max(410,work.Height-18));
        Width=Math.Clamp(work.Width-70,MinWidth,Math.Max(MinWidth,Width));
        Height=Math.Clamp(work.Height-65,MinHeight,Math.Max(MinHeight,Height));
        this.list=list??(async cancel=>await DriveController.InspectDrivesAsync(cancel).ConfigureAwait(false));
        this.letters=letters??DriveLetters.Choices;
        RecoveryContrast(SystemParameters.HighContrast);
        SourceInitialized+=(_,_)=>SystemParameters.StaticPropertyChanged+=DriveThemeChanged;
        Closed+=(_,_)=>SystemParameters.StaticPropertyChanged-=DriveThemeChanged;
        Sources.ItemsSource=choices;
        if(current!=null)choices.Add(current);
        if(current?.Request.Demo!=true || current.Request.Checkpoint!=null)
            choices.Add(new("内置示例卷","不需要连接硬盘。可用示例试读文件、复制文件和卸载盘符。",new(){Demo=true}));
        Streams.IsChecked=resources;
        Sources.SelectedIndex=0;
        RefreshLetters(prefer);
    }

    internal static DriveChoice Capture(Session session)
    {
        var request=DriveRequest.FromSession(session);
        var catalog=session.Catalog!;
        string from=request.Device!=null?"磁盘分区":request.Demo?"内置示例":"已打开的镜像";
        string name=$"当前卷  ·  {Label(catalog.Volume.Name)}  ·  版本 {catalog.Volume.Xid}";
        string hint=request.Demo?"内置示例，无需连接硬盘。挂载的是当前选定的版本。":
            from+"   "+Label(session.Location)+(request.Device!=null?"   后台进程需要单独确认 Windows 只读访问。":"");
        bool review=catalog.NeedsAttention || catalog.Stats.PathsToReview>0;
        var choice=new DriveChoice(name,hint,request,Display.Risk(catalog,false),review);
        if(request.Device is not {} target || review || request.Snapshot!=null)return choice;
        return choice with{CurrentDeviceVolume=new(target.PartitionId,request.ExpectedContainer!.Value,
            request.Checkpoint!.Value,catalog.Volume.Uuid,catalog.Volume.Xid,catalog.Volume.Name)};
    }

    internal static DriveChoice Physical(Target target)=>new(
        $"{Label(target.ToString())}  ·  {Display.Size(target.Size)}",
        $"分区 {target.PartitionId:D}。启动时需要在 Windows 中确认只读访问。",new(){Device=target});

    async void Initialize(object sender,RoutedEventArgs e)=>await Reload();
    async void RefreshClick(object sender,RoutedEventArgs e)=>await Reload();
    void LettersOpened(object? sender,EventArgs e)=>RefreshLetters(SelectedLetter());
    void LetterSelected(object sender,SelectionChangedEventArgs e)
    {
        if(SelectedLetter()!=null)unavailableLetter=null;
        UpdateAction();
    }
    char? SelectedLetter()=>Letters.SelectedItem is string {Length:2} s?s[0]:null;
    readonly HashSet<char> unverified=[];
    int savingCount;
    void RefreshLetters(char? prefer)
    {
        var all=letters().Where(c=>!unverified.Contains(c)).Select(c=>c+":").ToArray();
        Letters.ItemsSource=all;
        int index=prefer.HasValue?Array.IndexOf(all,prefer+":"):-1;
        Letters.SelectedIndex=index>=0?index:unavailableLetter!=null || all.Length==0?-1:0;
        UpdateAction();
    }
    void SourceSelected(object sender,SelectionChangedEventArgs args)
    {
        if(Sources.SelectedItem is not DriveChoice choice)return;
        LocalChanges.IsChecked=false;
        ResetLog();
        SetupDevice.Visibility=CanUseDevice(choice)?Visibility.Visible:Visibility.Collapsed;
        LocalChanges.Visibility=choice.Request.Device==null?Visibility.Visible:Visibility.Collapsed;
        LocalChanges.IsEnabled=!choice.Review && choice.Request is {Device:null,Snapshot:null,Images.Length:<=1};
        AllowRisk.IsChecked=false;
        SourceHint.Text=choice.Hint;
        Risk.Text=choice.Warning;
        Risk.Visibility=string.IsNullOrWhiteSpace(choice.Warning)?Visibility.Collapsed:Visibility.Visible;
        AllowRisk.Visibility=choice.Review?Visibility.Visible:Visibility.Collapsed;
        ReviewSpace.IsChecked=choice.Request.CheckSpace;
        ReviewSpace.IsEnabled=!choice.Request.CheckSpace;
        UpdateAction();
    }
    void ConfirmRisk(object sender,RoutedEventArgs e)=>UpdateAction();
    void ResetLog()
    {
        ClearRecovery();
        logPath=null;createLog=false;
        LogName.Text="请选择改动文件";
        LogName.ToolTip=null;
        LogActions.Visibility=Visibility.Collapsed;
    }
    void ChangeMode(object sender,RoutedEventArgs e)
    {
        bool edit=LocalChanges.IsChecked==true;
        if(!edit)ResetLog();
        LocalSetup.Visibility=edit?Visibility.Visible:Visibility.Collapsed;
        Streams.IsEnabled=!edit;
        if(edit)Streams.IsChecked=false;
        bool required=(Sources.SelectedItem as DriveChoice)?.Request.CheckSpace==true;
        ReviewSpace.IsChecked=required || edit;
        ReviewSpace.IsEnabled=!required && !edit;
        Connect.Content=edit?"挂载工作区":"只读挂载";
        UpdateAction();
        if(edit)LocalSetup.BringIntoView();
    }
    void ChooseLog(object sender,RoutedEventArgs e)
    {
        if(LocalChanges.IsChecked!=true || !LocalChanges.IsEnabled || running!=null)return;
        try
        {
            bool create=sender==NewLog;
            FileDialog picker=create?new SaveFileDialog
            {
                Title="新建本机工作区，已有文件不会被覆盖",CreateTestFile=false,CreatePrompt=false,OverwritePrompt=false,
                FileName="APFS 本地改动.apfswork",AddExtension=true,DefaultExt=".apfswork"
            }:new OpenFileDialog{Title="选择与此镜像匹配的工作区",CheckFileExists=true,Multiselect=false};
            picker.Filter="本地改动文件|*.apfswork";
            picker.AddToRecent=false;
            picker.DereferenceLinks=false;
            if(picker.ShowDialog(this)==true)SelectLog(picker.FileName,create);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }
    internal void SelectLog(string path,bool create)
    {
        if(LocalChanges.IsChecked!=true || Sources.SelectedItem is not DriveChoice owner || owner.Review ||
            owner.Request.Device!=null || owner.Request.Snapshot!=null)throw new InvalidOperationException("请先选择可编辑的来源。");
        if(!Path.IsPathFullyQualified(path) || !path.EndsWith(".apfswork",StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择本机的 .apfswork 文件。");
        ClearRecovery();
        logPath=path;createLog=create;
        LogName.Text=(create?"新建  ·  ":"打开  ·  ")+Label(Path.GetFileName(path));
        LogName.ToolTip=Label(path);
        LogActions.Visibility=create?Visibility.Collapsed:Visibility.Visible;
        RefreshImageAction();
        UpdateAction();
    }
    async void MaintenanceClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || logPath==null || createLog)return;
        string? destination=null;
        bool recover=sender==RecoverLog;
        if(sender==CompactLog || recover)
        {
            try
            {
                var picker=new SaveFileDialog
                {
                    Title=recover?"为恢复副本选择新位置，下一步预览恢复范围":"另存当前改动，不覆盖已有文件",
                    CreateTestFile=false,CreatePrompt=false,OverwritePrompt=false,
                    FileName=recover?"恢复副本.apfswork":Path.GetFileNameWithoutExtension(logPath)+" · 当前版.apfswork",
                    AddExtension=true,DefaultExt=".apfswork",Filter="本地改动文件|*.apfswork",
                    AddToRecent=false,DereferenceLinks=false
                };
                if(picker.ShowDialog(this)!=true)return;
                destination=picker.FileName;
            }
            catch(Exception ex){Say(Display.Error(ex),true);return;}
        }
        if(recover)await PreviewRecovery(destination!);
        else await MaintainSelected(destination);
    }

    internal Task MaintainSelected(string? destination)=>Run(async cancel=>
    {
        if(Sources.SelectedItem is not DriveChoice selected || selected.Review || LocalChanges.IsChecked!=true ||
            createLog || logPath is not string file)throw new IOException("请先选择已有的本地工作区。");
        Say("正在核对原镜像和工作区…");
        var owner=running;
        var progress=new Progress<ScanProgress>(p=>
        {
            if(owner==running && !cancel.IsCancellationRequested)
                Say($"{p.Step}  {p.Count:N0}"+(p.Total is {} total?$" / {total:N0}":""));
        });
        try
        {
            var pair=destination==null?CurrentImage():null;
            var result=await Task.Run(()=>selected.Request.MaintainWorkspace(file,destination,cancel,progress,
                measureDigest:pair!=null),cancel);
            if(pair?.Expected is {} trusted &&
                !trusted.Equals(result.WorkspaceSha256,StringComparison.OrdinalIgnoreCase))
                throw new IOException("工作区与本窗口保存的卸载摘要不符，可能换用了旧日志。请保留文件并核对来源。");
            string note=destination!=null && result.TargetBytes is long size?
                $"已核验另存文件 {Label(Path.GetFileName(destination))}，{Display.Size(size)}。选中的仍是原工作区。":
                result.Generation==0?"工作区尚无改动。":
                $"工作区 {Display.Size(result.SourceBytes)}。压实后预计 {Display.Size(result.PackedBytes)}。";
            if(result.WorkspaceSha256!=null)
                note+=pair?.Expected==null?"本次测量不能排除旧副本。":"与本窗口的卸载摘要相符。";
            Say($"第 {result.Generation:N0} 次提交，{result.Blocks:N0} 个数据块核对通过。{note}"+
                (result.WorkspaceSha256==null?"":$"\n当前工作区 SHA-256  {result.WorkspaceSha256}"));
            OfferDigest(result.WorkspaceSha256);
        }
        catch(OperationCanceledException) when(destination!=null)
        {
            Say("已取消。请保留原工作区。若已生成另存文件，请勿使用未核验的副本。",true);
        }
    });
    void UpdateAction()
    {
        LetterHint.Text=unavailableLetter is {} missing?$"原选盘符 {missing}: 暂不可用。请重新选择空闲盘符。":"";
        LetterHint.Visibility=unavailableLetter==null?Visibility.Collapsed:Visibility.Visible;
        CreateNative.IsEnabled=running==null && MountRuntime.Version!=null && SelectedLetter()!=null;
        ContinueNative.IsEnabled=CreateNative.IsEnabled && pendingRecovery==null;
        Connect.IsEnabled=pendingRecovery==null && SelectedLetter()!=null && Sources.SelectedItem is DriveChoice selected &&
            (!selected.Review || AllowRisk.IsChecked==true) && MountRuntime.Version!=null &&
            (LocalChanges.IsChecked!=true || logPath!=null);
        Connect.ToolTip=pendingRecovery!=null?"请先确认或取消恢复预览。":MountRuntime.Version==null?"缺少 WinFsp x64 或 .NET 组件。":SelectedLetter()==null?
            (Letters.Items.Count==0?"当前没有空闲盘符。":"请重新选择空闲盘符。"):"创建独立的 Windows 盘符。关闭此窗口不会卸载。";
    }
    void DriveContrast(bool high)
    {
        Brush ColorOf(string value)=>value[0]=='#'?
            new SolidColorBrush((Color)ColorConverter.ConvertFromString(value)):(Brush)FindResource(value);
        void Put(string key,string regular,Brush contrast)=>Resources[key]=high?contrast:ColorOf(regular);
        var text=SystemColors.WindowTextBrush;
        var surface=SystemColors.WindowBrush;
        Put("DrivePaper","Paper",surface);
        Put("DrivePanel","#FFFFFF",surface);
        Put("DriveRule","Rule",text);
        Put("DriveInk","Ink",text);
        Put("DriveMuted","Muted",text);
        Put("DriveAccent","Accent",high?SystemColors.HotTrackBrush:text);
        Put("DriveAmber","Amber",text);
        Put("BarFill","#152845",surface);
        Put("BarText","#FFFFFF",text);
        Put("BarSub","#C1D4EF",text);
        Put("BarAction","#284265",surface);
        Put("BarLine","#4F6A90",text);
        Put("LetterFill","#E7EFFF",SystemColors.HighlightBrush);
        Put("LetterText","#1B52BE",SystemColors.HighlightTextBrush);
        Put("ModeFill","#DAF4EC",surface);
        Put("ModeText","#106957",text);
        Put("LocalText","#265BAE",text);

        var button=new Style(typeof(Button));
        button.Setters.Add(new Setter(Control.MinHeightProperty,37d));
        button.Setters.Add(new Setter(Control.PaddingProperty,new Thickness(14,8,14,8)));
        Resources["DriveButton"]=high?button:FindResource(typeof(Button));
        Resources["DrivePrimary"]=high?button:FindResource("Primary");
        Resources["DriveFlat"]=high?button:FindResource("Flat");
        foreach(string key in new[]{"Note","H2"})
        {
            var normal=(Style)FindResource(key);
            var style=new Style(typeof(TextBlock),normal);
            style.Setters.Add(new Setter(TextBlock.ForegroundProperty,text));
            Resources["Drive"+key]=high?style:normal;
        }
        var section=(Style)FindResource("Section");
        var panel=new Style(typeof(Border),section);
        panel.Setters.Add(new Setter(Border.BackgroundProperty,surface));
        panel.Setters.Add(new Setter(Border.BorderBrushProperty,text));
        Resources["DriveSection"]=high?panel:section;
        HomeArt.Visibility=HomeBrand.Visibility=high?Visibility.Collapsed:
            Everyday?Visibility.Visible:Visibility.Collapsed;
        contrastEnabled=high;
    }

    bool contrastEnabled;

    void Say(string text,bool warning=false)
    {
        displayedDigest=null;
        CopyDigest.Visibility=Visibility.Collapsed;
        Notice.Text=text;
        Notice.SetResourceReference(TextBlock.ForegroundProperty,warning?"DriveAmber":"DriveMuted");
    }
    async Task Run(Func<CancellationToken,Task> work,bool canCancel=true)
    {
        if(running!=null || closing)return;
        using var current=new CancellationTokenSource();
        running=current;
        ContinueNative.IsEnabled=CreateNative.IsEnabled=RefreshList.IsEnabled=Actions.IsEnabled=false;
        Busy.Visibility=Visibility.Visible;
        Cancel.Visibility=canCancel?Visibility.Visible:Visibility.Collapsed;
        Cancel.IsEnabled=canCancel;
        // A monotonic elapsed clock stays separate from the live status text.
        // Even a long final flush has no known duration or safe cancel point.
        var watch=System.Diagnostics.Stopwatch.StartNew();
        var timer=new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background,Dispatcher)
            {Interval=TimeSpan.FromSeconds(1)};
        void Tick(object? sender,EventArgs e)
        {
            if(running!=current)return;
            if(selection!=null){watch.Restart();Elapsed.Visibility=Visibility.Collapsed;return;}
            var time=watch.Elapsed;
            Elapsed.Text=time.TotalHours<1?$"{time.Minutes:00}:{time.Seconds:00}":
                $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}";
            Elapsed.Visibility=Visibility.Visible;
        }
        timer.Tick+=Tick;
        timer.Start();
        try{await work(current.Token);}
        catch(OperationCanceledException){Say(Everyday?"已取消。可以刷新查看连接状态。":"操作已取消。可按 F5 刷新挂载状态。");}
        catch(Exception ex)
        {
            // Closing the manager must not hide a device or release warning.
            closing=false;
            Say(Display.Error(ex),true);
        }
        finally
        {
            timer.Stop();
            timer.Tick-=Tick;
            Elapsed.Visibility=Visibility.Collapsed;
            Elapsed.Text="";
            running=null;
            RefreshList.IsEnabled=Actions.IsEnabled=true;
            Busy.Visibility=Cancel.Visibility=Visibility.Collapsed;
            RefreshLetters(SelectedLetter());
            if(closing)_=Dispatcher.BeginInvoke(Close);
        }
    }

    internal Task Reload()=>Run(async cancel=>
    {
        Say(Everyday?"正在检查已打开的磁盘…":"正在核实后台盘符…");
        await Populate(cancel);
        if(MountRuntime.Version==null)Say("缺少 WinFsp。请先安装包含 .NET 组件的 WinFsp x64。",true);
        else if(savingCount>0 && savingCount==unverified.Count)Say("请保持盘符连接。保存完成后按 F5 刷新，再执行卸载。");
        else if(unverified.Count>0)Say("部分盘符未能核实。请稍后按 F5 刷新，已核实的盘符仍可管理。",true);
        else if(Cards.Items.Cast<DriveCard>().Any(c=>DriveCard.ReviewHint(c.Status)!=""))
            Say(Everyday && ExploreFiles.IsVisible?"需要重新复制重要文件时，点「浏览与核对」，使用校验复制。":
                "请保留原件，核对副本后再清理。",true);
        else if(Letters.Items.Count==0)Say("没有空闲盘符。可以先卸载不再使用的盘符。",true);
        else Say(Everyday?"准备就绪。":"用 F5 更新盘符和读取统计。卸载前请结束复制并关闭文件。");
    });

    async Task Populate(CancellationToken cancel)
    {
        var volumes=await Task.Run(()=>list(cancel),cancel);
        ShowInventory(volumes,(volumes as DriveInventory)?.Issues??[]);
    }

    internal void ShowInventory(IReadOnlyList<DriveStatus> volumes,IReadOnlyList<DriveIssue> issues)
    {
        unverified.Clear();
        unverified.UnionWith(issues.Select(s=>s.Letter));
        var saving=issues.Where(s=>s.Saving).Select(s=>s.Letter).Distinct().Order().ToArray();
        savingCount=saving.Length;
        static string Names(IEnumerable<char> values)=>string.Join("、",values.Select(c=>c+":"));
        var messages=new List<string>();
        if(savingCount>0)messages.Add(Names(saving)+(Everyday?" 正在保存文件。请勿断开。":" 正在保存并复核 APFS 检查点。请勿断开。"));
        if(unverified.Count>savingCount)messages.Add(Names(unverified.Except(saving).Order())+" 暂时无法核实，可能仍在使用。");
        InventoryWarning.Text=string.Join(" ",messages);
        InventoryWarning.Visibility=issues.Count==0?Visibility.Collapsed:Visibility.Visible;
        RenderCards(volumes);
        foreach(var id in homeSessions.Keys.Where(id=>!unverified.Contains(homeSessions[id].Expected.Letter) &&
            volumes.All(v=>v.SessionId!=id)).ToArray())homeSessions.Remove(id);
        RefreshStamp.Text=$"更新于 {DateTime.Now:HH:mm:ss}";
    }

    async void DetectClick(object sender,RoutedEventArgs e)=>await Run(async cancel=>
    {
        Say("正在查找 APFS 分区…");
        foreach(var old in choices.Where(i=>i.Request.Device!=null).ToArray())choices.Remove(old);
        if(Sources.SelectedIndex<0)Sources.SelectedIndex=0;
        var scan=await Task.Run(()=>Discovery.Inspect(cancel),cancel);
        var eligible=scan.Targets.Where(d=>!d.Ambiguous(scan.Targets) && d.HasHardwareToken).Select(Physical).ToArray();
        foreach(var item in eligible)choices.Add(item);
        if(eligible.Length>0)Sources.SelectedItem=eligible[0];
        int omitted=scan.Targets.Count+scan.Skipped.Count-eligible.Length;
        Say($"可选 APFS 分区 {eligible.Length} 个。"+
            (omitted>0?$"另有 {omitted} 个分区无法安全地在后台挂载，请在设备概览中核查。":"")+
            (eligible.Length>1?"请先从列表中选定目标分区。":""),eligible.Length==0 || omitted!=0);
    });

    void PickClick(object sender,RoutedEventArgs e)
    {
        try
        {
            var picker=ImagePicker();
            if(picker.ShowDialog(this)!=true)return;
            AddImage(picker.FileName);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }
    internal void AddImage(string file)
    {
        ShowHome(false);
        var choice=new DriveChoice("镜像  ·  "+Label(Path.GetFileName(file)),Label(file),new(){Images=[file]});
        choices.Add(choice);
        Sources.SelectedItem=choice;
        Say("多分区或多卷镜像请在文件浏览窗口打开。选好卷后，再点「盘符管理」。");
    }

    async void ConnectClick(object sender,RoutedEventArgs e)=>await ConnectSelected();

    internal Task ConnectSelected()=>Run(async cancel=>
    {
        if(pendingRecovery!=null || Sources.SelectedItem is not DriveChoice selected || SelectedLetter() is not char c ||
            selected.Review && AllowRisk.IsChecked!=true)return;
        bool edit=LocalChanges.IsChecked==true;
        if(edit && (logPath==null || selected.Review))throw new IOException("请先选择本机工作区。");
        var request=selected.Request with {ResourceStreams=Streams.IsChecked==true,CheckSpace=ReviewSpace.IsChecked==true,
            Workspace=edit?logPath:null,CreateWorkspace=edit && createLog,
            Letter=c,AllowPartial=selected.Review && AllowRisk.IsChecked==true};
        Say($"正在准备 {c}: …");
        var owner=running;
        var progress=new Progress<string>(p=>{if(owner==running && !cancel.IsCancellationRequested)Say(p);});
        var drive=await Task.Run(()=>DriveController.StartAsync(request,cancel,progress),cancel);
        string outcome=drive.ReadOnly?$"{drive.Letter}: 已挂载。关闭窗口后仍可用。":
            $"{drive.Letter}: 已挂载本地工作区，编辑只保存在 {Label(drive.WorkspaceName??"")}。";
        if(edit){SelectLog(logPath!,false);StartedImage(drive);}
        try
        {
            await Populate(CancellationToken.None);
            if(Cards.Items.OfType<DriveCard>().FirstOrDefault(x=>x.Status.SessionId==drive.SessionId) is not {} card)
                throw new IOException("无法再次确认该会话。");
            Cards.UpdateLayout();
            (Cards.ItemContainerGenerator.ContainerFromItem(card) as FrameworkElement)?.BringIntoView();
            Say(outcome);
        }
        catch(Exception ex){Say($"已收到 {drive.Letter}: 的挂载确认，列表更新失败。"+Display.Error(ex),true);}
    });

    async void BrowseClick(object sender,RoutedEventArgs e)
    {
        if(sender is not Button{DataContext:DriveCard card})return;
        await Run(cancel=>RevealChecked(card.Status,cancel));
    }
    async void DetachClick(object sender,RoutedEventArgs e)
    {
        if(sender is Button{DataContext:DriveCard card})await Detach(card.Status);
    }
    internal Task Detach(DriveStatus drive)=>Run(async _=>
    {
        Say($"正在检查 {drive.Letter}: 的文件占用情况…");
        var ended=await DriveController.DetachAsync(drive);
        bool captured=RememberFinal(ended);
        bool measured=NativeImages.HasImageWorkspaceReceipt(ended);
        if(measured)RememberImageLog(ended);
        if(ended.NativeTargetName!=null)
        {
            RememberPublication(ended);
            RememberNative(ended);
        }
        string message=$"{drive.Letter}: 已卸载。"+(drive.SourceKind=="device"?"拔线前请从 Windows 安全移除设备。":"");
        if(ended.NativeTargetName is {} target)
            message+=$"已生成 {Label(target)}，检查点 {ended.NativeXid}。"+
                (ended.NativeHistoryStartXid!=null?"请勿同时挂载新旧镜像。":"请保留底本和工作区。")+
                (ended.NativeHistoryKey!=null?"请展开「保存回执」并另存接续凭据。":"")+
                (ended.NativeDiskSha256 is {} whole?$"\n整份 .img 文件 SHA-256  {whole}":$"\nSHA-256  {ended.NativeSha256}");
        else if(ended.DeviceWorkspace!=null)
        {
            string sha=RecordDeviceEnd(ended);
            message+=$"已核对工作区。请展开「保存回执」并保存设备凭证，或单独保留索引和工作区摘要。\nSHA-256  {sha}";
        }
        else if(measured)message+=(captured?"已记录本次工作区摘要。":"请单独保存工作区摘要。")+
            $"\n工作区 SHA-256  {ended.WorkspaceSha256}";
        if(Everyday)
        {
            EndHomeSelection();
            if(ended.NativeTargetName is {} saved && ended.NativeSha256!=null)
            {
                message=$"{drive.Letter}: 已保存为 {Label(saved)} 并卸载。请保留原件和改动文件。"+
                    (ended.NativeHistoryStartXid!=null?"请勿同时打开新旧版本。":"")+
                    (ended.NativeXid>=2?"下次要继续编辑，请先点「保存编辑凭证」。":"可以用「打开镜像」查看磁盘文件。");
            }
            else if(ended.DeviceWorkspace!=null)
                message=$"{drive.Letter}: 已卸载。改动留在本机，请点「保存设备凭证」。拔线前请从 Windows 安全移除硬盘。";
            else if(measured)
                message=$"{drive.Letter}: 已卸载。改动留在本机，原件保持不变。请保留「保存回执」中的本次记录。";
        }
        message=WithReadReminder(ended,message);
        try{await Populate(CancellationToken.None);Say(message,DriveCard.ReviewHint(ended)!="");}
        catch(Exception ex){Say(message+"其他盘符刷新失败。"+Display.Error(ex),true);}
        OfferDigest(ended.NativeDiskSha256??ended.NativeSha256??(measured || ended.DeviceWorkspace!=null?ended.WorkspaceSha256:null));
    },false);

    internal static string WithReadReminder(DriveStatus status,string outcome)
    {
        string hint=DriveCard.ReviewHint(status);
        if(hint=="")return outcome;
        string prefix=status.Letter+": ";
        // Keep the warning visible before a long path or the advanced digest.
        return outcome.StartsWith(prefix,StringComparison.Ordinal)?
            prefix+hint+" "+outcome[prefix.Length..]:prefix+hint+" "+outcome;
    }

    void OfferDigest(string? digest)
    {
        if(digest is not {Length:64} || !digest.All(char.IsAsciiHexDigit) ||
            !Notice.Text.Contains(digest,StringComparison.Ordinal))return;
        displayedDigest=digest;
        CopyDigest.Content="复制摘要";
        CopyDigest.Visibility=Visibility.Visible;
    }

    void CancelClick(object sender,RoutedEventArgs e)
    {
        Cancel.IsEnabled=false;
        Say("正在停止本次操作…");
        running?.Cancel();
    }
    void BeforeClose(object? sender,CancelEventArgs e)
    {
        if(running==null)
        {
            if(ShouldReviewReceipts())e.Cancel=true;
            return;
        }
        e.Cancel=true;
        closing=true;
        if(Cancel.IsEnabled)CancelClick(this,new());
    }
    async void Shortcuts(object sender,KeyEventArgs e)
    {
        if(ReviewingReceipts)
        {
            if(e.Key==Key.Escape){e.Handled=true;ExitBackClick(this,new());}
            if(e.Key==Key.F5)e.Handled=true;
            return;
        }
        if(e.Key==Key.F5){e.Handled=true;await Reload();}
        if(e.Key!=Key.Escape || Sources.IsDropDownOpen || Letters.IsDropDownOpen)return;
        e.Handled=true;
        if(running==null && RecoveryPane.Visibility==Visibility.Visible)RecoveryDismiss(this,e);
        else if(running==null)Close();
        else if(Cancel.IsEnabled)CancelClick(this,new());
    }
}
