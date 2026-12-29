using System.IO;
using System.Windows;
using System.Windows.Controls;
using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

internal sealed record AvailableDisks(IReadOnlyList<Target> Targets,int Skipped);
internal sealed class HomeSessionState
{
    internal readonly Dictionary<Guid,(DriveRequest Request,DriveStatus Expected)> Connections=[];
}

internal sealed record HomeDisk(Target Target,string Title,string Subtitle,int Index,DriveStatus? Opened=null,bool Editing=false)
{
    public char? Connected=>Opened?.Letter;
    public string Id=>"OpenHomeDisk"+Index;
    public string EditId=>"EditHomeDisk"+Index;
    public string EditAction=>$"在本机编辑 {Title}，原盘只读，{Subtitle}";
    public Visibility LocalEdit=>!Editing && Connected==null && Target.Size is >0 and <=(16L<<40)?
        Visibility.Visible:Visibility.Collapsed;
    public string OpenLabel=>Connected is {} letter?$"打开 {letter}:":"在资源管理器打开";
    public string Action=>$"在资源管理器打开 {Title}，{Subtitle}";
}

// Construction is offline. Only the find button invokes the device inventory.
// Tests supply local fixtures and an inert replacement for Explorer.
internal sealed record DriveHomeOperations(
    Func<CancellationToken,Task<AvailableDisks>> Find,
    Func<DriveRequest,CancellationToken,IProgress<string>,ChooseReadOnlyVolume,Task<DriveStatus>> Connect,
    Func<DriveStatus,CancellationToken,Task<DriveStatus>> Confirm,Action<string> Reveal)
{
    internal static DriveHomeOperations Local {get;}=new(
        cancel=>Task.Run(()=>
        {
            var scan=Discovery.Inspect(cancel);
            return new AvailableDisks(scan.Targets,scan.Skipped.Count);
        },cancel),
        (request,cancel,progress,choose)=>Task.Run(()=>request.Demo?
            DriveController.StartAsync(request,cancel,progress):
            DriveController.OpenReadOnlyAsync(request,choose,cancel,progress),cancel),
        DriveController.ConfirmOpenAsync,MainWindow.OpenFolder);
}

public partial class DriveCenter
{
    internal DriveHomeOperations HomeOps {get;init;}=DriveHomeOperations.Local;
    internal bool Everyday {get;private set;}
    HomeSessionState homeState=new();
    Dictionary<Guid,(DriveRequest Request,DriveStatus Expected)> homeSessions=>homeState.Connections;

    string? HomeDiskName(DriveStatus status)=>homeSessions.TryGetValue(status.SessionId,out var saved) &&
        DriveController.SameConnection(saved.Expected,status)?saved.Request.Device?.Model:null;

    void EndHomeSelection()
    {
        HomeDisks.ItemsSource=null;
        ResetHomePrompt();
        Scroll.ScrollToTop();
    }

    void HomeModeClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing)return;
        if(!Everyday && (pendingRecovery!=null || RecoveryPane.IsVisible))
        {
            Say("请先完成或取消正在预览的恢复操作。",true);
            return;
        }
        ShowHome(!Everyday);
        if(Everyday)FindDisks.Focus();else Sources.Focus();
        Say(Everyday?"查看和复制文件时，原盘保持只读。":"选择来源和盘符，或在上方新建可写盘。");
    }

    internal void ShowHome(bool enabled)
    {
        if(Everyday==enabled && ChangeView.Content as string==(enabled?"高级工具":"返回首页"))return;
        Everyday=enabled;
        bool advanced=!enabled;
        ChangeView.Margin=enabled?new Thickness(0):new Thickness(0,0,8,0);
        HomeArt.Visibility=HomeBrand.Visibility=enabled && !contrastEnabled?Visibility.Visible:Visibility.Collapsed;
        HomeEdit.Visibility=HomeCreate.Visibility=Home.Visibility=enabled?Visibility.Visible:Visibility.Collapsed;
        ToolsPanel.Visibility=ContinueNative.Visibility=CreateNative.Visibility=advanced?Visibility.Visible:Visibility.Collapsed;
        ChangeView.Content=enabled?"高级工具":"返回首页";
        ChangeView.Tag=enabled?"\uE713":"\uE80F";
        TitleLine.Text=enabled?"APFS Reader":"盘符管理";
        Title=enabled?"APFS Reader  ·  我的硬盘":"Windows 盘符管理  ·  APFS Reader";
        SubtitleLine.Text=enabled?"在 Windows 中使用 Mac 硬盘":"关窗后仍可使用盘符。";
        EmptyArt.Visibility=enabled?Visibility.Collapsed:Visibility.Visible;
        EmptyTitle.Text=enabled?"还没有打开的磁盘":"还没有后台盘符";
        EmptyMessage.Text=enabled?"打开后，你可以直接从「此电脑」和其他应用访问文件。":
            "挂载后，可在资源管理器和其他 Windows 应用里直接打开文件。可以先试用内置示例卷。";
        BottomHint.Text=enabled?"关闭窗口不会断开连接。卸载后，请在 Windows 中安全移除硬盘再拔线。":
            "这里只列出同一程序目录、当前登录会话中的后台盘符。窗口内临时挂载的盘符请在原窗口管理。";
        if(!enabled)HomeDisks.ItemsSource=null;
        if(enabled)HistoryPanel.IsExpanded=false;
        RefreshSaved();
        ResetHomePrompt();
        RenderCards(Cards.Items.OfType<DriveCard>().Select(c=>c.Status).ToArray());
        Scroll.ScrollToTop();
    }

    void RenderCards(IReadOnlyList<DriveStatus> volumes)
    {
        Cards.ItemsSource=volumes.Select(v=>new DriveCard(v,Everyday,HomeDiskName(v))).ToArray();
        BottomHint.Visibility=Everyday && volumes.Count==0?Visibility.Collapsed:Visibility.Visible;
        ListTitle.Text=Everyday?(volumes.Count==0?"我的磁盘":$"已打开  ·  {volumes.Count}"):
            unverified.Count==0?$"后台盘符  ·  {volumes.Count}":$"已核实的盘符  ·  {volumes.Count}";
        if(Everyday && HomeDisks.ItemsSource==null)ResetHomePrompt();
        Empty.Visibility=volumes.Count==0 && unverified.Count==0?Visibility.Visible:Visibility.Collapsed;
    }

    void ResetHomePrompt()
    {
        HomeTitle.Text=Cards.Items.Count>0?"打开其他磁盘":"打开 Mac 硬盘";
        HomePrompt.Text="连接硬盘后点「查找硬盘」。查看和复制文件不会改动原件。";
        FindDisks.Content="查找硬盘";
        ScanNote.Visibility=Visibility.Collapsed;
    }

    async void FindDisksClick(object sender,RoutedEventArgs e)=>await FindHomeDisks();

    internal Task FindHomeDisks()=>Run(async cancel=>
    {
        if(!Everyday)return;
        HomeDisks.ItemsSource=null;
        ResetHomePrompt();
        Say("正在查找 Mac 硬盘…");
        var found=await HomeOps.Find(cancel);
        cancel.ThrowIfCancellationRequested();
        await Populate(cancel);
        cancel.ThrowIfCancellationRequested();
        var eligible=found.Targets.Where(t=>!t.Ambiguous(found.Targets) && t.HasHardwareToken).ToArray();
        var items=new List<HomeDisk>();
        foreach(var t in eligible)
        {
            t.Validate();
            string name=Label(t.Model).Trim();
            if(name.Length==0)name="Mac 硬盘";
            string details=Display.Size(t.Size);
            if(t.WindowsDriveLetter is {} known)details+=$"  ·  Windows 中显示为 {known}:";
            if(eligible.Length>1 && eligible.Any(x=>!ReferenceEquals(x,t) &&
                (x.DiskNumber==t.DiskNumber || Label(x.Model).Trim()==Label(t.Model).Trim() && x.Size==t.Size)))
                details+=$"  ·  磁盘 {t.DiskNumber}，分区 {t.PartitionNumber}";
            var active=Cards.Items.OfType<DriveCard>().FirstOrDefault(c=>
                homeSessions.TryGetValue(c.Status.SessionId,out var prior) && prior.Request.Device is {} knownDisk &&
                knownDisk.Matches(t) && DriveController.SameConnection(prior.Expected,c.Status));
            if(active!=null)details+=$"  ·  已连接 {active.Letter}";
            var local=Cards.Items.Cast<DriveCard>().FirstOrDefault(c=>
                c.Status.DeviceWorkspace?.PartitionId==t.PartitionId);
            if(local!=null)details+=$"  ·  本机改动 {local.Letter}";
            items.Add(new(t,name,details,items.Count,active?.Status,local!=null));
        }
        HomeDisks.ItemsSource=items;
        int omitted=found.Targets.Count+found.Skipped-items.Count;
        FindDisks.Content="重新查找";
        HomeTitle.Text=items.Count==0?"没找到可打开的硬盘":"选择要打开的硬盘";
        HomePrompt.Text=items.Count==0?"请检查数据线和硬盘电源，等 Windows 识别后再试。":
            "查看和复制文件时，原盘保持只读。如果 Windows 请求许可，请确认读取助手来自本程序目录。";
        ScanNote.Visibility=omitted>0?Visibility.Visible:Visibility.Collapsed;
        ScanNote.Text=omitted>0?$"有 {omitted} 个分区无法安全打开。可在「浏览与核对」中查看原因。":"";
        Say(items.Count==0?"本次查找没有发现可打开的硬盘。":"请按硬盘名称和容量选择。程序会自动分配盘符。");
    });

    async void OpenDiskClick(object sender,RoutedEventArgs e)
    {
        if(sender is Button{DataContext:HomeDisk disk})await OpenHomeDisk(disk);
    }
    internal Task OpenHomeDisk(HomeDisk disk)=>OpenFromHome(new(){Device=disk.Target},disk);

    async void HomeImageClick(object sender,RoutedEventArgs e)
    {
        if(!Everyday || running!=null || closing)return;
        try
        {
            var dialog=ImagePicker();
            if(dialog.ShowDialog(this)==true)await OpenFromHome(new(){Images=[dialog.FileName]});
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    async void SampleClick(object sender,RoutedEventArgs e)=>await OpenFromHome(new(){Demo=true});

    internal static OpenFileDialog ImagePicker()=>new(){Title="选择本机上的磁盘镜像",DereferenceLinks=false,AddToRecent=false,
        Multiselect=false,CheckFileExists=true,Filter="APFS 镜像|*.apfs;*.img;*.raw;*.dd;*.dmg;*.sparseimage;*.bin|所有文件|*.*"};

    internal Task OpenFromHome(DriveRequest input,HomeDisk? disk=null)=>Run(async cancel=>
    {
        if(!Everyday || pendingRecovery!=null)return;
        // Build the read-only request from scratch. Advanced checkboxes, paths,
        // versions and permissions must never carry over into this action.
        DriveRequest request;
        if(disk!=null)
        {
            if(!HomeDisks.Items.Cast<HomeDisk>().Any(x=>ReferenceEquals(x,disk)) ||
                !ReferenceEquals(disk.Target,input.Device) || !disk.Target.HasHardwareToken)
                throw new IOException("硬盘列表已变化。请重新查找，再选择要打开的硬盘。");
            request=new(){Device=disk.Target};
        }
        else if(input.Demo && input.Device==null && input.Images.Length==0)request=new(){Demo=true};
        else if(input is {Demo:false,Device:null,Images:[var path]})request=new(){Images=[path]};
        else throw new ArgumentException("请重新选择要打开的硬盘或镜像。");
        // Take a snapshot before Populate prunes detached sessions. A click
        // on "Open T:" must never silently turn into a new mount request.
        var known=homeSessions.Values.Where(pair=>pair.Request.Demo==request.Demo &&
            pair.Request.Images.SequenceEqual(request.Images,StringComparer.Ordinal) &&
            (pair.Request.Device==null?request.Device==null:
                request.Device!=null && pair.Request.Device.Matches(request.Device))).ToArray();
        Say("正在检查已打开的磁盘…");
        await Populate(cancel);
        cancel.ThrowIfCancellationRequested();
        var active=Cards.Items.Cast<DriveCard>().Select(c=>c.Status).ToArray();
        if(known.Length>1 || disk?.Opened is {} chosen &&
            (known.Length!=1 || !DriveController.SameConnection(chosen,known[0].Expected)))
            throw new IOException("已打开的磁盘连接发生变化。请重新查找并选择硬盘。");
        if(known.Length==1)
        {
            var expected=known[0].Expected;
            if(unverified.Contains(expected.Letter))
                throw new IOException($"{expected.Letter}: 暂时无法核实。请稍后刷新，先不要断开硬盘。");
            var existing=active.SingleOrDefault(v=>v.SessionId==expected.SessionId);
            if(existing==null || !DriveController.SameConnection(expected,existing))
                throw new IOException("已打开的磁盘连接发生变化。请刷新并重新选择。");
            EndHomeSelection();
            await RevealChecked(expected,cancel);
            return;
        }
        var similar=PossibleConnections(request,active);
        if(similar.Length!=0)
        {
            int choice=await ChooseConnection(request,similar,FreeHomeLetter(active)!=default,cancel);
            await Populate(cancel);
            cancel.ThrowIfCancellationRequested();
            active=Cards.Items.Cast<DriveCard>().Select(c=>c.Status).ToArray();
            var current=PossibleConnections(request,active);
            if(current.Length!=similar.Length ||
                !similar.Zip(current,DriveController.SameConnection).All(same=>same))
                throw new IOException("已打开的磁盘连接发生变化。请刷新并重新选择。");
            if(choice<similar.Length)
            {
                // The user selected a particular drive. A name match does not
                // establish the identity of the new input or grant edit access.
                EndHomeSelection();
                await RevealChecked(similar[choice],cancel);
                return;
            }
        }
        if(MountRuntime.Version==null)throw new IOException("此电脑缺少 WinFsp，暂时无法分配盘符。可先用「浏览与核对」查看文件。");
        char letter=FreeHomeLetter(active);
        if(letter==default)throw new IOException("没有空闲盘符。请先卸载不再使用的磁盘。");
        request=request with{Letter=letter};
        Say(disk==null?"正在打开文件…":"Windows 请求读取许可时，请确认是本程序的 Apfs.Bridge.exe。");
        var owner=running;
        bool finished=false;
        var progress=new Progress<string>(_=>
        {
            if(!finished && selection==null && running==owner && !cancel.IsCancellationRequested)
                Say(disk==null?"正在读取目录，准备打开资源管理器…":"正在连接硬盘。若有权限提示，请核对 Apfs.Bridge.exe 的位置。");
        });
        DriveStatus confirmed;
        try{confirmed=await HomeOps.Connect(request,cancel,progress,ChooseVolume);}
        finally{finished=true;}
        // From here the new drive may already be independent of this window.
        // Never say "canceled" or open another disk on late cancellation.
        try
        {
            if(confirmed.Letter!=letter || !confirmed.ReadOnly || confirmed.NeedsAttention ||
                confirmed.SourceKind!=(disk!=null?"device":request.Demo?"demo":"image") ||
                confirmed.WorkspaceName!=null || confirmed.NativeTargetName!=null || confirmed.ResourceStreams ||
                confirmed.DeviceWorkspace!=null || confirmed.Snapshot!=null || confirmed.PublishedWorkspace ||
                confirmed.Capacity<=0 || disk!=null && confirmed.Capacity>disk.Target.Size ||
                !DriveController.SameConnection(confirmed,confirmed))
                throw new IOException("返回的硬盘与所选的只读连接不一致。");
            if(!homeSessions.TryAdd(confirmed.SessionId,(request,confirmed)))
                throw new IOException("已有同名连接。请刷新并重新核对盘符。");
            EndHomeSelection();
            await Populate(CancellationToken.None);
            var match=Cards.Items.Cast<DriveCard>().SingleOrDefault(c=>DriveController.SameConnection(confirmed,c.Status));
            if(match==null)throw new IOException("暂时无法确认盘符对应的硬盘。");
            Cards.UpdateLayout();
            (Cards.ItemContainerGenerator.ContainerFromItem(match) as FrameworkElement)?.BringIntoView();
            if(closing || cancel.IsCancellationRequested)
            {
                closing=false;
                Say($"{letter}: 已连接，未打开资源管理器。可从下方打开或安全卸载。");
                return;
            }
            await RevealChecked(match.Status,cancel);
        }
        catch(Exception error)
        {
            closing=false;
            Say($"已收到 {letter}: 的连接确认。未自动打开，请刷新后核对。"+
                (error is OperationCanceledException?"":Display.Error(error)),true);
        }
    });

    async Task RevealChecked(DriveStatus status,CancellationToken cancel)
    {
        var current=await HomeOps.Confirm(status,cancel);
        cancel.ThrowIfCancellationRequested();
        if(closing || current==null || !DriveController.SameConnection(status,current))
            throw new IOException("这个盘符的连接已变化。请刷新并重新选择硬盘。");
        HomeOps.Reveal(current.Root);
        string hint=DriveCard.ReviewHint(current);
        Say($"已请求资源管理器打开 {current.Letter}:。"+
            (hint!=""?hint:current.ReadOnly?"可以查看和复制文件。":"请在卸载前关闭已打开的文件。"),hint!="");
    }
}
