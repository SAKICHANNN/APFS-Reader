using System.Globalization;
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
    // Detached WPF trees. Do not open a picker, drive host or device helper.
    static async Task EnglishSetup()
    {
        UiLanguage.Start(["--lang","en"],CultureInfo.CurrentUICulture);
        async Task Render(Window dialog,ScrollViewer view,Button apply,string name,
            double width,double height,bool end=false)
        {
            var root=(FrameworkElement)dialog.Content;
            var size=new Size(width,height);
            void Layout()
            {
                root.Measure(size);
                root.Arrange(new Rect(size));
                root.UpdateLayout();
            }
            Layout();
            if(end)view.ScrollToEnd();else view.ScrollToTop();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Layout();
            var at=apply.TranslatePoint(new(),root);
            Need(!dialog.IsVisible && PresentationSource.FromVisual(root)==null &&
                view.ScrollableWidth==0 && view.ViewportHeight>=60 && apply.Focusable &&
                KeyboardNavigation.GetIsTabStop(apply) && at.X>=0 && at.X+apply.ActualWidth<=width+1 &&
                at.Y>=0 && at.Y+apply.ActualHeight<=height+1,"reachable controls "+name);
            await CenterSnap(dialog,"en-"+name);
        }

        int attempts=0;
        const string label="我的文件";
        var create=new NewVolumeDialog(null,NativeVolumes.CapacityBytes,(_,_)=>attempts++,simple:true);
        try
        {
            Need(create.Apply.Content as string=="Create and open" && create.LabelInput.Text=="My files" &&
                !create.Apply.IsEnabled && create.ConsentText.Text.Contains("only copy"),"new drive safety");
            create.LabelInput.Text=label;
            await Render(create,create.Viewport,create.Apply,"new-local",596,600);
            Need(create.LabelInput.Text==label && create.Capacity.Items.Count==NativeVolumes.SizesMiB.Count,
                "preserve name and size choices");
            await Render(create,create.Viewport,create.Apply,"new-local-short",412,314,true);
            Need(create.SuggestSize.IsVisible==false && create.SuggestSize.Visibility==Visibility.Visible &&
                create.SuggestSize.Focusable && AutomationProperties.GetHelpText(create.SuggestSize).Contains("Nothing will be copied") &&
                create.SuggestSize.ActualWidth>90,"accessible sizing action");
            await create.EstimateFiles([System.IO.Path.Combine(Root,"sample","DemoTimeline.apfs")]);
            Need(create.Capacity.SelectedIndex==2 && create.Estimate.Text.Contains("one file") &&
                !create.Estimate.Text.Contains("DemoTimeline") && !create.Apply.IsEnabled,"metadata-only recommendation");
            await create.EstimateFiles(["a","b"],_=>400_000_000);
            Need(create.Capacity.SelectedIndex==8 && create.Estimate.Text.Contains("2 files") &&
                create.LabelInput.Text==label,"two files need the 16 GiB image");
            await Render(create,create.Viewport,create.Apply,"suggested",596,600);
            await create.EstimateFiles(["video"],_=>8L<<30);
            Need(create.Capacity.SelectedIndex==9 && create.Capacity.SelectedItem?.ToString()=="10.54 GB" &&
                create.SizeHint.Text.Contains("75.47 GB") && create.SizeHint.Text.Contains("Use copies") &&
                create.SizeHint.Text.Contains("without compression") && !create.Apply.IsEnabled,
                "recommend the large image with conservative free space and preview guidance");
            await Render(create,create.Viewport,create.Apply,"suggested-large",596,600);
            await create.EstimateFiles(["x"],_=>NativeVolumes.MaxFileBytes(65536)+1);
            Need(create.Capacity.SelectedItem==null && create.Estimate.Text.Contains("largest") &&
                !create.Confirm.IsEnabled && !create.Apply.IsEnabled,"no stale capacity on failure");
            await Render(create,create.Viewport,create.Apply,"too-large",412,440,true);
            create.Capacity.SelectedIndex=0;
            Need(create.Estimate.Visibility==Visibility.Collapsed && create.Capacity.SelectedItem?.ToString()=="540 KB",
                "first name reserved and no stale fit message");
            await create.EstimateFiles(new string[NativeVolumes.MaxEntries+1],_=>throw new InvalidOperationException());
            Need(create.Capacity.SelectedItem==null && create.Estimate.Text.Contains("folder"),"reject count before metadata");
            await create.EstimateFiles([Root]);
            Need(create.Estimate.Text.Contains("Could not check") && !create.Estimate.Text.Contains(Root),
                "failed measurement never uses a partial result");
        }
        finally{create.Close();}
        var advanced=new NewVolumeDialog(null,NativeVolumes.CapacityBytes,(_,_)=>attempts++);
        try
        {
            advanced.DiskMode.IsChecked=true;
            advanced.Capacity.SelectedIndex=9;
            Need(advanced.SizeHint.Text.Contains("10.54 GiB") && advanced.SizeHint.Text.Contains("75.47 GiB") &&
                advanced.SizeHint.Text.Contains("Use copies") && !advanced.SizeHint.Text.Contains("bytes") &&
                advanced.SpaceCalculation.Text.Contains("77281 MiB") && !advanced.SpaceDetails.IsExpanded &&
                advanced.SpaceDetails.Header as string=="How space is calculated","visible limits and optional math");
            await Render(advanced,advanced.Viewport,advanced.Apply,"disk-capacity",596,640);
            var consent=advanced.Confirm.TranslatePoint(new(),advanced.Viewport);
            Need(consent.Y>=0 && consent.Y+advanced.Confirm.ActualHeight<=advanced.Viewport.ViewportHeight+1,
                "the confirmation fits above the footer at the ordinary window size");
            Need(advanced.JournalCaption.ActualHeight<=advanced.OriginCaption.ActualHeight+1,
                "workspace label fits without a mid-word line break");
            advanced.SpaceDetails.IsExpanded=true;
            await Render(advanced,advanced.Viewport,advanced.Apply,"disk-capacity-detail",412,360,true);
            advanced.Capacity.SelectedIndex=0;
            Need(advanced.SizeHint.Text.Contains("540 KiB") && !advanced.SizeHint.Text.Contains("Use copies") &&
                !advanced.SpaceCalculation.Text.Contains("77281 MiB") && !advanced.Apply.IsEnabled,
                "small profile clears all wide figures without granting approval");
        }
        finally{advanced.Close();}
        var resume=new NewVolumeDialog(null,NativeVolumes.CapacityBytes,(_,_)=>attempts++,simple:true);
        try
        {
            resume.ContinueFrom("",_=>null);
            await resume.EstimateFiles(["x"],_=>throw new InvalidOperationException());
            Need(resume.SuggestSize.Visibility==Visibility.Collapsed && resume.Estimate.Visibility==Visibility.Collapsed &&
                resume.GrowingDrive.Visibility==Visibility.Collapsed && !resume.UseGrowing &&
                resume.Apply.Content as string=="Verify file" && !resume.Apply.IsEnabled &&
                resume.ChooseReceipt.Content as string=="Choose receipt","verify before a new version");
            await Render(resume,resume.Viewport,resume.Apply,"resume",471,433);
        }
        finally{resume.Close();}

        var disk=new Target(8,2,"Archive · "+label,"USB",512,4_000_000_000_000,1048576,2_000_000_000_000,
            Guid.NewGuid(),Guid.NewGuid());
        var volume=new DeviceVolume(disk.PartitionId,Guid.NewGuid(),23,Guid.NewGuid(),20,label);
        var api=new DeviceDialogOperations(61_035_264,
            (_,_)=>{attempts++;throw new InvalidOperationException();},
            (_,_,_,_)=>{attempts++;throw new InvalidOperationException();},
            (_,_,_,_)=>{attempts++;throw new InvalidOperationException();},
            (_,_,_,_)=>{attempts++;throw new InvalidOperationException();});
        foreach(bool guide in new[]{true,false})
        {
            var local=new DeviceWorkspaceDialog(disk,'T',volume,_=>attempts++,api,guided:guide);
            try
            {
                Need(local.Instructions.Text.Contains("2 TB") && local.Instructions.Text.Contains("4 TB") &&
                    local.Instructions.Text.Contains("hours") && local.Volumes.SelectedItem!.ToString()!.Contains(label) &&
                    !local.Apply.IsEnabled && local.Acknowledge.IsChecked!=true,"full read warning before consent");
                if(guide)
                {
                    Need(AutomationProperties.GetName(local.Acknowledge).Contains("long read") &&
                        local.Apply.Content as string=="Verify disk","guided device verification");
                    await Render(local,local.Viewport,local.Apply,"device",660,700);
                    await Render(local,local.Viewport,local.Apply,"device-short",464,350,true);
                    local.GuideMode.SelectedIndex=1;
                    Need(local.Apply.Content as string=="Open and edit" && !local.Apply.IsEnabled &&
                        local.Instructions.Text.Contains("receipt"),"receipt required to resume");
                    await Render(local,local.Viewport,local.Apply,"device-resume",494,430,true);
                }
                else
                {
                    Need(local.Source.Text.Contains("Disk 8 · Partition 2"),"advanced device source");
                    await Render(local,local.Viewport,local.Apply,"device-advanced",494,430);
                }
            }
            finally{local.Close();}
        }
        var blank=new ImageDialog();
        try
        {
            Need(!blank.Apply.IsEnabled && blank.SaveSpace.IsChecked==false &&
                blank.Safety.Text.Contains("No disk will be formatted"),"blank image safety");
            await Render(blank,blank.Viewport,blank.Apply,"blank",464,365);
            foreach(var item in blank.Capacity.Items)
            {
                blank.Capacity.SelectedItem=item;
                Need(blank.SizeHint.Text.Contains(item.ToString()!) && blank.SizeHint.Text.Contains("128 MiB"),
                    "capacity and required space use consistent units");
                blank.SaveSpace.IsChecked=true;
                Need(blank.SizeHint.Text.Contains(item.ToString()!) && blank.SizeHint.Text.Contains("128 MiB") &&
                    blank.SizeHint.Text.Contains("copy") && blank.SizeHint.Text.Contains("compression") &&
                    !blank.Apply.IsEnabled && AutomationProperties.GetHelpText(blank.SaveSpace)==blank.SizeHint.Text,
                    "keep the logical size and warn about materialized copies");
                blank.SaveSpace.IsChecked=false;
            }
            blank.SaveSpace.IsChecked=true;
            await Render(blank,blank.Viewport,blank.Apply,"sparse",596,558);
            await Render(blank,blank.Viewport,blank.Apply,"sparse-short",412,329);
        }
        finally{blank.Close();}
        var export=new ImageDialog(new ImageInputs(label+".apfs",label+".apfswork"));
        try
        {
            Need(!export.Apply.IsEnabled && export.HashHint.Text.Contains("workspace SHA-256") &&
                export.Journal.Text.EndsWith(label+".apfswork"),"keep original and verify the right file");
            export.SaveSpace.IsChecked=true;
            Need(export.SizeHint.Text.Contains("full image size") && !export.Apply.IsEnabled,"size from the source");
            await Render(export,export.Viewport,export.Apply,"export",464,365,true);
            await Render(export,export.Viewport,export.Apply,"sparse-export",595,655);
            export.Capacity.SelectedIndex=1;
            Need(export.Capacity.SelectedItem?.ToString()=="Smallest size that fits" &&
                export.SizeHint.Text.Contains("smallest size") && export.SizeHint.Text.Contains("64 GiB") &&
                export.SizeHint.Text.Contains("copy") && !export.Apply.IsEnabled &&
                AutomationProperties.GetHelpText(export.Capacity)==export.SizeHint.Text,"automatic sparse sizing");
            await Render(export,export.Viewport,export.Apply,"fit-sparse",595,655);
            export.SaveSpace.IsChecked=false;
            Need(export.SizeHint.Text.Contains("128 MiB") && export.SizeHint.Text.Contains("future edits") &&
                !export.SizeHint.Text.Contains("copy"),"automatic dense sizing");
            await Render(export,export.Viewport,export.Apply,"fit-dense",412,329,true);
            export.Capacity.SelectedIndex=0;
            Need(export.Capacity.SelectedItem?.ToString()=="Match original" &&
                !export.SizeHint.Text.Contains("smallest"),"leaving automatic sizing restores source size");
        }
        finally{export.Close();}
        var live=new ImageDialog(new ImageInputs("blank.apfs","changes.apfswork",Live:new DriveStatus
        {
            SessionId=Guid.NewGuid(),Letter='V',HostPid=1234,StartedUtc=DateTimeOffset.UtcNow,
            SourceKind="image",SourceName="blank.apfs",VolumeName="Studio",ContainerId=Guid.NewGuid(),
            VolumeId=Guid.NewGuid(),VolumeSerialNumber=12,VolumeXid=1,Checkpoint=1,Partition=1,ReadOnly=false
        }));
        try
        {
            Need(live.SaveSpace.Visibility==Visibility.Collapsed && !live.SaveSpace.IsEnabled,"live save keeps full preflight");
            Need(live.Capacity.Items.Count==NativeImages.SizesMiB.Count+1 &&
                live.Capacity.Items[1].ToString()=="4 MiB","live handoff always preflights a known size");
            live.SaveSpace.IsChecked=true;
            Need(live.SizeHint.Text.Contains("entire selected capacity") && !live.Apply.IsEnabled,
                "hidden setting cannot change live handoff");
        }
        finally{live.Close();}
        var localState=new DriveStatus
        {
            SessionId=Guid.NewGuid(),Letter='V',HostPid=1234,StartedUtc=DateTimeOffset.UtcNow,
            SourceKind="image",SourceName="Studio.starter.apfs",VolumeName="Studio",ContainerId=Guid.NewGuid(),
            VolumeId=Guid.NewGuid(),VolumeSerialNumber=12,VolumeXid=1,Checkpoint=1,Partition=1,ReadOnly=false,
            LocalDrive=true,Capacity=4<<20,WorkspaceName="Studio.apfswork",WorkspaceBytes=4096,
            WorkspaceFreeBytes=12L<<30,LocalCapacityBytes=LocalDrives.CapacityBytes
        };
        foreach(bool simple in new[]{true,false})
        foreach(long? total in new long?[]{null,16L<<30,32L<<30})
        {
            var card=new DriveCard(localState with{LocalCapacityBytes=total},simple);
            Need(card.ShowSave==Visibility.Visible && card.Details.Contains("12 GB") &&
                card.Details.Contains("16 GB")==(total==16L<<30) &&
                card.Details.Contains("32 GB")==(total==32L<<30) &&
                !card.Details.Contains("4 MB") && card.LocalState.Contains(localState.WorkspaceName) &&
                card.LocalState.Contains(localState.SourceName),"real editing capacity and both filenames");
        }
        var fit=new ImageDialog(new ImageInputs(localState.SourceName,localState.WorkspaceName,Live:localState));
        try
        {
            Need(fit.SaveSpace.Visibility==Visibility.Collapsed && !fit.SaveSpace.IsEnabled &&
                fit.Capacity.Items.Count==1 && !fit.Capacity.IsEnabled &&
                fit.Capacity.SelectedItem?.ToString()=="Smallest size that fits" &&
                fit.SizeHint.Text.Contains("copy") && fit.Safety.Text.Contains("starter") && !fit.Apply.IsEnabled,
                "local handoff fits the workspace without asking for a disk size");
            await Render(fit,fit.Viewport,fit.Apply,"local-save",596,581);
            await Render(fit,fit.Viewport,fit.Apply,"local-save-short",412,329,true);
        }
        finally{fit.Close();}
        var pending=new NewVolumeDialog(null,NativeVolumes.CapacityBytes,(_,_)=>attempts++,simple:true);
        using var release=new ManualResetEventSlim();
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads=0;
        var check=pending.EstimateFiles(["one","two"],_=>
        {
            Interlocked.Increment(ref reads);
            started.TrySetResult();
            if(!release.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException();
            return 1024;
        });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Need(!pending.Fields.IsEnabled && !pending.Apply.IsEnabled && pending.Back.IsEnabled,
                "cancel available during metadata read");
        }
        finally{pending.Close();release.Set();}
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Need(reads==1 && pending.Capacity.SelectedIndex==5 && pending.Destination=="" && pending.DialogResult!=true,
            "a closed dialog cannot start another read or accept a late result");
        Need(attempts==0,"rendering cannot trigger a drive or receipt operation");
        Console.WriteLine("PASS  English setup, long-read warnings, no implicit consent, local filenames and compact dialogs");
    }
}
