using System.IO;
using System.Windows;
using Apfs.Desktop;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task LocalItemCards(string language,DriveStatus active)
    {
        int limit=LocalDrives.MaxEntries;
        var atLimit=active with{LocalItemCount=limit,LocalCapacityBytes=LocalDrives.CapacityBytes};
        var window=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>([atLimit]),letters:()=>[])
        {
            ShowActivated=false,ShowInTaskbar=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Width=760,Height=650,Left=-32000,Top=-32000
        };
        try
        {
            window.ShowHome(true);
            window.Show();
            await Until(()=>window.Actions.IsEnabled && window.Cards.Items.Count==1,"local drive inventory");
            DriveCreationSwitches(window,language);
            var full=(DriveCard)window.Cards.Items[0];
            var earlier=new DriveCard(atLimit with{LocalCapacityBytes=16L<<30},true);
            string free=DriveSpace.Format(active.WorkspaceFreeBytes!.Value);
            Need(full.Details.Contains(DriveText.FreeOf(free,DriveSpace.Format(32L<<30))) &&
                earlier.Details.Contains(DriveText.FreeOf(free,DriveSpace.Format(16L<<30))) &&
                !earlier.Details.Contains(DriveSpace.Format(32L<<30)),
                "the local drive card uses the running worker's capacity");
            Need(full.Details.Contains(DriveText.ItemCount(limit,limit)) && full.DetailWrap==TextWrapping.Wrap &&
                full.Warning==DriveText.ItemLimit && full.ShowWarning==Visibility.Visible &&
                full.Warning.Contains(language=="en"?"limit":"上限") && DriveCard.ReviewHint(atLimit)=="" &&
                full.ShowSave==Visibility.Visible,"item limit is distinct from a failed read or a blocked export");
            var current=new DriveCard(active with{LocalItemCount=limit-1},true);
            Need(current.Warning=="" && current.Details.Contains(DriveText.ItemCount(limit-1,limit)) &&
                current.ShowSave==Visibility.Visible,"last item is still available");
            var unknown=new DriveCard(active with{LocalCapacityBytes=null},true);
            Need(unknown.Details==DriveText.FreeSpace(free),"no guessed total when an older host omits it");
            Need(unknown.DetailWrap==TextWrapping.NoWrap && !unknown.Details.Contains(limit.ToString("N0")) &&
                unknown.Warning=="","legacy drive has no invented count");
            var blocked=new DriveCard(atLimit with{Errors=1,Warning="Volume warning"});
            Need(blocked.Warning.Contains(DriveText.ItemLimit) && blocked.Warning.Contains(DriveText.OperationsFailed) &&
                blocked.Warning.Contains("Volume warning"),"limit preserves existing warnings");
            window.Cards.BringIntoView();
            await CenterSnap(window,"local-"+language+"-items");
        }
        finally{window.Close();}
    }

    static async Task LocalDriveHome(string path,DriveStatus end)
    {
        var active=end with{WorkspaceGeneration=0,WorkspaceBytes=4096,WorkspaceSha256=null};
        string header=new('A',64),final=end.WorkspaceSha256!;
        string requested=path;
        int creates=0,connects=0,scans=0,confirms=0,views=0;
        bool failedView=false,swapMode=false;
        var opened=new List<string>();
        var readOnly=new List<DriveRequest>();
        var inventory=new List<DriveStatus>();
        bool stale=false,wrongVolume=false,fail=false;
        char[] free=[];
        IProgress<string>? connectProgress=null,previewProgress=null;
        var resumed=new TaskCompletionSource<DriveStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejected=new TaskCompletionSource<DriveStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>(inventory.ToArray()),letters:()=>free)
        {
            HomeOps=new(_=>{scans++;throw new InvalidOperationException();},
                (request,_,_,_)=>{readOnly.Add(request);throw new OperationCanceledException();},
                (current,_)=>{confirms++;return Task.FromResult(stale?current with{VolumeSerialNumber=999}:current);},
                opened.Add),
            LocalOps=new((file,label,_)=>
            {
                creates++;
                var image=new ImageResult(LocalDrives.StarterPath(file),label,4<<20,new string('C',64),
                    end.ContainerId,end.VolumeId,0,0,0,0,null,null,null);
                return Task.FromResult(new CreatedLocalDrive(image,file,header));
            },(request,expected,_,updates)=>
            {
                connectProgress=updates;
                connects++;
                if(fail)throw new IOException("Simulated startup failure");
                if(!request.LocalDrive || request.Images.Single()!=LocalDrives.StarterPath(requested) ||
                    request.Workspace!=requested || request.Letter!='U' || request.CreateWorkspace ||
                    expected!=(active.WorkspaceGeneration==0?header:final))throw new InvalidDataException();
                var drive=wrongVolume?active with{VolumeId=Guid.NewGuid()}:active;
                inventory.Add(drive);
                return connects==3?resumed.Task:Task.FromResult(drive);
            },(file,expected,step,letter,_,updates)=>
            {
                previewProgress=updates;
                views++;
                if(failedView)return rejected.Task;
                if(letter!='U' || expected!=null && expected!=final)throw new InvalidDataException();
                bool verified=(expected!=null)!=swapMode;
                var view=end with{SessionId=Guid.NewGuid(),Letter=letter,ReadOnly=true,LocalDrive=false,
                    WorkspaceBytes=0,WorkspaceGeneration=0,WorkspaceName=null,WorkspaceSha256=null,WorkspaceFreeBytes=null,
                    SourceName=Path.GetFileName(file),SourceKind=verified?"local-preview-checked":"local-preview-inspect",
                    Capacity=16<<20,Warning=verified?"":LocalDriveText.PreviewRisk};
                if(step is long prior && verified)view=view with{LocalPreviewGeneration=prior,
                    SourceKind="local-preview-earlier",Warning=HistoryText.Version(prior)};
                inventory.Add(view);
                return Task.FromResult(view);
            }),
            ShowActivated=false,ShowInTaskbar=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-32000,Top=-32000
        };
        window.ShowHome(true);
        try
        {
            window.Show();
            await Until(()=>window.Actions.IsEnabled && window.HomeEdit.IsVisible,"local home readiness");
            await window.StartLocal(new(path,"Studio",null));
            Need(creates==0 && connects==0 && opened.Count==0,"no files without an available letter");
            free=['U','V'];
            fail=true;
            await window.StartLocal(new(path,"Studio",null));
            Need(creates==1 && connects==1 && window.LocalCheck(path)==header && opened.Count==0,
                "recover a new pair when the drive letter was lost");
            var retry=window.LocalDialog(true);
            try{Need(retry.FullPath.Text==path && !retry.PickCheck.IsEnabled,"retry the known pair");}
            finally{retry.Close();}
            string starter=LocalDrives.StarterPath(path);
            Need(DriveCenter.MatchingWorkspace(starter)==path &&
                DriveCenter.MatchingWorkspace(starter.ToUpperInvariant())==Path.ChangeExtension(path.ToUpperInvariant(),".apfswork") &&
                DriveCenter.MatchingWorkspace(starter+".bak")==null &&
                DriveCenter.MatchingWorkspace(starter+":ads.starter.apfs")==null &&
                DriveCenter.MatchingWorkspace("Studio.starter.apfs")==null &&
                DriveCenter.MatchingWorkspace(Path.Combine(Path.GetDirectoryName(path)!,"Studio.apfs"))==null,
                "only a complete and safe companion name offers a workspace");
            bool? Pick(LocalDriveDialog dialog,int action)
            {
                dialog.ShowInTaskbar=dialog.ShowActivated=false;
                dialog.Opacity=0;
                dialog.WindowStartupLocation=WindowStartupLocation.Manual;
                dialog.Left=dialog.Top=-32000;
                bool clicked=false;
                Exception? failure=null;
                dialog.Loaded+=(_,_)=>dialog.Dispatcher.InvokeAsync(()=>
                {
                    try
                    {
                        Need(dialog.FullPath.Text==path && dialog.FullPath.IsReadOnly &&
                            !dialog.Pick.IsVisible && dialog.Fixed.IsVisible==(action is not (3 or 4)) &&
                            !dialog.Confirm.IsChecked!.Value && !dialog.Apply.IsEnabled,"explicit entry from picker");
                        if(action==0){dialog.Close();return;}
                        if(action==1){Click(dialog.Fixed);return;}
                        if(action==6)
                        {
                            Need(dialog.EarlierVersions.IsEnabled,"saved check enables history");
                            Click(dialog.EarlierVersions);
                            Need(dialog.HistorySource?.Expected==final && dialog.ViewSource==null && dialog.Plan==null &&
                                dialog.CopySource==null && !dialog.FixedImage,"only history selected");
                            return;
                        }
                        if(action is 4 or 5)
                        {
                            Need(dialog.ViewOnly.IsEnabled,"preview needs no editing consent");
                            Click(dialog.ViewOnly);
                            Need(dialog.ViewSource?.Expected==final && dialog.Plan==null && dialog.CopySource==null &&
                                !dialog.FixedImage,"preview is the only chosen action");
                            return;
                        }
                        dialog.Confirm.IsChecked=true;
                        Click(dialog.Apply);
                    }
                    catch(Exception error){failure=error;}
                    finally
                    {
                        clicked=true;
                        if(dialog.IsVisible)dialog.Close();
                    }
                });
                bool? result=dialog.ShowDialog();
                if(failure!=null)throw failure;
                Need(clicked && (action==0?result!=true:result==true),"finish the explicit choice");
                return result;
            }
            await window.OpenHomeImage(starter,d=>Pick(d,0));
            Need(readOnly.Count==0 && connects==1 && opened.Count==0,"cancel means no drive");
            await window.OpenHomeImage(starter,d=>Pick(d,1));
            Need(readOnly.Count==(MountRuntime.Version==null?0:1) && readOnly.All(r=>
                r.Images.SequenceEqual(new[]{starter}) && r.Workspace==null && !r.LocalDrive && !r.CreateWorkspace)
                && connects==1 && opened.Count==0,"explicit image choice cannot turn into an editable request");
            fail=false;
            await window.OpenHomeImage(starter,d=>Pick(d,2));
            Need(creates==1 && connects==2 && opened.SequenceEqual(new[]{active.Root}) &&
                window.Notice.Text.Contains(LocalDriveText.Finish),"retry without creating or choosing another pair");
            await window.OpenHomeImage(path,d=>Pick(d,3));
            Need(connects==2 && opened.Count==2 && confirms==2,"reuse this exact session");
            stale=true;
            await window.StartLocal(new(path,null,header));
            stale=false;
            Need(connects==2 && opened.Count==2 && confirms==3,"block a reassigned letter");
            Need(window.RememberFinal(end) && window.LocalCheck(path)==final,"advance on verified disconnect");
            window.RememberImageLog(end);
            Need(window.SelectedImageCheck?.WorkspaceSha256==final && window.HomeSaved.IsVisible &&
                window.HomeExport.IsVisible,"make the updated check available on Home");
            var resume=window.LocalDialog(true);
            try{Need(resume.FullPath.Text==path && !resume.PickCheck.IsEnabled,"use the exact checked workspace");}
            finally{resume.Close();}
            inventory.Clear();
            await window.StartLocal(new(path,null,header));
            Need(connects==2 && opened.Count==2,"reject stale plans");
            active=end with{SessionId=Guid.NewGuid(),WorkspaceSha256=null};
            var connecting=window.StartLocal(new(path,null,final));
            await Until(()=>connects==3 && connectProgress!=null,"waiting for edited drive");
            connectProgress!.Report("正在读取本机改动  ·  36%");
            await Until(()=>window.Busy.Value==36 && !window.Busy.IsIndeterminate,"checking local changes");
            Need(!window.Actions.IsEnabled && window.Notice.Text==
                DriveText.OpeningPass('U',NativePreparationStep.CheckingEdits,36),"local check phase");
            connectProgress.Report("正在再次读取本机改动  ·  92%");
            await Until(()=>window.Busy.IsIndeterminate && window.Notice.Text==LocalDriveText.Opening,
                "editing never shows the second preview pass");
            resumed.SetResult(active);
            await connecting;
            string afterConnect=window.Notice.Text;
            connectProgress!.Report("正在读取本机改动  ·  94%");
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            Need(window.Notice.Text==afterConnect && !window.Busy.IsVisible,"ignore late editing progress");
            Need(connects==3 && opened.Count==3 && creates==1,"fresh checked session");
            inventory.Clear();
            active=active with{SessionId=Guid.NewGuid(),WorkspaceGeneration=0,WorkspaceBytes=4096};
            wrongVolume=true;
            requested=Path.Combine(Path.GetDirectoryName(path)!,"Other",Path.GetFileName(path));
            await window.StartLocal(new(requested,"Studio",null));
            Need(connects==4 && creates==2 && inventory.Count==1 && opened.Count==3 && scans==0,
                "never reveal another volume with matching names or perform physical discovery");
            inventory.Clear();
            var pair=new ImageInputs(starter,path,final,ClosedLocal:true);
            await window.ViewLocal(pair with{Expected=null});
            await window.ViewLocal(pair with{Expected=header});
            Need(views==0 && opened.Count==3,"remembered check cannot be dropped or replaced");
            free=[];
            await window.ViewLocal(pair);
            Need(views==0 && opened.Count==3,"no preview without a free letter");
            free=['U','V'];
            failedView=true;
            var preview=window.ViewLocal(pair);
            await Until(()=>views==1 && previewProgress!=null,"waiting for preview");
            previewProgress!.Report("正在读取本机改动  ·  100%");
            await Until(()=>window.Busy.IsIndeterminate && window.Notice.Text.EndsWith("100%"),"first read ended");
            Need(!preview.IsCompleted && opened.Count==3,"a full pass does not open a drive");
            previewProgress.Report("正在再次读取本机改动  ·  28%");
            await Until(()=>window.Busy.Value==28 && !window.Busy.IsIndeterminate,"second read in progress");
            Need(window.Notice.Text==DriveText.OpeningPass('U',NativePreparationStep.RecheckingEdits,28),
                "preview names the second pass");
            previewProgress.Report("unrecognized text  ·  77%");
            await Until(()=>window.Busy.IsIndeterminate && window.Notice.Text==LocalDriveText.CheckingPreview,
                "a preview does not display raw progress text");
            rejected.SetException(new IOException("Simulated preview refusal"));
            await preview;
            string refused=window.Notice.Text;
            previewProgress!.Report("正在再次读取本机改动  ·  100%");
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            Need(window.Notice.Text==refused && !window.Busy.IsVisible,"late preview progress cannot hide refusal");
            Need(views==1 && opened.Count==3 && connects==4 && inventory.Count==0,
                "failed preview cannot open the starter or switch to editing");
            failedView=false;
            await window.OpenHomeImage(path,d=>Pick(d,4));
            Need(views==2 && opened.Count==4 && inventory.Count==1 && window.LocalCheck(path)==final,
                "checked preview from the workspace and no new check");
            var live=inventory.Single();
            var checkedCard=new DriveCard(live,true);
            Need(checkedCard.Details.Contains(LocalDriveText.PreviewChecked) &&
                checkedCard.ShowSave!=Visibility.Visible && checkedCard.ShowLocal!=Visibility.Visible,
                "preview card describes the check without offering editing");
            await window.OpenHomeImage(starter,d=>Pick(d,5));
            Need(views==2 && opened.Count==5,"starter route reuses this exact preview");
            stale=true;
            await window.ViewLocal(pair);
            stale=false;
            Need(views==2 && opened.Count==5,"never reveal a reassigned preview");
            inventory.Clear();
            swapMode=true;
            await window.ViewLocal(pair);
            Need(views==3 && opened.Count==5 && inventory.Count==1,"worker mode mismatch never opens Explorer");
            inventory.Clear();
            swapMode=false;
            string unverified=Path.Combine(Path.GetDirectoryName(path)!,"Inspect.apfswork");
            var inspect=new ImageInputs(LocalDrives.StarterPath(unverified),unverified,ClosedLocal:true);
            await window.ViewLocal(inspect);
            var card=new DriveCard(inventory.Single(),true);
            Need(views==4 && opened.Count==6 && window.Notice.Text.Contains(LocalDriveText.PreviewRisk) &&
                card.Details.Contains(LocalDriveText.PreviewInspect) && card.Warning.Contains(LocalDriveText.PreviewRisk) &&
                window.LocalCheck(unverified)==null && !window.RememberFinal(card.Status),
                "unverified inspection warns and cannot mint a check");
            await window.ViewLocal(inspect with{Expected=final});
            Need(views==4 && opened.Count==6 && connects==4 && scans==0,"no upgrade by name or physical discovery");
            inventory.Clear();
            var picker=new LocalDriveDialog(true,window.LocalCheck,path,starter:true){Owner=window};
            Need(Pick(picker,6)==true && picker.HistorySource==pair,"the matching pair enters history");
            var earlier=window.LocalHistory(pair);
            Need(earlier?.Owner==window && earlier.LocalStep==null &&
                window.LocalHistory(pair with{Expected=null})==null && window.LocalHistory(pair with{Expected=header})==null,
                "history requires the exact local inputs");
            earlier!.Close();
            await window.ViewLocal(pair with{Expected=null},1);
            await window.ViewLocal(pair,0);
            Need(views==4 && opened.Count==6,"never open an unchecked earlier view");
            await window.ViewLocal(pair,1);
            var prior=inventory.Single();
            Need(views==5 && opened.Count==7 && prior.LocalPreviewGeneration==1 &&
                new DriveCard(prior,true).Details.Contains(HistoryText.Version(1)) &&
                window.Notice.Text.Contains(HistoryText.Version(1)),"selected step appears on the card and on reveal");
            await window.ViewLocal(pair,2);
            await window.ViewLocal(pair);
            Need(views==5 && opened.Count==7,"another step and the latest drive cannot reuse this one");
            await window.ViewLocal(pair,1);
            Need(views==5 && opened.Count==8 && connects==4 && scans==0,"same selection opens Explorer once per click");
        }
        finally
        {
            window.Close();
            if(window.ReviewingReceipts)Click(window.ExitWithout);
        }
        Console.WriteLine("PASS  checked local drive handoff, retry, reuse, new volume identity and stale letters");
    }
}
