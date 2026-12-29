using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // A real credential file in isolated scratch, simulated device operations.
    // No driver, picker, clipboard, device enumeration,
    // elevation, physical helper, journal file or drive host is invoked.
    static async Task DeviceDialogChecks()
    {
        string run="device-dialog-"+Guid.NewGuid().ToString("N");
        foreach(string parent in new[]{Root,Screens})
            Need((File.GetAttributes(parent)&FileAttributes.ReparsePoint)==0,"ordinary screen folder");
        Directory.CreateDirectory(Path.Combine(Screens,run));
        Console.WriteLine("SCREENS  "+run);
        string index=Path.Combine(Root,"scratch","剪辑工作盘.apfsidx");
        string log=Path.Combine(Root,"scratch","现场剪辑.apfswork");
        string copy=Path.Combine(Root,"scratch","现场剪辑-恢复.apfswork");
        string digest=new('A',64),whole=new('B',64),prefix=new('C',64);
        var device=new Target(7,4,"Synthetic archive","USB",512,4_000_000_000_000,
            1048576,2_000_000_000_000,Guid.NewGuid(),Guid.NewGuid());
        var selected=new DeviceVolume(device.PartitionId,Guid.NewGuid(),314,Guid.NewGuid(),312,"摄影存档");
        var other=selected with{VolumeId=Guid.NewGuid(),Name="同名\u202e卷\n"+new string('名',128)};
        long size=((device.Size+(1<<20)-1)>>20)*32+96;
        int scans=0,captures=0,previews=0,publications=0;
        bool failRead=false,failCopy=false;
        var result=new WorkspaceRecoveryResult(new('D',64),40,360448,356352,4096,whole,prefix,4,16200,
            "将保留 40 次完整提交，不含最后 4096 字节未提交记录。最近的编辑可能缺失。");
        var api=new DeviceDialogOperations(size,(cancel,progress)=>
        {
            scans++;
            if(failRead)throw new IOException("无法确认只读通道，请勿拔线。");
            return Task.FromResult<IReadOnlyList<DeviceVolume>>([selected,other]);
        },(v,file,c,p)=>
        {
            Need(v==selected && file==index,"exact index parameters");
            captures++;
            return Task.FromResult(new PartitionIndexReceipt(device.Size,size,whole,digest,prefix,
                v.ContainerId,v.Checkpoint,v.VolumeId,v.VolumeXid));
        },(r,v,c,p)=>
        {
            previews++;
            Need(r.ExpectedWorkspace==null && r.Workspace==log && r.ExpectedIndex==digest &&
                r.PartitionIndex==index && r.Volume==v.VolumeId && v==selected,"preview original and index");
            return Task.FromResult(result);
        },(r,v,c,p)=>
        {
            publications++;
            Need(v==selected && r.Workspace==log && r.ExpectedWorkspace==whole && r.Destination==copy,
                "explicit approval bound to full source and distinct path");
            if(failCopy)throw new IOException("模拟设备关闭状态未知，请不要使用本次结果。");
            return Task.FromResult(result);
        });
        List<DeviceReceipt> history=[];
        var d=new DeviceWorkspaceDialog(device,'T',null,history.Add,api);
        var root=(FrameworkElement)d.Content;
        async Task Render(string name,bool shortForm=false,bool end=false)
        {
            var size=shortForm?new Size(464,350):new Size(664,731);
            void Fit()
            {
                root.Measure(size);
                root.Arrange(new Rect(size));
                root.UpdateLayout();
            }
            Fit();
            if(end)d.Viewport.ScrollToEnd();else d.Viewport.ScrollToTop();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Fit();
            Need(!d.IsVisible && PresentationSource.FromVisual(root)==null &&
                d.Viewport.ScrollableWidth==0 && d.Viewport.ViewportHeight>=60,"detached device dialog");
            foreach(var c in new Control[]{d.ReadVolumes,d.Volumes,d.ActionMode,d.IndexFile,d.PickIndexFile,d.Apply,d.Back})
            {
                var pos=c.TranslatePoint(new(),root);
                Need(c.ActualWidth>=48 && pos.X>=-1 && pos.X+c.ActualWidth<=size.Width+1 &&
                    c.Focusable && KeyboardNavigation.GetIsTabStop(c),"device controls and focus "+c.Name);
                if(c==d.Apply || c==d.Back)Need(pos.Y>=0 && pos.Y+c.ActualHeight<=size.Height+1,"fixed actions");
                else Need(!string.IsNullOrEmpty(AutomationProperties.GetAutomationId(c)),"UIA "+c.Name);
            }
            if(shortForm)Need(d.Viewport.ScrollableHeight>0 && (!end || d.Viewport.VerticalOffset>0),"short scrolling");
            await CenterSnap(d,Path.Combine(run,name));
        }

        Need(scans==0 && !d.Apply.IsEnabled && d.ReadVolumes.IsEnabled && !d.Volumes.IsEnabled,"no automatic device access");
        await Render("start");
        Click(d.ReadVolumes);
        Need(scans==1 && d.Volumes.Items.Count==2 && d.Volumes.SelectedIndex==-1,"no implicit first volume");
        d.Volumes.SelectedIndex=0;
        d.IndexFile.Text=index;
        Need(!d.Apply.IsEnabled && captures==0,"no capture without acknowledgement");
        d.Acknowledge.IsChecked=true;
        Need(d.Apply.IsEnabled && d.Instructions.Text.Contains("两遍"),"full scan explained");
        await Render("index");
        Click(d.Apply);
        Need(captures==1 && history.Count==1 && history.Single().Sha256==digest && !d.Apply.IsEnabled &&
            d.Outcome.Visibility==Visibility.Visible && d.Receipt.Text==digest,"verified index only");
        await Render("indexed",end:true);
        Click(d.Use);
        Need(d.ActionMode.SelectedIndex==1 && d.IndexDigest.Text==digest && d.IndexFile.Text==index &&
            d.LogFile.Text=="" && !d.Apply.IsEnabled && d.Acknowledge.IsChecked!=true,"index to new journal");
        d.LogFile.Text=log;
        d.Acknowledge.IsChecked=true;
        Need(d.Apply.IsEnabled && !d.Apply.IsDefault,"no default attachment");
        await Render("create");
        d.ActionMode.SelectedIndex=2;
        Need(d.LogFile.Text=="" && d.LogDigest.Text=="" && !d.Apply.IsEnabled,"no create to reopen confusion");
        d.LogFile.Text=log;
        d.LogDigest.Text=digest;
        d.Acknowledge.IsChecked=true;
        Need(!d.Apply.IsEnabled,"disjoint index and workspace digests");
        d.LogDigest.Text=whole;
        Need(!d.Apply.IsEnabled && d.Acknowledge.IsChecked!=true,"edited digest revokes consent");
        d.Acknowledge.IsChecked=true;
        Need(d.Apply.IsEnabled,"complete current selection ready");
        await Render("reopen");
        d.LogFile.Text=copy;
        Need(!d.Apply.IsEnabled && d.LogDigest.Text=="" && d.Acknowledge.IsChecked!=true,"changed log clears digest");
        d.LogFile.Text=log;
        d.ActionMode.SelectedIndex=3;
        Need(d.LogFile.Text==log && d.LogDigest.Text=="" && d.Apply.IsEnabled,"no receipt needed for review");
        Click(d.Apply);
        Need(previews==1 && publications==0 && d.Receipt.Text==whole && !d.Apply.IsEnabled &&
            d.Use.Visibility==Visibility.Collapsed && d.Summary.Text.Contains($"{4096:N0} 字节未保存") &&
            d.Summary.Text.Contains("最新版本") && d.Summary.Text.Contains("第 40 次保存"),"preview only, explicit loss");
        d.Destination.Text=log.ToUpperInvariant();
        Need(!d.Apply.IsEnabled && d.Outcome.Visibility==Visibility.Collapsed,"cannot overwrite original");
        d.Destination.Text=copy;
        Click(d.Apply);
        Need(previews==2 && !d.Apply.IsEnabled && d.Acknowledge.IsChecked!=true,"separate recovery consent");
        await Render("preview",end:true);
        d.Acknowledge.IsChecked=true;
        d.Destination.Text=copy+".apfswork";
        Need(d.Acknowledge.IsChecked!=true && d.Outcome.Visibility==Visibility.Collapsed &&
            (string)d.Apply.Content=="只读预览","preview revoked on edit");
        d.Destination.Text=copy;
        Click(d.Apply);
        d.Acknowledge.IsChecked=true;
        failCopy=true;
        Click(d.Apply);
        Need(publications==1 && history.Count==1 && d.Receipt.Text=="" && d.Acknowledge.IsChecked!=true &&
            d.Message.Text.Contains("不要使用") && d.Outcome.Visibility==Visibility.Collapsed,
            "late shutdown error leaves no usable digest");
        failCopy=false;
        Click(d.Apply);
        d.Acknowledge.IsChecked=true;
        Click(d.Apply);
        Need(publications==2 && previews==4 && history.Count==2 && history.Last().Sha256==prefix &&
            d.Receipt.Text==prefix && !d.Apply.IsEnabled,"copied digest only after confirmation");
        await Render("published",end:true);
        Click(d.Use);
        Need(d.LogFile.Text==copy && d.LogDigest.Text==prefix && d.IndexDigest.Text==digest &&
            !d.Apply.IsEnabled && d.Acknowledge.IsChecked!=true && d.Request==null,
            "copy selected but not mounted");
        d.LogFile.Text=Path.Combine(Root,"scratch",new string('片',110),new string('段',99)+".apfswork");
        await Render("compact",true,true);
        d.ApplyContrast(true);
        await Render("contrast",true);
        d.ApplyContrast(false);
        d.Volumes.SelectedIndex=1;
        Need(d.IndexDigest.Text=="" && d.LogFile.Text=="" && d.Destination.Text=="" &&
            !d.Apply.IsEnabled && !d.VolumeDetails.Text.Contains('\u202e'),"no state across volumes");
        failRead=true;
        Click(d.ReadVolumes);
        Need(d.Volumes.Items.Count==0 && !d.Apply.IsEnabled && d.Message.Text.Contains("请勿拔线"),
            "failed reread clears choices and warning survives");
        d.Close();

        var idle=new TaskCompletionSource<IReadOnlyList<DeviceVolume>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken waiting=default;
        var stop=new DeviceWorkspaceDialog(device,'T',null,history.Add,api with
            {Volumes=(token,p)=>{waiting=token;return idle.Task;}});
        Click(stop.ReadVolumes);
        Need(!stop.Fields.IsEnabled && stop.Running && !stop.Apply.IsEnabled && !waiting.IsCancellationRequested,
            "one device request at a time");
        Click(stop.Back);
        Need(waiting.IsCancellationRequested && stop.Running && !stop.Back.IsEnabled,"pending cancellation still waits");
        idle.SetException(new IOException("无法确认助手退出，请勿拔线。"));
        await Until(()=>!stop.Running,"wait for close evidence");
        Need(stop.Message.Text.Contains("请勿拔线") && stop.Fields.IsEnabled && stop.Request==null,
            "cancellation does not mask an uncertain exit");
        stop.Close();

        var modal=new DeviceWorkspaceDialog(device,'T',selected,history.Add,api)
        {
            ShowActivated=false,ShowInTaskbar=false,Opacity=0,
            WindowStartupLocation=WindowStartupLocation.Manual,Left=-32000,Top=-32000
        };
        async Task Accept()
        {
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                modal.ActionMode.SelectedIndex=2;
                modal.IndexFile.Text=index;
                modal.IndexDigest.Text=digest;
                modal.LogFile.Text=copy;
                modal.LogDigest.Text=prefix;
                modal.Acknowledge.IsChecked=true;
                Click(modal.Apply);
            }
            finally{if(modal.IsVisible)modal.Close();}
        }
        Task? exercise=null;
        modal.Loaded+=(_,_)=>exercise=Accept();
        bool? accepted=modal.ShowDialog();
        await (exercise??throw new InvalidOperationException("No modal"));
        Need(accepted==true && modal.Request is {Letter:'T',CreateWorkspace:false,CheckSpace:true} r &&
            r.Volume==selected.VolumeId && r.Checkpoint==selected.Checkpoint && r.ExpectedContainer==selected.ContainerId &&
            r.ExpectedVolumeXid==selected.VolumeXid && r.Workspace==copy && r.ExpectedWorkspace==prefix &&
            r.PartitionIndex==index && r.ExpectedIndex==digest && scans==2 && publications==2,
            "confirmed modal returns the exact selection without launching a host");

        var end=new DriveStatus
        {
            SessionId=Guid.NewGuid(),Letter='T',HostPid=101,StartedUtc=DateTimeOffset.UtcNow,
            SourceName=device.ToString(),SourceKind="device",VolumeName=selected.Name,VolumeId=selected.VolumeId,
            ContainerId=selected.ContainerId,VolumeSerialNumber=1024,Partition=1,Checkpoint=selected.Checkpoint,
            VolumeXid=selected.VolumeXid,Capacity=device.Size,WorkspaceName=Path.GetFileName(log),
            WorkspaceBytes=323584+8192,WorkspaceFreeBytes=1024L*1024*1024,WorkspaceGeneration=40,ReadOnly=false,
            DeviceWorkspace=new(device.PartitionId,device.PartitionNumber,device.Size,digest,whole,prefix,whole),
            WorkspaceSha256=whole
        };
        var active=end with{WorkspaceSha256=null};
        var card=new DriveCard(active);
        Need(card.Mode.Contains("原盘只读") && card.Technical.Contains("GPT 分区 4") &&
            card.Technical.Contains(digest) && !card.Technical.Contains("原始镜像"),"real GPT ordinal and source type");
        var choice=DriveCenter.Physical(device);
        Need(!DriveCenter.CanUseDevice(choice),"unidentified device has no workspace button");
        // Set a made-up local identity on the synthetic model solely to render
        // the eligible choice. Never invoke DeviceClick or a discovery API.
        var identifiable=device with{Model="Synthetic archive (UI fixture)"};
        typeof(Target).GetProperty("HardwareToken",
            System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(identifiable,new string('E',64));
        choice=DriveCenter.Physical(identifiable);
        Need(DriveCenter.CanUseDevice(choice) && !DriveCenter.CanUseDevice(choice with{Review=true}) &&
            !DriveCenter.CanUseDevice(choice with{Request=choice.Request with{Snapshot=14}}) &&
            !DriveCenter.CanUseDevice(choice with{Request=choice.Request with{Volume=selected.VolumeId}}),
            "current and unambiguous device choice only");
        Need(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true) &&
            Root==Path.Combine(Environment.CurrentDirectory,"artifacts"),"credential in isolated test scratch");
        string pairPath=Path.Combine(Root,"scratch",run+".apfsdevice");
        string differentPath=Path.Combine(Root,"scratch",run+"-old.apfsdevice");
        string? pairedText=null;
        var manager=new DriveCenter(choice,list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>([active]),letters:()=>['U'])
        {
            ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-32000,Top=-32000,Width=875,Height=715
        };
        try
        {
            manager.Show();
            await Until(()=>manager.Actions.IsEnabled && manager.Cards.Items.Count==1,"synthetic inventory");
            Need(manager.SetupDevice.IsVisible && manager.SetupDevice.IsEnabled &&
                manager.LocalChanges.Visibility==Visibility.Collapsed,"eligible source uses separate action");
            await CenterSnap(manager,Path.Combine(run,"eligible"));
            manager.Sources.SelectedIndex=1;
            Need(!manager.SetupDevice.IsVisible && manager.LocalChanges.Visibility==Visibility.Visible,
                "switching back to image removes device action");
            manager.Sources.SelectedIndex=0;
            foreach(var row in history)manager.RememberDevice(row);
            Need(manager.HistoryRows.Items.Count==2 && manager.SavedDigest.Text==prefix,"latest digest selection");
            bool refused=false;
            try{manager.RecordDeviceEnd(active);}
            catch(IOException){refused=true;}
            Need(refused && manager.HistoryRows.Items.Count==2,"never treat a live header hash as final");
            Need(manager.RecordDeviceEnd(end)==whole,"accepted final digest");
            await manager.Reload();
            manager.HistoryPanel.IsExpanded=true;
            Need(manager.HistoryRows.Items.Count==3 && manager.SavedDigest.Text==whole,"receipts survive refresh");
            pairedText=manager.SelectedCode;
            Need(pairedText?.Length==DeviceWorkspaceReceipt.Length && manager.SavedHistory.Visibility==Visibility.Visible &&
                manager.SavedKey.Text==pairedText && manager.CopyKey.Content.ToString()=="复制设备回执" &&
                manager.ExportReceipt.Visibility==Visibility.Collapsed && manager.SelectedReceipt==null &&
                DeviceWorkspaceReceipt.Parse(pairedText).Matches(identifiable,selected),
                "device receipt never exposed as an image key or file");
            await CenterSnap(manager,Path.Combine(run,"paired-end"));
            Need(manager.ExportDevice.IsVisible && manager.SelectedDeviceReceipt!=null && manager.ExportDevice.Focusable,
                "separate file action for the selected device receipt");
            var selectedPair=manager.SelectedDeviceReceipt!;
            manager.ShowHome(true);
            manager.UpdateLayout();
            Need(manager.HomeSaved.IsVisible && manager.HomeExport.IsVisible &&
                manager.HomeExport.Content as string=="保存设备凭证" && !manager.SavedKey.IsVisible,
                "home offers a device file without requiring clipboard text");
            await manager.ExportDeviceReceipt(selectedPair,pairPath);
            Need(DeviceWorkspaceReceipt.Load(pairPath).Encode()==pairedText &&
                manager.HomeSavedHint.Text.Contains("已另存"),"checked device file");
            DeviceWorkspaceReceipt.Capture(end with{VolumeXid=311}).SaveNew(differentPath);
            await CenterSnap(manager,Path.Combine(run,"paired-file"));
            manager.ShowHome(false);
            manager.HistoryPanel.IsExpanded=true;
            manager.SavedDigest.Text=digest;
            Need(manager.SelectedCode==null && manager.SelectedDeviceReceipt==null,"displayed digest must match selected pair");
            manager.HistoryRows.SelectedIndex=2;
            Need(manager.SavedKey.Text=="" && manager.SavedHistory.Visibility==Visibility.Collapsed &&
                manager.SelectedCode==null && !manager.ExportDevice.IsVisible && manager.SelectedDeviceReceipt==null,
                "no device text for a loose index");
            Need(manager.SavedDigest.Text==digest && manager.ReceiptOwner.Text.Contains(selected.VolumeId.ToString("D")),
                "original index digest remains accessible");
            await CenterSnap(manager,Path.Combine(run,"receipts"));
        }
        finally{manager.Close();}
        var next=new DeviceWorkspaceDialog(identifiable with{DiskNumber=9},'V',selected,history.Add,api)
        {
            ShowActivated=false,ShowInTaskbar=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-32000,Top=-32000,Width=668,Height=720
        };
        async Task ReopenPair()
        {
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                next.ActionMode.SelectedIndex=2;
                next.IndexFile.Text=index;
                next.IndexDigest.Text=digest;
                next.LogFile.Text=copy;
                next.LogDigest.Text=prefix;
                next.Acknowledge.IsChecked=true;
                Need(next.Apply.IsEnabled && next.UsePair.IsVisible,"old path still available");
                next.UsePair.IsChecked=true;
                Need(!next.Apply.IsEnabled && !next.IndexDigest.IsVisible && !next.LogDigest.IsVisible &&
                    next.IndexDigest.Text=="" && next.LogDigest.Text=="" && next.Acknowledge.IsChecked!=true &&
                    !next.DeviceCode.IsUndoEnabled,"no mixed or undoable receipt state");
                await next.LoadDeviceReceipt(pairPath);
                Need(next.CodeLoaded.IsVisible && !next.DeviceCode.IsVisible && next.DeviceCode.Text==pairedText &&
                    next.PickCode.Focusable && !next.Apply.IsEnabled && next.Acknowledge.IsChecked!=true,
                    "file loaded without inherited permission");
                next.Acknowledge.IsChecked=true;
                Need(next.Apply.IsEnabled,"explicit consent on matching file");
                await next.LoadDeviceReceipt(differentPath);
                Need(!next.Apply.IsEnabled && next.DeviceCode.Text=="" && !next.CodeLoaded.IsVisible &&
                    next.Acknowledge.IsChecked!=true && next.Message.Text.Contains("不符"),"different file clears old pins");
                await next.LoadDeviceReceipt(pairPath);
                Click(next.PasteCode);
                Need(next.DeviceCode.IsVisible && next.DeviceCode.Text=="" && !next.Apply.IsEnabled,
                    "switch to clipboard clears file selection");
                next.DeviceCode.Text=pairedText!;
                Need(!next.Apply.IsEnabled && next.Request==null && next.Message.Text.Contains("所选卷版本一致"),
                    "paired receipt alone never authorizes mount");
                next.Acknowledge.IsChecked=true;
                Need(next.Apply.IsEnabled,"independently selected files pair with prior verified pins");
                next.DeviceCode.Text=pairedText![..^1];
                Need(!next.Apply.IsEnabled && next.Acknowledge.IsChecked!=true,"no truncated receipt or stale consent");
                next.DeviceCode.Text=DeviceWorkspaceReceipt.Capture(end with{VolumeXid=311}).Encode();
                next.Acknowledge.IsChecked=true;
                Need(!next.Apply.IsEnabled && next.Message.Text.Contains("不符"),"old volume version rejected");
                next.DeviceCode.Text=pairedText;
                next.Acknowledge.IsChecked=true;
                next.LogFile.Text=log;
                Need(!next.Apply.IsEnabled && next.DeviceCode.Text=="" && next.Acknowledge.IsChecked!=true,
                    "log selection revokes both pins");
                next.DeviceCode.Text=pairedText;
                next.Acknowledge.IsChecked=true;
                next.IndexFile.Clear();
                Need(!next.Apply.IsEnabled && next.DeviceCode.Text=="" && !next.DeviceCode.IsEnabled &&
                    next.Acknowledge.IsChecked!=true,"index selection revokes both pins");
                next.IndexFile.Text=index;
                next.DeviceCode.Text=pairedText;
                next.Acknowledge.IsChecked=true;
                next.ActionMode.SelectedIndex=3;
                Need(!next.Apply.IsEnabled && next.UsePair.IsChecked!=true && next.DeviceCode.Text=="" &&
                    next.IndexDigest.Text=="" && next.LogDigest.Text=="","no reuse in recovery");
                next.ActionMode.SelectedIndex=2;
                next.UsePair.IsChecked=true;
                next.DeviceCode.Text=pairedText;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Need(next.DeviceCode.IsVisible && next.DeviceCode.IsEnabled && !next.Apply.IsEnabled &&
                    next.Viewport.ScrollableWidth==0 && AutomationProperties.GetAutomationId(next.DeviceCode)=="DeviceReceiptText",
                    "paired code keyboard access");
                next.Viewport.ScrollToEnd();
                await CenterSnap(next,Path.Combine(run,"paired-reopen"));
                next.Width=510;next.Height=452;
                next.ApplyContrast(true);
                next.Viewport.ScrollToEnd();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Need(next.Viewport.ScrollableWidth==0 && next.Viewport.ScrollableHeight>0 &&
                    next.DeviceCode.ActualWidth>160,"short contrast pair fits");
                await CenterSnap(next,Path.Combine(run,"paired-short"));
                await next.LoadDeviceReceipt(pairPath);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Need(next.CodeLoaded.IsVisible && next.Viewport.ScrollableWidth==0 &&
                    next.DeviceCode.Text==pairedText && !next.Apply.IsEnabled,"selected file on the compact page");
                next.Viewport.ScrollToEnd();
                await CenterSnap(next,Path.Combine(run,"paired-short-file"));
                next.Acknowledge.IsChecked=true;
                Click(next.Apply);
            }
            finally{if(next.IsVisible)next.Close();}
        }
        Task? reopen=null;
        next.Loaded+=(_,_)=>reopen=ReopenPair();
        bool? verified=next.ShowDialog();
        await (reopen??throw new InvalidOperationException("No device receipt dialog"));
        Need(verified==true && next.Request is {Device.DiskNumber:9,Letter:'V',CheckSpace:true,CreateWorkspace:false} reopened &&
            reopened.ExpectedContainer==selected.ContainerId && reopened.Volume==selected.VolumeId &&
            reopened.Checkpoint==selected.Checkpoint && reopened.ExpectedVolumeXid==selected.VolumeXid &&
            reopened.ExpectedIndex==digest && reopened.ExpectedWorkspace==whole && reopened.Workspace==log &&
            reopened.PartitionIndex==index && scans==2 && publications==2 && captures==1,
            "new window and disk number reuse neither paths, consent nor sessions");
        await ChooseDeviceHistory(run,identifiable,selected,api,pairPath,log,copy);
        await DeviceVersionChecks(run,new(selected,DeviceWorkspaceReceipt.Capture(end),index,log),copy);
        await RecoveryDetailsChecks(run,device,selected,api,index,log,copy,digest,result);
        await AdvancedSelectionChecks(device,selected,other,api,index,log,copy,digest,result);
        await EnglishDeviceReceipts(run,end,identifiable,selected,api,differentPath);
        await RecentDeviceWindows(run,end,identifiable,selected,api,differentPath);
        await DeviceOpeningChecks(run,end,identifiable,selected);
        await GuidedDeviceChecks(run,identifiable,selected,api,pairPath,differentPath,log,digest,whole);
        Console.WriteLine("PASS  separate device file saved, reloaded, wrong version refused and new consent required");
        Console.WriteLine("PASS  verified device receipt across windows, explicit files and consent, no clipboard or discovery");
        Console.WriteLine("PASS  synthetic device UI, pinned selection, read-only preview, cancellation, recovery and receipt retention");
    }
}
