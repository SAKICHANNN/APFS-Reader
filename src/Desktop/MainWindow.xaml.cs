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
        TypeFilter.ToolTip=BrowserText.FilterType;
        RuntimeStatus.Text=MountRuntime.Version is string v?"WinFsp "+v:BrowserText.MissingRuntime;
        DemoButton.IsEnabled=File.Exists(DemoPath);
        if(!DemoButton.IsEnabled)DemoButton.ToolTip=BrowserText.MissingDemo;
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
        else if(args.Length!=0)Toast(BrowserText.NeedSource);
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
        if(showProgress)HomeSubtitle.Text=BrowserText.Scanning;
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
        DeviceExclusions.Content=BrowserText.UnavailableCount(exclusions.Count);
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
        EmptyDevices.Text=inventoryDeferred?BrowserText.NotScanned:inventoryFailed?BrowserText.ListUnavailable:exclusions.Count>0?BrowserText.NoneAvailable:BrowserText.NoneFound;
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
            text.Children.Add(Line(BrowserText.Partition(t.DiskNumber,t.PartitionNumber),"#DAE7FA"));
            text.Children.Add(Line($"{Display.Size(t.Size)}  ·  {ShortId(t)}","#B6CDED"));
            var description=BrowserText.PartitionInfo(t,Display.Size(t.Size),ShortId(t))+
                (t.WindowsDriveLetter is char letter?BrowserText.LetterAtScan(letter):"");
            var b=new Button{Style=(Style)DeviceScroll.FindResource("DeviceChoice"),Content=text,ToolTip=description,DataContext=t,
                TabIndex=Devices.Children.Count};
            System.Windows.Automation.AutomationProperties.SetName(b,description);
            System.Windows.Automation.AutomationProperties.SetHelpText(b,BrowserText.PartitionHint);
            DeviceSpacing(b);
            b.Click+=(_,_)=>
            {
                if(!Devices.Children.Contains(b) || !devices.Contains(t))return;
                selectedDevice=t;requireChoice=false;Home(true);
                b.BringIntoView();
            };
            Devices.Children.Add(b);
        }
        HomeSubtitle.Text=inventoryDeferred?BrowserText.ScanFirst:
            error!=null?BrowserText.ListFailed:
            exclusions.Count>0?BrowserText.PartitionCount(found.Count,exclusions.Count):
            found.Count==0?BrowserText.ConnectPrompt:BrowserText.Discovered(found.Count);
        HomeFoot.Text=error??BrowserText.DropHint;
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
            System.Windows.Automation.AutomationProperties.SetItemStatus(b,chosen?BrowserText.Selected:BrowserText.Unselected);
        }
        bool excluded=disk==null && devices.Count==0 && exclusions.Count!=0;
        bool warn=choose || duplicate || excluded || inventoryFailed;
        DeviceLed.Fill=Brush(warn?"#BF6D10":disk==null?"#7788A3":"#119071");
        DeviceBadge.Foreground=Brush(warn?"#894909":disk==null?"#52657D":"#0C735B");
        DeviceBadge.Text=duplicate?BrowserText.DuplicateId:choose?BrowserText.WaitingSelect:disk==null?BrowserText.WaitingConnect:
            disk.WindowsDriveLetter is char current?BrowserText.WindowsLetter(disk.Bus,current):BrowserText.Detected(disk.Bus);
        DeviceName.Text=disk?.Model??(choose?BrowserText.ChoosePartition:BrowserText.NoDisk);
        DeviceName.TextWrapping=excluded?TextWrapping.Wrap:TextWrapping.NoWrap;
        if(excluded){DeviceName.Text=BrowserText.Unavailable;DeviceBadge.Text=BrowserText.NoSelection;}
        if(inventoryFailed){DeviceName.Text=BrowserText.ListUnavailable;DeviceBadge.Text=BrowserText.ScanIncomplete;}
        if(inventoryDeferred){DeviceName.Text=BrowserText.NotLoaded;DeviceBadge.Text=BrowserText.Offline;}
        if(redetectRequired){DeviceName.Text=BrowserText.ScanAgain;DeviceBadge.Text=BrowserText.ScanPending;}
        DeviceName.ToolTip=DeviceName.Text;
        DeviceSpecs.Text=inventoryDeferred?BrowserText.ScanHint:
            choose?BrowserText.VerifyChoice:
            excluded?BrowserText.UnavailableHint:
            inventoryFailed?BrowserText.RetryScan:
            disk==null?BrowserText.ConnectThenScan:
            BrowserText.Gpt(disk.DiskNumber,disk.PartitionNumber);
        DevicePartition.Visibility=VisibleIf(disk!=null);
        DevicePartition.Text=disk==null?"":BrowserText.CapacityAndId(Display.Size(disk.Size),ShortId(disk));
        DeviceNote.Text=duplicate?BrowserText.IdConflict:
            choose?BrowserText.SelectHint:
            disk==null?BrowserText.TrySample:
            disk.WindowsDriveLetter!=null?BrowserText.OtherWriters:BrowserText.NoLock;
        OpenDevice.Visibility=VisibleIf(disk!=null);
        DeviceInfo.Visibility=VisibleIf(disk!=null);
        UpdateDeviceActions();
        OpenDevice.Content=disk!=null && Reader?.Device?.Matches(disk)==true && !Reader.Failed?BrowserText.BackVolume:BrowserText.OpenReadOnly;
    }
    async void ShowDeviceInfo(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen || selectedDevice is not { } d || refreshing)return;
        await Ask(BrowserText.DeviceInfo,"\uEDA2",[
            Body(BrowserText.DeviceInfoHint),
            Facts((BrowserText.Device,d.ToString()),(BrowserText.Bus,d.Bus),
                (BrowserText.DiskSize,BrowserText.BytesAndSize(Display.Size(d.DiskSize),d.DiskSize)),
                (BrowserText.PartitionSize,BrowserText.BytesAndSize(Display.Size(d.Size),d.Size)),
                (BrowserText.ByteOffset,BrowserText.Bytes(d.Offset)),(BrowserText.LogicalSector,BrowserText.Bytes(d.Sector)),
                (BrowserText.DriveAtScan,d.WindowsDriveLetter is char letter?BrowserText.Letter(letter):BrowserText.LetterUnknown),
                (BrowserText.DiskGuid,d.DiskId.ToString()),(BrowserText.PartitionGuid,d.PartitionId.ToString()),
                (BrowserText.HardwareId,d.HasHardwareToken?BrowserText.HardwareAvailable:BrowserText.HardwareUnavailable)),
            Body(PhysicalDriveNotice(d)),
            Body(BrowserText.CheckIdentity)
        ],[("close",BrowserText.Close)]);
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
    async void Refresh(object sender,RoutedEventArgs e){ObserveDevices();if(await RefreshAsync())Toast(BrowserText.ScanUpdated);}
    async void OpenDemo(object sender,RoutedEventArgs e)=>await OpenImageAsync(DemoPath);
    async void OpenImage(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen)return;
        var picker=new OpenFileDialog{Title=BrowserText.SelectImage,CheckFileExists=true,Multiselect=true,
            DereferenceLinks=false,AddToRecent=false,
            Filter=BrowserText.ImageFilter};
        if(picker.ShowDialog(this)!=true)return;
        if(picker.FileNames.Length>1)await OpenSegmentsAsync(picker.FileNames);
        else await OpenImageAsync(picker.FileName);
    }
    async void OpenBundle(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen)return;
        if(Reader?.Mount?.IsMounted==true){Toast(BrowserText.UnmountFirst);return;}
        var picker=new OpenFolderDialog{Title=BrowserText.BundlePicker,Multiselect=false,
            DereferenceLinks=false,AddToRecent=false};
        if(picker.ShowDialog(this)!=true)return;
        if(!Path.TrimEndingDirectorySeparator(picker.FolderName).EndsWith(".sparsebundle",StringComparison.OrdinalIgnoreCase))
        {Toast(BrowserText.NeedBundle);return;}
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
        if(Reader?.Mount?.IsMounted==true){Toast(BrowserText.UnmountFirst);return;}
        await ChangeSource(async ()=>
        {
            Session s;
            try
            {
                s=await Work(BrowserText.OpeningDevice,BrowserText.ConfirmHelper,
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
        if(Reader?.Mount?.IsMounted==true){Toast(BrowserText.UnmountFirst);return;}
        await ChangeSource(async ()=>
        {
            var s=await Work(BrowserText.OpeningImage,BrowserText.CheckingLayout,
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
            if(next.Failed)throw new IOException(next.InterruptionReason??BrowserText.NewSourceStopped);
            Reader=next;
            sourceError=reason=>ReaderError(next,reason);
            sourceUnmounted=()=>ReaderUnmounted(next);
            next.Error+=sourceError;
            next.Unmounted+=sourceUnmounted;
            if(next.Failed)ReaderError(next,next.InterruptionReason??BrowserText.NewSourceStopped);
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
        VolumeSummary.Text=BrowserText.VolumeSummary(catalog.Stats.VisibleFiles,catalog.Stats.Folders,volume.Xid);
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
        ListingCount.Text=BrowserText.ReadStopped;
        NoItems.Visibility=Visibility.Visible;
        EmptyText.Text=owner.InterruptionReason??BrowserText.SourceChanged;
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
            Title=BrowserText.ReadOnlyTitle;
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
            CancelWork();Toast(BrowserText.ClosingBusy);return;
        }
        if(OverlayOpen){Answer(null);return;}
        if(changingSource){Toast(BrowserText.SourceBusy);return;}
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
