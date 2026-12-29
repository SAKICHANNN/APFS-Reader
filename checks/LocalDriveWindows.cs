using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // No picker, mount operation or device scan. Only the checks are real files.
    static async Task LocalDriveWindows()
    {
        var folder=Directory.CreateDirectory(Path.Combine("artifacts","scratch","local-ui-"+Guid.NewGuid().ToString("N")));
        string Work(string name)=>Path.Combine(folder.FullName,name+".apfswork");
        string workspace=Work("Studio"),changed=Work("雪山 2");
        string check=Path.Combine(folder.FullName,"My saved check.apfscheck");
        string digest=new('B',64);
        var end=new DriveStatus
        {
            SessionId=Guid.NewGuid(),HostPid=158,StartedUtc=DateTimeOffset.UtcNow,Letter='U',
            SourceKind="image",SourceName="Studio.starter.apfs",ContainerId=Guid.NewGuid(),VolumeId=Guid.NewGuid(),
            VolumeName="Studio",VolumeSerialNumber=21,VolumeXid=1,Partition=1,Checkpoint=1,
            ReadOnly=false,WorkspaceName="Studio.apfswork",WorkspaceGeneration=1,LocalDrive=true,
            WorkspaceBytes=12288,WorkspaceFreeBytes=3L<<30,Capacity=4<<20,WorkspaceSha256=digest
        };
        var receipt=ImageWorkspaceReceipt.Capture(end);
        receipt.SaveNew(check);

        async Task Render(LocalDriveDialog dialog,string name,double width=558,double height=590,bool end=false)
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
            if(end)dialog.Viewport.ScrollToEnd();else dialog.Viewport.ScrollToTop();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Layout();
            Need(!dialog.IsVisible && PresentationSource.FromVisual(root)==null &&
                dialog.Viewport.ScrollableWidth==0 && dialog.Viewport.ViewportHeight>=50,
                "bounded local drive view "+name);
            foreach(var button in new[]{dialog.Apply,dialog.Back})
            {
                var at=button.TranslatePoint(new(),root);
                Need(button.Focusable && KeyboardNavigation.GetIsTabStop(button) && at.X>=0 && at.Y>=0 &&
                    at.X+button.ActualWidth<=width+1 && at.Y+button.ActualHeight<=height+1,
                    "visible footer "+name);
            }
            await CenterSnap(dialog,"local-"+name);
        }

        foreach(var lang in new[]{"en","zh"})
        {
            UiLanguage.Start(["--lang",lang],CultureInfo.CurrentUICulture);
            await LocalItemCards(lang,end with{WorkspaceSha256=null});
            int paths=0;
            var good=new LocalDriveSpace(10L<<30,9L<<30);
            var low=new LocalDriveSpace(65L<<20,0);
            LocalDriveSpace space=good;
            var create=new LocalDriveDialog(false,_=>null,preview:path=>
            {
                Interlocked.Increment(ref paths);
                if(path==changed)throw new IOException();
                return space;
            });
            try
            {
                Need(!create.Apply.IsEnabled && create.Confirm.IsChecked==false &&
                    create.CheckField.Visibility==Visibility.Collapsed &&
                    AutomationProperties.GetName(create.FullPath)==create.Destination.Text,"no implicit permission");
                create.LabelInput.Text="Studio";
                create.FullPath.Text=workspace;
                Need(create.StarterName.Text=="Studio.starter.apfs" && create.ChangesName.Text=="Studio.apfswork" &&
                    !create.Apply.IsEnabled && paths==0,"show only the two new names");
                Need(create.SpaceButton.IsEnabled && await create.CheckLocation() && paths==1 &&
                    create.SpaceSummary.Text==LocalDriveText.Available(good) &&
                    create.SpaceSummary.Text.Contains("9 GB") && create.SpaceSummary.Text.Contains("10 GB") &&
                    !create.Apply.IsEnabled && create.Selection()==null,"space estimate grants no permission");
                create.Confirm.IsChecked=true;
                Need(create.Apply.IsEnabled && await create.CheckSelection()==new LocalDrivePlan(workspace,"Studio",null) &&
                    paths==2 && create.Plan==null,"creation repeats the space check");
                await Render(create,lang+"-new",558,680);
                space=low;
                Need(await create.CheckSelection()==null && paths==3 && create.Confirm.IsChecked==false &&
                    create.SpaceSummary.Visibility==Visibility.Collapsed && create.Status.Visibility==Visibility.Visible &&
                    create.Status.Text==LocalDriveText.Available(low) && create.Status.Text.Contains("65 MB") &&
                    create.Status.Text.Contains(DriveSpace.Format(LocalDrives.MinimumFreeBytes,true)),
                    "new shortfall revokes consent and reports host minimum");
                create.Confirm.IsChecked=true;
                Need(!create.Apply.IsEnabled && create.Selection()==null,"insufficient result blocks stale consent");
                await Render(create,lang+"-short-space",410,330);
                double warning=create.Status.TranslatePoint(new(),(FrameworkElement)create.Content).Y;
                Need(warning>0 && create.Status.ActualHeight>0 &&
                    warning+create.Status.ActualHeight<create.Apply.TranslatePoint(new(),(FrameworkElement)create.Content).Y,
                    "low space stays visible above the buttons at compact height");
                create.Confirm.IsChecked=false;
                space=good;
                Need(await create.CheckLocation() && paths==4 && !create.Apply.IsEnabled &&
                    create.SpaceSummary.Text==LocalDriveText.Available(good),"recheck after making room");
                create.LabelInput.Text="bad/name";
                Need(create.Confirm.IsChecked==false && !create.Apply.IsEnabled,"label edits reset consent");
                create.LabelInput.Text="Studio";
                create.FullPath.Text=changed;
                create.Confirm.IsChecked=true;
                Need(await create.CheckSelection()==null && paths==5 && create.Confirm.IsChecked==false &&
                    create.SpaceSummary.Visibility==Visibility.Collapsed &&
                    create.Status.Visibility==Visibility.Visible,"advisory failure cannot become a plan");
                await Render(create,lang+"-small",410,330,true);
                create.ApplyContrast(true);
                await Render(create,lang+"-contrast",478,509);
                create.ApplyContrast(false);
                create.FullPath.Text=workspace+":stream";
                create.Confirm.IsChecked=true;
                Need(create.Selection()==null && create.Pair.Visibility==Visibility.Collapsed,"invalid input cannot retain names");
            }
            finally{create.Close();}

            var pick=new LocalDriveDialog(false,_=>null,preview:_=>space);
            try
            {
                int measurements=0;
                long Size(string name)
                {
                    measurements++;
                    return name=="Video A.mp4"?3L<<30:1L<<30;
                }
                Need(pick.MeasureSection.Visibility==Visibility.Visible && pick.ResetBatch.Visibility==Visibility.Collapsed &&
                    pick.MeasureFiles.Focusable && KeyboardNavigation.GetIsTabStop(pick.MeasureFiles),"optional estimator");
                await pick.EstimateFiles(["Video A.mp4","Clip.mov"],Size);
                Need(measurements==2 && !pick.BatchNote.Text.Contains("Video A") &&
                    !pick.BatchNote.Text.Contains("Clip") && pick.BatchNote.Text.Contains("4.01 GB") &&
                    pick.BatchNote.Text.Contains("4.42 GB") && !pick.Apply.IsEnabled,"only totals, both budgets rounded up");
                pick.FullPath.Text=workspace;
                Need(pick.BatchNote.Text.Length>0 && await pick.CheckLocation(),"a location can use the same totals");
                await Render(pick,lang+"-estimate",558,690);
                pick.Confirm.IsChecked=true;
                Need(pick.Selection() is {Create:true},"confirmation still needed");
                // Location still holds an empty drive, just not this selection.
                space=new(4L<<30,3L<<30);
                Need(await pick.CheckSelection()==null && !pick.Apply.IsEnabled && !pick.Confirm.IsEnabled &&
                    pick.Confirm.IsChecked==false && pick.BatchNote.Text.Contains(lang=="en"?"Not enough":"放不下") &&
                    measurements==2,"fresh location check catches a shortfall, no files read again");
                Need(pick.Status.Visibility==Visibility.Visible &&
                    pick.Status.Text.Contains(DriveSpace.Format((166L<<20)+(256L<<20)+6*4096,true)),
                    "the footer shows the current shortfall, rounded up");
                await Render(pick,lang+"-estimate-low",410,330,true);
                var pos=pick.Status.TranslatePoint(new(),(FrameworkElement)pick.Content);
                Need(pos.Y>=0 && pick.Status.ActualHeight>0 && pos.Y+pick.Status.ActualHeight<
                    pick.Apply.TranslatePoint(new(),(FrameworkElement)pick.Content).Y,"shortfall above the footer buttons");
                pick.FullPath.Text=changed;
                space=good;
                Need(pick.Confirm.IsEnabled && !pick.Apply.IsEnabled && await pick.CheckLocation(),
                    "moving the destination requires a fresh confirmation");
                pick.Confirm.IsChecked=true;
                Need(pick.Selection()?.Workspace==changed,"new location");
                await pick.EstimateFiles(["a.JPG","A.jpg"],Size);
                Need(!pick.Confirm.IsEnabled && !pick.Apply.IsEnabled &&
                    pick.BatchNote.Text.Contains(lang=="en"?"names match":"同名"),"case collisions");
                await pick.EstimateFiles(["big"],_=>long.MaxValue);
                Need(pick.BatchNote.Text.Contains("32 GB") && !pick.Apply.IsEnabled,"oversize");
                await pick.EstimateFiles(new string[LocalDrives.MaxEntries+1],_=>throw new Exception("unexpected probe"));
                Need(pick.BatchNote.Text==SetupText.TooMany(LocalDrives.MaxEntries),"count first");
                await pick.EstimateFiles([folder.FullName]);
                Need(pick.BatchNote.Text==SetupText.SizeReadError && pick.Selection()==null,"no recursive estimate");
                await pick.EstimateFiles([check]);
                Need(pick.Confirm.IsEnabled && !pick.BatchNote.Text.Contains(Path.GetFileName(check)) &&
                    !pick.Apply.IsEnabled && pick.Confirm.IsChecked==false,"real metadata only");
                pick.Confirm.IsChecked=true;
                await pick.EstimateFiles(["missing"],_=>throw new IOException("private error"));
                Need(pick.BatchNote.Text==SetupText.SizeReadError && pick.Selection()==null &&
                    pick.ResetBatch.Visibility==Visibility.Visible,"an error does not retain a prior measurement");
                pick.ApplyContrast(true);
                await Render(pick,lang+"-estimate-contrast",478,509,true);
                pick.ApplyContrast(false);
                pick.ResetBatch.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Need(pick.BatchNote.Text=="" && pick.ResetBatch.Visibility==Visibility.Collapsed &&
                    pick.Confirm.IsEnabled && !pick.Apply.IsEnabled && pick.FullPath.Text==changed,
                    "clear leaves a blank drive choice and no consent");
            }
            finally{pick.Close();}

            var starter=new LocalDriveDialog(true,_=>null,workspace,starter:true);
            try
            {
                Need(starter.FullPath.IsReadOnly && starter.Fixed.Content.ToString()==LocalDriveText.OnlyImage &&
                    starter.PickCheck.IsEnabled && !starter.Apply.IsEnabled && LocalDriveText.HomeFilter.Split('|').Length==6,
                    "no automatic open from the empty starter");
                await Render(starter,lang+"-starter",558,698);
                double bottom=starter.Confirm.TranslatePoint(new(),starter.Viewport).Y+starter.Confirm.ActualHeight;
                Need(bottom<=starter.Viewport.ActualHeight,"consent visible at the preferred size");
                var top=starter.Fixed.TranslatePoint(new(),starter.Viewport).Y;
                Need(starter.Fixed.Focusable && KeyboardNavigation.GetIsTabStop(starter.Fixed) &&
                    top>=0 && top+starter.Fixed.ActualHeight<=starter.Viewport.ActualHeight &&
                    starter.Fields.Children.IndexOf(starter.Fixed)<starter.Fields.Children.IndexOf(starter.CheckField),
                    "the read-only alternative is visible before check selection");
                await Render(starter,lang+"-starter-small",410,340,true);
            }
            finally{starter.Close();}

            int reads=0;
            bool missing=false,broken=false;
            var resume=new LocalDriveDialog(true,path=>path==changed?digest:null,workspace)
            {
                CheckOps=new((file,_)=>
                {
                    Interlocked.Increment(ref reads);
                    if(broken || file!=workspace)throw new InvalidDataException();
                    return missing?null:receipt;
                },(_,_,_,_)=>throw new InvalidOperationException("A dialog must never write checks."))
            };
            try
            {
                await resume.EstimateFiles(["x"],_=>throw new Exception("no estimate on a saved drive"));
                Need(resume.MeasureSection.Visibility==Visibility.Collapsed && resume.BatchNote.Text.Length==0,
                    "a saved drive does not offer an empty drive estimate");
                Need(resume.SpaceButton.Visibility==Visibility.Collapsed && !await resume.CheckLocation() &&
                    resume.SpaceSummary.Visibility==Visibility.Collapsed,"resume cannot query creation space");
                Need(resume.PickCheck.IsEnabled && !resume.Apply.IsEnabled && resume.NameField.Visibility==Visibility.Collapsed,
                    "resume expects a retained check");
                Need(reads==0 && resume.KeepHere.IsChecked==false && !resume.KeepHere.IsEnabled &&
                    resume.UseComputer.IsEnabled,"no lookup or check saving by default");
                await resume.LoadCheck(null);
                resume.Confirm.IsChecked=true;
                resume.KeepHere.IsChecked=true;
                Need(reads==1 && resume.CheckHint.Text==LocalDriveText.FromComputer &&
                    resume.KeepHere.IsEnabled && resume.CopySelection()?.Expected==digest &&
                    await resume.CheckSelection()==new LocalDrivePlan(workspace,null,digest,true),
                    "an explicitly selected PC check applies to preview, copy and writable resume");
                await Render(resume,lang+"-computer",560,735);
                missing=true;
                await resume.LoadCheck(null);
                Need(!resume.ViewOnly.IsEnabled && !resume.CopyImage.IsEnabled && !resume.Apply.IsEnabled &&
                    resume.KeepHere.IsChecked==false && resume.Status.Text==LocalDriveText.MissingHere,
                    "a missing PC check does not downgrade to unchecked inspection");
                missing=false;
                broken=true;
                await resume.LoadCheck(null);
                Need(resume.Status.Text==LocalDriveText.ComputerProblem && resume.CopySelection()==null,
                    "an inconsistent store cannot open the drive");
                broken=false;
                await resume.LoadCheck(check);
                resume.Confirm.IsChecked=true;
                Need(await resume.CheckSelection()==new LocalDrivePlan(workspace,null,digest) &&
                    resume.CheckHint.Text.Contains(Path.GetFileName(check)),"typed check retained for this path");
                await Render(resume,lang+"-resume");
                await resume.LoadCheck(Path.Combine(folder.FullName,"missing.apfscheck"));
                resume.Confirm.IsChecked=true;
                Need(resume.Selection()==null,"a failed replacement never reuses the previous check");
                resume.FullPath.Text=changed;
                Need(resume.Confirm.IsChecked==false && !resume.PickCheck.IsEnabled,"remembered path binds the check");
                resume.Confirm.IsChecked=true;
                Need(resume.Selection()==new LocalDrivePlan(changed,null,digest),"remembered selection");
                await Render(resume,lang+"-known",410,340,true);
                resume.FullPath.Text=workspace;
                var recall=resume.LoadCheck(null);
                resume.FullPath.Text=Work("Other");
                await recall;
                Need(resume.KeepHere.IsChecked==false && !resume.KeepHere.IsEnabled && resume.CheckHint.Text!=LocalDriveText.FromComputer,
                    "a delayed PC read cannot cross paths");
                resume.FullPath.Text=workspace;
                var pending=resume.LoadCheck(check);
                resume.FullPath.Text=Work("Other");
                await pending;
                resume.Confirm.IsChecked=true;
                Need(resume.Selection()==null && resume.PickCheck.IsEnabled,"ignore a late check for another path");
            }
            finally{resume.Close();}
        }

        using var moved=new ManualResetEventSlim();
        var running=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale=new LocalDriveDialog(false,_=>null,preview:_=>
        {
            running.TrySetResult();
            moved.Wait();
            return new(20L<<30,18L<<30);
        });
        stale.FullPath.Text=workspace;
        var estimate=stale.CheckLocation();
        try
        {
            await running.Task.WaitAsync(TimeSpan.FromSeconds(10));
            stale.FullPath.Text=changed;
            moved.Set();
            Need(!await estimate && stale.SpaceSummary.Visibility==Visibility.Collapsed &&
                stale.SpaceButton.IsEnabled && !stale.Apply.IsEnabled,"late estimate stays on its original path");
        }
        finally{moved.Set();stale.Close();}

        foreach(bool close in new[]{true,false})
        {
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var proceed=new ManualResetEventSlim();
            var measuring=new LocalDriveDialog(false,_=>null,preview:_=>throw new Exception("no space query expected"));
            measuring.FullPath.Text=workspace;
            measuring.Confirm.IsChecked=true;
            int read=0;
            var work=measuring.EstimateFiles(["first","next"],_=>
            {
                read++;
                entered.TrySetResult();
                if(!proceed.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException();
                return 1;
            });
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Need(!measuring.Fields.IsEnabled && !measuring.Apply.IsEnabled && measuring.Back.IsEnabled &&
                    measuring.Confirm.IsChecked==false,"slow file metadata has no pending consent");
                if(close)measuring.Close();
                else measuring.FullPath.Text=changed;
            }
            finally{proceed.Set();}
            await work;
            Need(measuring.BatchNote.Text=="" && measuring.Plan==null && measuring.Selection()==null &&
                read==(close?1:2),"discard late estimates");
            if(!close)measuring.Close();
        }

        using var release=new ManualResetEventSlim();
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow=new LocalDriveDialog(false,_=>null,preview:_=>{started.TrySetResult();release.Wait();return new(10L<<30,9L<<30);});
        slow.FullPath.Text=workspace;
        slow.Confirm.IsChecked=true;
        var validation=slow.CheckSelection();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Need(!slow.Fields.IsEnabled && slow.Back.IsEnabled && !slow.Apply.IsEnabled,"pending preflight can close");
            slow.Close();
        }
        finally{release.Set();}
        Need(await validation==null && slow.Plan==null && !slow.FixedImage &&
            folder.GetFiles().Select(f=>f.FullName).SequenceEqual(new[]{check}),"a closed dialog cannot start a drive");
        foreach(var language in new[]{"en","zh"})
        {
            UiLanguage.Start(["--lang",language],CultureInfo.CurrentUICulture);
            await LocalDriveHome(workspace,end);
        }
        await ComputerCheckWindow(workspace,end);
        await WorkspaceCloseChecks(folder.FullName,end);
        await LocalDriveCopyDialogs(folder.FullName,check);
        Console.WriteLine("PASS  local drive creation, bilingual layouts, saved checks, stale selection and cancellation");
    }
}
