using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

public partial class MainWindow:Window
{
    internal Session? Reader {get;private set;}
    internal Catalog? Current=>Reader?.Catalog;
    Entry? here;
    Target? selectedDevice;
    IReadOnlyList<Target> devices=[];
    IReadOnlyList<SkippedPartition> exclusions=[];
    bool inventoryFailed,inventoryDeferred;
    internal Func<CancellationToken,DiscoveryReport> InspectDevices {get;init;}=Discovery.Inspect;
    bool refreshing,closing,closed,initialized,requireChoice;
    readonly CancellationTokenSource lifetime=new();
    readonly DispatcherTimer autoHide=new(){Interval=TimeSpan.FromSeconds(3.2)};
    static string DemoPath=>Session.DemoPath;
    static Visibility VisibleIf(bool visible)=>visible?Visibility.Visible:Visibility.Collapsed;
    static SolidColorBrush Brush(string value)
    {
        var brush=new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        brush.Freeze();return brush;
    }
    public MainWindow()
    {
        InitializeComponent();
        SetupReview();
        SetupDifferences();
        SetupLocal();
        SetupIndex();
        SetupReveal();
        autoHide.Tick+=(_,_)=>{Notification.Visibility=Visibility.Collapsed;autoHide.Stop();};
        TypeFilter.ItemsSource=Types;
        TypeFilter.SelectedIndex=0;
        TypeFilter.ToolTip="按类型筛选所选范围";
        RuntimeStatus.Text=MountRuntime.Version is string v?"WinFsp "+v:"未检测到 WinFsp";
        DemoButton.IsEnabled=File.Exists(DemoPath);
        if(!DemoButton.IsEnabled)DemoButton.ToolTip="未找到随附的 Demo.apfs。";
        var work=SystemParameters.WorkArea;
        MinWidth=Math.Min(920,Math.Max(760,work.Width-20));
        MinHeight=Math.Min(610,Math.Max(480,work.Height-20));
        Width=Math.Max(MinWidth,Math.Min(1190,work.Width-60));
        Height=Math.Max(MinHeight,Math.Min(786,work.Height-60));
        initialized=true;
    }
    internal void OpenOfflineHome()=>ShowDevices([],deferred:true);

    internal async Task InitializeAsync(string[] args)
    {
        // Opening a file, the demo or a catalog never implies device access.
        // Only an explicit refresh starts discovery and listens for hotplug.
        OpenOfflineHome();
        if(args is ["--index",_] || (args.Length==1 && IsIndex(args[0])))await OpenIndexAsync(args[^1]);
        else if(args is ["--demo"])await OpenImageAsync(DemoPath);
        else if(args is ["--image",var path])await OpenImageAsync(path);
        else if(args.Length>1 && IsSegmentSet(args))await OpenSegmentsAsync(args);
        else if(args.Length==1 && !args[0].StartsWith("--",StringComparison.Ordinal))await OpenImageAsync(args[0]);
        else if(args.Length!=0)Toast("请输入镜像或离线目录路径。分段 DMG 请一次传入全部文件。");
    }
    void Toast(string message)
    {
        if(closed)return;
        ToastText.Text=message;Notification.Visibility=Visibility.Visible;
        autoHide.Stop();autoHide.Start();
    }
    async Task<bool> RefreshAsync(bool showProgress=true)
    {
        if(refreshing || closed)return false;
        int epoch=deviceEpoch;
        refreshing=true;
        RefreshButton.IsEnabled=false;
        UpdateDeviceActions();
        if(showProgress)HomeSubtitle.Text="正在检测本机 APFS 分区…";
        try
        {
            var found=await Task.Run(()=>InspectDevices(lifetime.Token),lifetime.Token);
            if(!closed && epoch==deviceEpoch)ShowDevices(found.Targets,skipped:found.Skipped);
            return !closed && epoch==deviceEpoch;
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            if(!closed && epoch==deviceEpoch)ShowDevices([],Display.Error(ex));
        }
        finally
        {
            refreshing=false;RefreshButton.IsEnabled=true;
            UpdateDeviceActions();
        }
        return false;
    }
    internal void ShowDevices(IReadOnlyList<Target> found,string? error=null,IReadOnlyList<SkippedPartition>? skipped=null,
        bool deferred=false)
    {
        inventoryDeferred=deferred;
        redetectRequired=false;
        inventoryFailed=error!=null;
        if(inventoryFailed)found=[];
        exclusions=inventoryFailed || skipped==null?[]:skipped.ToArray();
        DeviceExclusions.Content=$"未开放 {exclusions.Count} 项";
        DeviceExclusions.Visibility=VisibleIf(exclusions.Count!=0);
        bool previouslyAmbiguous=selectedDevice?.Ambiguous(devices)==true;
        devices=found;
        if(selectedDevice is { } previous)
        {
            var matches=found.Where(previous.Matches).Take(2).ToArray();
            selectedDevice=matches.Length==1?matches[0]:null;
            if(previouslyAmbiguous && !previous.Ambiguous(found))selectedDevice=null;
            if(selectedDevice==null)requireChoice=true;
        }
        if(selectedDevice==null && found.Count>1)requireChoice=true;
        if(selectedDevice==null && !requireChoice && found.Count==1)selectedDevice=found[0];
        var focused=Devices.Children.OfType<Button>().FirstOrDefault(b=>b.IsKeyboardFocused)?.DataContext as Target;
        Devices.Children.Clear();
        EmptyDevices.Visibility=VisibleIf(found.Count==0);
        EmptyDevices.Text=inventoryDeferred?"尚未检测设备":inventoryFailed?"设备清单不可用":exclusions.Count>0?"没有可选的 APFS 分区":"没有检测到 APFS 分区";
        foreach(var t in found)
        {
            var text=new StackPanel();
            var model=new TextBlock{Text=t.Model,FontSize=13,FontWeight=FontWeights.SemiBold,
                TextTrimming=TextTrimming.CharacterEllipsis,Margin=new Thickness(0,0,0,2)};
            model.SetBinding(VisibilityProperty,new System.Windows.Data.Binding("Visibility"){Source=HomePage});
            text.Children.Add(model);
            // Never ellipsize the distinguishing parts, even with the scrollbar visible.
            static Viewbox Line(string value,string color)=>new(){StretchDirection=StretchDirection.DownOnly,
                HorizontalAlignment=HorizontalAlignment.Left,Child=new TextBlock{Text=value,FontSize=12,Foreground=Brush(color)}};
            text.Children.Add(Line($"磁盘 {t.DiskNumber} · 分区 {t.PartitionNumber}","#DAE7FA"));
            text.Children.Add(Line($"{Display.Size(t.Size)}  ·  {ShortId(t)}","#B6CDED"));
            var description=$"{t} · 分区容量 {Display.Size(t.Size)} · 分区标识 {ShortId(t)}"+
                (t.WindowsDriveLetter is char letter?$" · 检测时 Windows 盘符 {letter}:":"");
            var b=new Button{Style=(Style)DeviceScroll.FindResource("DeviceChoice"),Content=text,ToolTip=description,DataContext=t,
                TabIndex=Devices.Children.Count};
            System.Windows.Automation.AutomationProperties.SetName(b,description);
            System.Windows.Automation.AutomationProperties.SetHelpText(b,"上下键移动，回车选择分区。选中后按向右键移至设备详情按钮。");
            DeviceSpacing(b);
            b.Click+=(_,_)=>
            {
                if(!Devices.Children.Contains(b) || !devices.Contains(t))return;
                selectedDevice=t;requireChoice=false;Home(true);
                b.BringIntoView();
            };
            Devices.Children.Add(b);
        }
        HomeSubtitle.Text=inventoryDeferred?"尚未检测设备。需要连接原盘时，请点击「重新检测」。":
            error!=null?"无法读取 Windows 设备清单。镜像功能仍可使用。":
            exclusions.Count>0?$"可选 {found.Count} 个分区，另有 {exclusions.Count} 个暂未开放。":
            found.Count==0?"连接外置磁盘，或从本机打开镜像。":$"已检测到 {found.Count} 个 APFS 分区。选择来源后，以只读方式浏览文件。";
        HomeFoot.Text=error??"可将镜像、稀疏包或离线目录拖入窗口。打开和挂载都不会更改源盘。";
        DescribeDevice();
        if(focused!=null)
        {
            var matches=Devices.Children.OfType<Button>().Where(b=>b.DataContext is Target t && focused.Matches(t)).Take(2).ToArray();
            (matches.Length==1?matches[0]:DeviceRefresh).Focus();
        }
    }
    static string ShortId(Target device)=>device.PartitionId.ToString("N")[..8].ToUpperInvariant();
    void DeviceKey(object sender,KeyEventArgs e)
    {
        if(Keyboard.Modifiers!=ModifierKeys.None || e.OriginalSource is not Button b)return;
        int index=Devices.Children.IndexOf(b);
        if(index<0)return;
        switch(e.Key)
        {
            case Key.Home:index=0;break;
            case Key.End:index=Devices.Children.Count-1;break;
            case Key.Up:index=Math.Max(0,index-1);break;
            case Key.Down:index=Math.Min(Devices.Children.Count-1,index+1);break;
            case Key.Right when ReferenceEquals(b.DataContext,selectedDevice) && DeviceInfo.IsVisible && DeviceInfo.IsEnabled:
                DeviceInfo.Focus();e.Handled=true;return;
            case Key.Enter:
                if(!e.IsRepeat)b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                e.Handled=true;return;
            default:return;
        }
        var next=(Button)Devices.Children[index];
        next.Focus();next.BringIntoView();e.Handled=true;
    }
    void UpdateDeviceActions()
    {
        DeviceExclusions.IsEnabled=!refreshing && exclusions.Count!=0;
        DeviceInfo.IsEnabled=!refreshing && selectedDevice!=null;
        OpenDevice.IsEnabled=!refreshing && selectedDevice is { } selected && !selected.Ambiguous(devices);
    }
    void DescribeDevice()
    {
        var disk=selectedDevice;
        bool choose=disk==null && devices.Count!=0;
        bool duplicate=disk?.Ambiguous(devices)==true;
        foreach(Button b in Devices.Children)
        {
            bool chosen=ReferenceEquals(b.DataContext,disk) && HomePage.IsVisible;
            b.Background=chosen?Brush("#23477A"):Brush("#0013223B");
            System.Windows.Automation.AutomationProperties.SetItemStatus(b,chosen?"已选中":"未选中");
        }
        bool excluded=disk==null && devices.Count==0 && exclusions.Count!=0;
        bool warn=choose || duplicate || excluded || inventoryFailed;
        DeviceLed.Fill=Brush(warn?"#BF6D10":disk==null?"#7788A3":"#119071");
        DeviceBadge.Foreground=Brush(warn?"#894909":disk==null?"#52657D":"#0C735B");
        DeviceBadge.Text=duplicate?"GPT 标识重复":choose?"等待选择":disk==null?"等待连接":
            disk.WindowsDriveLetter is char current?$"{disk.Bus}  ·  Windows 盘符 {current}:":$"{disk.Bus}  ·  已检测到";
        DeviceName.Text=disk?.Model??(choose?"请选择要读取的分区":"暂未检测到 APFS 磁盘");
        DeviceName.TextWrapping=excluded?TextWrapping.Wrap:TextWrapping.NoWrap;
        if(excluded){DeviceName.Text="检测到的 APFS 分区暂不可打开";DeviceBadge.Text="无法选择";}
        if(inventoryFailed){DeviceName.Text="设备清单不可用";DeviceBadge.Text="检测未完成";}
        if(inventoryDeferred){DeviceName.Text="设备清单尚未加载";DeviceBadge.Text="离线启动";}
        if(redetectRequired){DeviceName.Text="请重新检测磁盘";DeviceBadge.Text="待重新检测";}
        DeviceName.ToolTip=DeviceName.Text;
        DeviceSpecs.Text=inventoryDeferred?"需要查看 APFS 设备时，请点击「重新检测」。":
            choose?"从左侧选择分区，核对分区容量和标识前八位。":
            excluded?"点击上方「未开放」查看各分区的原因。":
            inventoryFailed?"请稍后重新检测。详细信息见本页下方。":
            disk==null?"接入磁盘后，点击「重新检测」。":
            $"磁盘 {disk.DiskNumber}   ·   分区 {disk.PartitionNumber}   ·   GPT";
        DevicePartition.Visibility=VisibleIf(disk!=null);
        DevicePartition.Text=disk==null?"":$"分区容量 {Display.Size(disk.Size)}   ·   标识 {ShortId(disk)}";
        DeviceNote.Text=duplicate?"标识重复。请只接入目标盘后重新检测。":
            choose?"↑ ↓ 移动，回车选择。选择不会打开磁盘。":
            disk==null?"也可以先打开下方的内置示例卷。":
            disk.WindowsDriveLetter!=null?"需管理员确认。仅本程序只读，原盘符仍可能写入。":"需管理员确认。本程序只读访问，不锁定源盘。";
        OpenDevice.Visibility=VisibleIf(disk!=null);
        DeviceInfo.Visibility=VisibleIf(disk!=null);
        UpdateDeviceActions();
        OpenDevice.Content=disk!=null && Reader?.Device?.Matches(disk)==true && !Reader.Failed?"返回当前卷":"只读打开";
    }
    async void ShowDeviceInfo(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen || selectedDevice is not { } d || refreshing)return;
        await Ask("设备详情","\uEDA2",[
            Body("查看详情无需提权。点击「只读打开」时，Windows 用户账户控制 (UAC) 会请求以管理员权限运行只读助手。"),
            Facts(("设备",d.ToString()),("总线",d.Bus),
                ("磁盘容量",$"{Display.Size(d.DiskSize)}  ·  {d.DiskSize:N0} 字节"),
                ("分区容量",$"{Display.Size(d.Size)}  ·  {d.Size:N0} 字节"),
                ("起始偏移",$"{d.Offset:N0} 字节"),("逻辑扇区",$"{d.Sector:N0} 字节"),
                ("检测时盘符",d.WindowsDriveLetter is char letter?$"Windows 盘符 {letter}:":"Windows 未报告盘符"),
                ("磁盘 GUID",d.DiskId.ToString()),("分区 GUID",d.PartitionId.ToString()),
                ("硬件标识",d.HasHardwareToken?"可用于本次核对，程序不保存设备序列号":"Windows 未提供，无法额外核对硬件标识")),
            Body(PhysicalDriveNotice(d)),
            Body("列表显示分区 GUID 的前八位。读取前会复查完整标识和磁盘布局。若设备与预期不符，请取消 Windows 确认。")
        ],[("close","关闭")]);
    }
    void Home(bool show)
    {
        HomePage.Visibility=VisibleIf(show);
        BrowserPage.Visibility=VisibleIf(!show);
        HomeButton.Background=show?Brush("#243E63"):Brush("#0013223B");
        CurrentButton.Background=show?Brush("#203653"):Brush("#2459BA");
        DescribeDevice();
    }
    void GoHome(object sender,RoutedEventArgs e)=>Home(true);
    void ShowActive(object sender,RoutedEventArgs e){if(Current!=null)Home(false);}
    async void Refresh(object sender,RoutedEventArgs e){ObserveDevices();if(await RefreshAsync())Toast("设备清单已更新。");}
    async void OpenDemo(object sender,RoutedEventArgs e)=>await OpenImageAsync(DemoPath);
    async void OpenImage(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen)return;
        var picker=new OpenFileDialog{Title="选择一个镜像，或同时选中同一套分段 DMG 的全部文件",CheckFileExists=true,Multiselect=true,
            DereferenceLinks=false,AddToRecent=false,
            Filter="磁盘镜像|*.apfs;*.img;*.raw;*.dd;*.dmg;*.dmgpart;*.sparseimage;*.bin|Mac 磁盘映像|*.dmg;*.dmgpart;*.sparseimage|所有文件|*.*"};
        if(picker.ShowDialog(this)!=true)return;
        if(picker.FileNames.Length>1)await OpenSegmentsAsync(picker.FileNames);
        else await OpenImageAsync(picker.FileName);
    }
    async void OpenBundle(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen)return;
        if(Reader?.Mount?.IsMounted==true){Toast("请先卸载正在使用的只读盘。");return;}
        var picker=new OpenFolderDialog{Title="选择以 .sparsebundle 结尾的文件夹",Multiselect=false,
            DereferenceLinks=false,AddToRecent=false};
        if(picker.ShowDialog(this)!=true)return;
        if(!Path.TrimEndingDirectorySeparator(picker.FolderName).EndsWith(".sparsebundle",StringComparison.OrdinalIgnoreCase))
        {Toast("请选择 .sparsebundle 文件夹本身，里面应有 Info.plist 和 bands。");return;}
        await OpenImageAsync(picker.FolderName);
    }
    void WindowDrag(object sender,DragEventArgs e)
    {
        e.Effects=CanChooseSource && e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            (files.Length==1 || IsSegmentSet(files))?DragDropEffects.Copy:DragDropEffects.None;
        e.Handled=true;
    }
    async void WindowDrop(object sender,DragEventArgs e)
    {
        if(CanChooseSource && e.Data.GetData(DataFormats.FileDrop) is string[] {Length:>0} list)
        {
            e.Handled=true;
            if(list.Length>1)await OpenSegmentsAsync(list);
            else if(IsIndex(list[0]))await OpenIndexAsync(list[0]);
            else await OpenImageAsync(list[0]);
        }
    }
    async void OpenSelected(object sender,RoutedEventArgs e)
    {
        if(selectedDevice is not { } dev || OverlayOpen || refreshing || dev.Ambiguous(devices))return;
        if(Reader?.Device?.Matches(dev)==true && !Reader.Failed){Home(false);return;}
        if(Reader?.Mount?.IsMounted==true){Toast("请先卸载正在使用的只读盘。");return;}
        await ChangeSource(async ()=>
        {
            Session s;
            try
            {
                s=await Work("只读打开物理盘","正在核对设备。请在 Windows 安全窗口中确认读取助手。",
                    (ct,_)=>Session.PhysicalAsync(dev,ct));
            }
            catch(Exception ex)
            {
                if(ex is not OperationCanceledException)ClearInterruptedDevice();
                if(Session.GetHelperExit(ex) is {} exit)await FinishHelper(dev.ToString(),exit);
                throw;
            }
            await LoadNew(s);
        });
    }
    internal async Task OpenImageAsync(string path)
    {
        if(OverlayOpen || Offline.IsVisible)return;
        if(Reader?.Mount?.IsMounted==true){Toast("请先卸载正在使用的只读盘。");return;}
        await ChangeSource(async ()=>
        {
            var s=await Work("打开磁盘镜像","正在识别容器并检查分区表。",
                (ct,_)=>Task.Run(()=>string.Equals(path,DemoPath,StringComparison.OrdinalIgnoreCase)?Session.Demo(ct):Session.Image(path,ct),ct));
            await LoadNew(s);
        });
    }
    async Task LoadNew(Session next)
    {
        try
        {
            var part=next.Layout.Count==1?next.Layout[0]:await PickPartition(next);
            if(part==null)return;
            var view=await Preview(next,part,null);
            await ChooseVolume(next,view,false);
        }
        finally
        {
            if(!ReferenceEquals(next,Reader))
            {
                await CloseConnection(next);
            }
        }
    }
    async Task Replace(Session next)
    {
        CloseDifferences(true);
        CloseLocal(true);
        CloseReview(true);
        if(!ReferenceEquals(Reader,next))
        {
            await ReleaseSession();
            if(next.Failed)throw new IOException(next.InterruptionReason??"新来源已停止读取。");
            Reader=next;
            sourceError=reason=>ReaderError(next,reason);
            sourceUnmounted=()=>ReaderUnmounted(next);
            next.Error+=sourceError;
            next.Unmounted+=sourceUnmounted;
            if(next.Failed)ReaderError(next,next.InterruptionReason??"新来源已停止读取。");
        }
        var catalog=Current!;
        var volume=catalog.Volume;
        here=catalog.Root;
        history.Clear();ahead.Clear();
        ClearListingState();
        ApplyTypes(catalog);
        ActiveGroup.Visibility=Visibility.Visible;
        ActiveName.Text=volume.Name;
        VolumeName.Text=catalog.Snapshot?.Name??volume.Name;
        VolumeName.ToolTip=VolumeName.Text+"\n"+next.Location;
        VolumeSummary.Text=$"{catalog.Stats.VisibleFiles:N0} 个文件  ·  {catalog.Stats.Folders:N0} 个文件夹  ·  版本 {volume.Xid}";
        VolumeSummary.ToolTip=next.Location;
        Title=volume.Name+"  ·  APFS Reader";
        Home(false);UpdateMount();
        _=RelistAsync();
    }
    void ReaderError(Session owner,string reason)=>Dispatcher.BeginInvoke(()=>
    {
        if(Reader!=owner || !owner.Failed || closed)return;
        if(owner.Device!=null)ClearInterruptedDevice();
        DismissStalePair();
        StopSearch();
        Listing.ItemsSource=null;
        ListingCount.Text="读取已停止";
        NoItems.Visibility=Visibility.Visible;
        EmptyText.Text=owner.InterruptionReason??"来源已断开或内容发生变化。请关闭当前来源，确认设备后重新打开。";
        UpdateMount();DescribeDevice();
        Review.UpdateAvailability();
        Local.UpdateAvailability();
        AlertText.ToolTip=owner.InterruptionReason??reason;
    });
    void ReaderUnmounted(Session owner)=>Dispatcher.BeginInvoke(()=>
    {
        if(Reader!=owner || closed)return;
        if(Reader.Mount==null){CancelReveal();DismissMedia();DismissStalePair();}
        UpdateMount();
    });
    async Task<bool> ReleaseSession(bool leaving=false)
    {
        CloseDifferences(true);
        CloseLocal(true);
        CloseReview(true);
        StopSearch();
        if(Reader is not { } s)return !leaving || await CanLeave();
        Reader=null;
        s.Error-=sourceError;s.Unmounted-=sourceUnmounted;
        sourceError=null;sourceUnmounted=null;
        bool released;
        try
        {
            here=null;history.Clear();ahead.Clear();
            Listing.ItemsSource=null;
            Title="APFS Reader  ·  只读盘";
            ActiveGroup.Visibility=Visibility.Collapsed;
            Home(true);
        }
        finally{released=await CloseConnection(s,leaving);}
        return released;
    }
    async void CloseCurrent(object sender,RoutedEventArgs e)
    {
        await ChangeSource(async ()=>
        {
            if(Reader?.Mount?.IsMounted==true && !await ConfirmUnmount())return;
            if(Reader?.Mount?.IsMounted==true)await UnmountAsync();
            await ReleaseWithNotice();
        });
    }
    async void WindowClosing(object? sender,CancelEventArgs e)
    {
        if(closed)return;
        e.Cancel=true;
        if(closing)return;
        if(workCancel!=null)
        {
            CancelWork();Toast("正在停止操作，请稍后再关闭。");return;
        }
        if(OverlayOpen){Answer(null);return;}
        if(changingSource){Toast("正在处理来源，请稍后再关闭。");return;}
        closing=true;
        try
        {
            if(Reader?.Mount?.IsMounted==true)
            {
                if(!await ConfirmUnmount())return;
                await UnmountAsync();
            }
            if(!await ReleaseSession(leaving:true))return;
            lifetime.Cancel();autoHide.Stop();CloseIndex();
            closed=true;
            _=Dispatcher.BeginInvoke(Close);
        }
        catch(Exception ex){await ShowFailure(ex);}
        finally{closing=false;}
    }
}
