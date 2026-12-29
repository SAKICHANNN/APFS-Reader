using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Apfs.Core;
using Apfs.Device;
using Apfs.Export;
using Apfs.Mount;
using Apfs.Reader;
using ReaderView=Apfs.Reader.View;
namespace Apfs.Desktop;

public partial class MainWindow
{
    Task<Partition?> PickPartition(Session s)=>Pick(VolumeText.ChoosePartition,VolumeText.VerifiedPartitions,s.Layout,
        p=>VolumeText.PartitionInfo(p.Label,Display.Size(p.Length),p.Start),s.Active?.Partition);
    Task<ReaderView> Preview(Session s,Partition p,ulong? xid)=>Work(VolumeText.Inspect,VolumeText.Inspecting,
        (ct,progress)=>Task.Run(()=>s.Preview(p,xid,ct,progress),ct));

    sealed record VolumeOption(int Number,VolumeHeader Volume)
    {
        public string Name=>DirectoryIndex.Label(Volume.Name);
        public override string ToString()=>$"{Number}  ·  {(Volume.Unsupported==null?"":VolumeText.Unavailable)}{Name}  ·  {Volume.RoleName}  ·  ID {Volume.Id}";
        public string Search=>VolumeText.VolumeOption(this,Volume.Uuid,Volume.Xid,Display.Stamp(Volume.ModifiedUtc),Volume.FileCount);
    }
    Border VolumeFacts(VolumeOption row)
    {
        var v=row.Volume;
        return Facts((VolumeText.Name,row.Name),(VolumeText.Uuid,v.Uuid.ToString("D")),(VolumeText.ObjectId,v.Id.ToString()),
            (VolumeText.Updated,Display.Stamp(v.ModifiedUtc)),(VolumeText.Version,VolumeText.VolumeSummary(v.Xid,v.RoleName,v.FileCount)));
    }
    async Task<VolumeOption?> PickVolumeRow(VolumeOption[] rows,ulong checkpoint)
    {
        var choices=new ComboBox{Margin=new Thickness(0,7,0,5)};
        AutomationProperties.SetName(choices,VolumeText.ChooseVolume);
        var details=new ContentControl{HorizontalContentAlignment=HorizontalAlignment.Stretch};
        choices.SelectionChanged+=(_,_)=>details.Content=choices.SelectedItem is VolumeOption row?VolumeFacts(row):null;
        var fields=new List<UIElement>{Body(VolumeText.VolumeHint(checkpoint,rows.Length))};
        TextBox? filter=null;
        if(rows.Length>16)
        {
            filter=new TextBox{MaxLength=200};
            AutomationProperties.SetName(filter,VolumeText.Filter);
            fields.Add(Caption(VolumeText.FilterHint));
            fields.Add(new Border{Style=(Style)FindResource("InputShell"),Child=filter});
        }
        var count=Body("");
        fields.Add(choices);
        if(filter!=null)fields.Add(count);
        fields.Add(details);
        var answer=Ask(VolumeText.ChooseVolume,"\uE81C",fields,[("cancel",VolumeText.Cancel),("ok",VolumeText.Continue)]);
        var accept=(Button)ModalButtons.Children[1];
        void UpdateChoices()
        {
            string query=filter?.Text.Trim()??"";
            var found=query.Length==0?rows:rows.Where(x=>x.Search.Contains(query,StringComparison.OrdinalIgnoreCase)).ToArray();
            var prior=choices.SelectedItem as VolumeOption;
            choices.IsDropDownOpen=false;
            choices.ItemsSource=found;
            choices.SelectedItem=prior!=null && found.Contains(prior)?prior:
                found.FirstOrDefault(x=>x.Volume.Unsupported==null)??found.FirstOrDefault();
            choices.IsEnabled=accept.IsEnabled=found.Length>0;
            count.Text=found.Length==0?VolumeText.NoMatch:VolumeText.Matches(found.Length,rows.Length);
        }
        UpdateChoices();
        if(filter!=null)
        {
            filter.TextChanged+=(_,_)=>UpdateChoices();
            filter.KeyDown+=(_,e)=>
            {
                if(e.Key!=Key.Down || !choices.IsEnabled)return;
                choices.Focus();choices.IsDropDownOpen=true;e.Handled=true;
            };
            filter.Focus();
        }
        return await answer=="ok"?choices.SelectedItem as VolumeOption:null;
    }
    internal async Task<VolumeHeader?> PickVolume(Session s,IReadOnlyList<VolumeHeader> volumes,ulong checkpoint)
    {
        void CheckSource()
        {
            if(s.Failed)throw new IOException(s.InterruptionReason??VolumeText.Stopped);
        }
        var rows=volumes.Select((v,i)=>new VolumeOption(i+1,v)).ToArray();
        while(!closed && rows.Length!=0)
        {
            CheckSource();
            var row=rows.Length==1?rows[0]:await PickVolumeRow(rows,checkpoint);
            if(row==null || closed)return null;
            CheckSource();
            if(row.Volume.Unsupported is not {} reason)return row.Volume;
            if(await Ask(VolumeText.ReadFailed,"\uE72E",[VolumeFacts(row),Body(reason),
                Body(VolumeText.NoPassword)],
                rows.Length==1?null:[("cancel",VolumeText.Cancel),("back",VolumeText.Back)])!="back")return null;
        }
        return null;
    }
    async Task ChooseVolume(Session s,ReaderView view,bool prompt)
    {
        var select=view.Selection;
        if(select.Volumes.Count==0)
        {
            await Ask(VolumeText.None,"\uE946",[Body(string.Join("\n",select.Log.Notices.Select(n=>n.Detail)
                .DefaultIfEmpty(VolumeText.ContainerEmpty)))]);
            return;
        }
        var volume=await PickVolume(s,select.Volumes,select.Checkpoint.Xid);
        if(volume==null)return;
        Snapshot? snap=null;
        if(prompt && volume.Snapshots>0)
        {
            string? action=await Ask(VolumeText.VolumeStatus,"\uE81C",
                [Body(VolumeText.VersionSummary(volume.Name,volume.Xid)),Body(VolumeText.Snapshots(volume.Snapshots))],
                [("cancel",VolumeText.Cancel),("snap",VolumeText.SeeSnapshots),("live",VolumeText.OpenVersion)]);
            if(action=="snap")
            {
                var choices=await Work(VolumeText.ReadSnapshots,VolumeText.CheckSnapshots,
                    (ct,_)=>Task.Run(()=>select.GetSnapshots(volume,ct),ct));
                snap=await Pick(VolumeText.ChooseSnapshot,VolumeText.SnapshotOrder,choices,
                    v=>$"{v.Name}    ·    {Display.Stamp(v.CreatedUtc)}    ·    {v.Xid}",next:VolumeText.ReadSnapshot);
                if(snap==null)return;
            }
            else if(action!="live")return;
        }
        if(select.Historical)
        {
            string text=select.Log.Notices.FirstOrDefault(n=>n.Code=="checkpoint.fallback")?.Detail??
                VolumeText.CheckpointIntro(select.Checkpoint.Xid);
            if(await Ask(VolumeText.Past,"\uE7BA",[Body(text),Body(VolumeText.PastRisk)],
                [("cancel",VolumeText.Cancel),("open",VolumeText.BrowsePast)],true)!="open")return;
        }
        try
        {
            await Work(VolumeText.Building,volume.Name+VolumeText.IndexOnly,
                (ct,progress)=>Task.Run(()=>s.Read(view,volume,snap,ct,progress),ct));
            await Replace(s);
        }
        catch(InvalidDataException ex)when(view.Container.Checkpoints.Count>1 && !prompt)
        {
            if(await Ask(VolumeText.InvalidIndex,"\uE7BA",[Body(ex.Message),Body(VolumeText.OtherOptions)],
                [("cancel",VolumeText.Cancel),("other",VolumeText.SeeOthers)],true)=="other")
                await PickCheckpoint(s,view);
        }
    }
    async Task PickCheckpoint(Session s,ReaderView view)
    {
        var list=view.Container.Checkpoints;
        var cp=list.Count>1?await Pick(VolumeText.ChooseCheckpoint,VolumeText.CheckpointHint,list,
            item=>VolumeText.CheckpointSummary(item.Xid,item.VolumeIds.Count)+
                (ReferenceEquals(item,view.Container.Latest)?VolumeText.Latest:VolumeText.Historical),view.Selection.Checkpoint):list.FirstOrDefault();
        if(cp==null)return;
        var next=ReferenceEquals(cp,view.Selection.Checkpoint)?view:await Preview(s,view.Partition,cp.Xid);
        await ChooseVolume(s,next,true);
    }
    async void ChooseVersion(object sender,RoutedEventArgs e)
    {
        if(Reader is not {Active:{ } view} s || OverlayOpen)return;
        if(s.Mount?.IsMounted==true){Toast(VolumeText.EjectBeforeVersion);return;}
        await Protect(async ()=>
        {
            if(s.Layout.Count>1)
            {
                var p=await PickPartition(s);
                if(p==null)return;
                if(!ReferenceEquals(p,view.Partition))view=await Preview(s,p,null);
            }
            if(ReferenceEquals(view,s.Active) && view.Container.Checkpoints.Count==1 &&
                view.Selection.Volumes.Count==1 && view.Selection.Volumes[0].Snapshots==0)
            {
                await Ask(VolumeText.Versions,"\uE81C",[Body(VolumeText.SingleCheckpoint),
                    Facts((VolumeText.Name,view.Selection.Volumes[0].Name),(VolumeText.Checkpoint,view.Selection.Checkpoint.Xid.ToString()),
                    (VolumeText.Version,view.Selection.Volumes[0].Xid.ToString()))]);
                return;
            }
            await PickCheckpoint(s,view);
        });
    }

    void RefreshLetters()
    {
        string? old=LetterChoice.SelectedItem as string;
        var names=DriveLetters.Choices().Select(c=>c+":").ToArray();
        LetterChoice.ItemsSource=names;
        LetterChoice.SelectedIndex=names.Length==0?-1:Math.Max(0,Array.IndexOf(names,old));
        bool available=MountRuntime.Version!=null;
        bool ready=Current!=null && Reader is {Failed:false,Mount:null} && available;
        FolderButton.IsEnabled=ready;
        FolderButton.ToolTip=available?VolumeText.AsFolderHint:VolumeText.NoWinFsp;
        AttachButton.IsEnabled=ready && names.Length>0;
        AttachButton.ToolTip=!available?VolumeText.NoWinFsp:names.Length==0?VolumeText.NoLetters:VolumeText.MountTip;
    }
    void LetterRefresh(object? sender,EventArgs e)=>RefreshLetters();
    void UpdateMount()
    {
        if(Reader is not {Catalog:{ } c} s)return;
        var m=s.Mount;
        bool mounted=m?.IsMounted==true;
        bool dual=mounted && m?.Reference!=null;
        bool folder=mounted && m?.UsesFolder==true;
        bool disconnected=s.Failed;
        LocationTools.IsEnabled=TypeFilter.IsEnabled=LetterChoice.IsEnabled=!disconnected;
        MountPanel.Visibility=VisibleIf(!mounted);
        MountedPanel.Visibility=VisibleIf(mounted);
        if(!mounted)RefreshLetters();
        ExplorerButton.IsEnabled=!disconnected && m?.Ready==true;
        UpdateExplorerCaption();
        ReviewButton.IsEnabled=!disconnected || Review.Current?.Catalog==c;
        UpdateLocalButton();
        UpdateDifferences(s,c,disconnected,mounted);
        VersionButton.IsEnabled=!mounted && !disconnected;
        VersionButton.Visibility=VisibleIf(!mounted);
        MountStatusButton.Visibility=VisibleIf(mounted);
        MountStatusButton.IsEnabled=mounted && !disconnected && m?.Ready==true;
        AlertClose.Visibility=VisibleIf(disconnected);
        VersionButton.ToolTip=mounted?VolumeText.DisconnectFirst:VolumeText.SeeVersions;
        QualityPill.Visibility=VisibleIf(mounted || c.NeedsAttention || c.Snapshot!=null || disconnected);
        var tag=disconnected?VolumeText.Halted:folder?VolumeText.ReadOnlyFolder:
            dual?m!.Letter+": / "+m.Reference!.Letter+VolumeText.DriveLabel:mounted?m!.Letter+VolumeText.DriveLabel:BrowserText.CatalogStatus(c);
        QualityText.Text=tag;
        bool attention=disconnected || c.NeedsAttention || m?.Comparison?.Limited==true;
        QualityText.Foreground=Brush(attention?"#945113":"#047861");
        QualityPill.Background=Brush(attention?"#FFF0DA":"#DCF5EB");
        QualityPill.ToolTip=folder?VolumeText.AsFolderHint:dual?VolumeText.PairInfo(m!.Letter,m.Comparison!.Current.Label,m.Reference!.Letter,m.Comparison.Reference.Label):null;
        string origin=SourceKind(s);
        ActiveDetail.Text=disconnected?VolumeText.ReadStopped:mounted?
            origin+"  ·  "+(folder?VolumeText.FolderLabel:dual?$"{m!.Letter}: / {m.Reference!.Letter}:":m!.Letter+":"):c.Snapshot!=null?VolumeText.VolumeSnapshot:origin;
        ActiveDetail.ToolTip=origin+"\n"+s.Location;
        UpdateWarning(c,disconnected);
        SelectionChanged(this,null!);
    }
    bool SparseNotice=>Reader is {Failed:false,SparseInfo:{Directory:true,ZeroBytes:>0},Catalog:{NeedsAttention:false}} &&
        Reader.Mount?.Comparison?.Limited!=true;
    void UpdateWarning(Catalog c,bool disconnected)
    {
        if(SparseNotice && !disconnected)
        {
            Alert.Visibility=Visibility.Visible;
            AlertText.Text=VolumeText.ZeroFill;
            AlertText.ToolTip=VolumeText.ZeroFillDetail;
            return;
        }
        if(!disconnected && !c.NeedsAttention && Reader?.Mount is {Comparison:{Limited:true} pair,Reference:{} other} m)
        {
            Alert.Visibility=Visibility.Visible;
            AlertText.Text=VolumeText.DrivePair(m.Letter,other.Letter)+PairDescription(pair);
            AlertText.ToolTip=AlertText.Text;
            return;
        }
        Alert.Visibility=VisibleIf(c.NeedsAttention||c.Stats.PathsToReview>0||disconnected);
        string reason=Reader?.InterruptionReason??c.Failure??VolumeText.Lost;
        AlertText.ToolTip=disconnected?reason:null;
        AlertText.Text=disconnected?(reason.Length>88 || reason.Contains('\n') || reason.Contains('\r')?
            VolumeText.Failure:UiLanguage.English?VolumeText.StoppedMessage+" "+reason:
                reason.Contains(VolumeText.Stop)?reason:VolumeText.StoppedMessage+reason):
            c.IndexProtection is {} guard?VolumeText.IndexOverlap(guard.BlockedStreams):
            c.SpaceReview is {Complete:true,FreeIndexBlocks:>0} index?
                VolumeText.FreeNotice(index.FreeIndexBlocks)+(index.BlockedStreams>0?VolumeText.ExtraNotice(index.BlockedStreams):"")+VolumeText.DetailsHint:
            c.SpaceReview is {Consistent:false} check?(check.BlockedStreams>0?
                VolumeText.BitmapNotice(check.BlockedStreams):
                VolumeText.AllocationNotice):
            !Whole && here is {MissingBranches:>0} folder?(c.Historical?VolumeText.HistoricalNotice:"")+Display.Gap(folder):
            c.Historical?VolumeText.ReuseRisk:
            c.Stats.LocatedBranches>0?VolumeText.IncompleteFolders(c.Stats.FoldersWithGaps):
            c.Stats.PathsToReview>0?
                Display.IdentitySummary(c.Stats)+VolumeText.IdentityHint:
            VolumeText.PartialIndex(c.Stats.Unavailable);
    }
    void OpenDrives(object sender,RoutedEventArgs e)
    {
        if(closed || closing || OverlayOpen)return;
        try
        {
            DriveChoice? choice=null;
            if(Reader is {Catalog:not null,Failed:false} s && ActiveGroup.IsVisible && !HomePage.IsVisible)
                choice=DriveCenter.Capture(s);
            else if(HomePage.IsVisible && !refreshing && selectedDevice is {} device && !device.Ambiguous(devices) &&
                device.HasHardwareToken)
                choice=DriveCenter.Physical(device);
            ManageDrives(choice,null,false);
        }
        catch(Exception ex){Toast(Display.Error(ex));}
    }
    void ManageDrives(DriveChoice? choice,char? prefer,bool resources)
    {
        if(ManagedDrives!=null){ManagedDrives(choice,prefer,resources);return;}
        var center=new DriveCenter(choice,prefer,resources){Owner=this,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        center.ShowDialog();
        if(Reader!=null && !closed)UpdateMount();
    }
    async void Attach(object sender,RoutedEventArgs e)
    {
        if(Reader is not {Catalog:{ } cat,Failed:false,Mount:null} s ||
            LetterChoice.SelectedItem is not string letter || OverlayOpen)return;
        bool choose=sender==MountOptions;
        await Protect(async ()=>
        {
            bool acknowledge=cat.NeedsAttention || cat.Stats.PathsToReview>0,resources=false;
            if(choose)
            {
                var enable=ResourceOption(false);
                var fields=new List<UIElement>{Facts((VolumeText.OpenAs,letter+VolumeText.ReadOnlyRoot),(VolumeText.Source,SourceKind(s)),
                    (VolumeText.Versions,$"{cat.Volume.Name}  ·  {cat.Volume.Xid}"))};
                if(acknowledge)fields.Add(Body(Display.Risk(cat)));
                fields.Add(enable);
                fields.Add(Body(ForkNote));
                fields.Add(Body(VolumeText.BackgroundTip));
                string? answer=await Ask(VolumeText.Options,acknowledge?"\uE7BA":"\uE713",fields,
                    [("cancel",VolumeText.Cancel),("background",VolumeText.Background),("mount",VolumeText.Mount)],acknowledge);
                if(answer=="background")
                {
                    if(!closed && Reader==s && s.Catalog==cat && !s.Failed)
                        ManageDrives(DriveCenter.Capture(s),letter[0],enable.IsChecked==true);
                    return;
                }
                if(answer!="mount")return;
                resources=enable.IsChecked==true;
            }
            else if(acknowledge && await Ask(VolumeText.Confirm,"\uE7BA",[Body(Display.Risk(cat))],
                [("cancel",VolumeText.Cancel),("open",VolumeText.Mount)],true)!="open")return;
            if(closed || Reader!=s || s.Catalog!=cat || s.Failed || s.Mount!=null)return;
            try
            {
                var m=await Work(VolumeText.Mounting+letter,VolumeText.MountChecks,
                    (_,_)=>Task.Run(()=>s.Attach(letter[0],acknowledge,resources)),false);
                if(Reader==s && s.Mount==m && m.Ready)Toast(VolumeText.Mounted(m.Root)+(resources?VolumeText.ForkEnabled:""));
            }
            finally{UpdateMount();}
        });
    }
    async void OpenExplorer(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen || Reader?.Mount is not {Ready:true} m)return;
        await Protect(async ()=>
        {
            if(m.Reference!=null){await ManagePair(m);return;}
            await Task.Run(m.Check);
            if(Reader?.Mount!=m || !m.Ready)return;
            OpenFolder(m.Root);
        });
    }
    void UpdateExplorerCaption()
    {
        var group=Reader?.Mount;
        ExplorerButton.Content=group?.UsesFolder==true?VolumeText.OpenFolder:
            group?.Reference!=null?VolumeText.ManagePair:group!=null?
            (layoutBand?.Narrow==true?VolumeText.Open+group.Root:VolumeText.Open+group.Root+VolumeText.DriveRoot):VolumeText.OpenDrive;
        ExplorerButton.ToolTip=group?.UsesFolder==true?VolumeText.FolderExplorerHint:
            group?.Reference!=null?VolumeText.PairHint:
            VolumeText.ExplorerHint;
    }
    internal static void OpenFolder(string path)
    {
        // Always launch the OS Explorer binary. No file or URI from APFS is executable here.
        string explorer=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe");
        var options=new ProcessStartInfo(explorer){UseShellExecute=false,WorkingDirectory=AppContext.BaseDirectory};
        options.ArgumentList.Add(path);
        Process.Start(options)?.Dispose();
    }
    static string StopAdvice(MountedVolumes group)=>group.UsesFolder?VolumeText.FinishInExplorer:group.Reference==null?
        VolumeText.FinishCopy:
        VolumeText.FinishBoth;
    async Task<bool> ConfirmUnmount()=>Reader?.Mount is not {} group ||
        await UnmountDecision(group,false)=="unmount" && Reader?.Mount==group;
    async Task UnmountAsync()
    {
        CancelReveal();
        var approval=acceptedStop;
        acceptedStop=null;
        if(Reader is not {Mount:{} group} s)return;
        if(approval is not {} prior || prior.Owner!=group.Counters)
            throw new InvalidOperationException(VolumeText.MountChanged);
        var before=StopSnapshot.Capture(group);
        try
        {
            await Work(VolumeText.Disconnecting,VolumeText.Waiting,async (_,_)=>{await Task.Run(s.Unmount);return true;},false);
        }
        catch(Exception error)
        {
            var last=StopSnapshot.Capture(group);
            if(!last.HasIncidents)throw;
            throw new IOException(Display.Error(error)+"\n"+last.IncidentSummary()+"\n"+StopCountNote,error);
        }
        var final=StopSnapshot.Capture(group);
        UpdateMount();
        if(!closed && Reader==s)await ShowUnmountResult(prior.Shown,before,final,!s.Failed);
    }
    async void DetachDrive(object sender,RoutedEventArgs e)
    {
        if(Reader?.Mount is not {IsMounted:true} drive || OverlayOpen)return;
        await Protect(()=>AskToDetach(drive));
    }
    async Task AskToDetach(MountedVolumes drive)
    {
        if(Reader is not {} session || session.Mount!=drive)return;
        if(session.Device==null)
        {
            if(await ConfirmUnmount() && Reader?.Mount==drive)await UnmountAsync();
            return;
        }
        var answer=await UnmountDecision(drive,true);
        if(answer is not ("keep" or "close") || Reader?.Mount!=drive)return;
        await UnmountAsync();
        if(answer=="close" && Reader==session)
        {
            await ReleaseWithNotice();
        }
    }
}
