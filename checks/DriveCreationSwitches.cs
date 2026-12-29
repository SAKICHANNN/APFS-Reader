using System.IO;
using System.Windows;
using System.Windows.Automation;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;
internal static partial class Program
{
    // Exercise the real modal transitions. Never click Create or attach a drive.
    static void DriveCreationSwitches(DriveCenter center,string language)
    {
        string workspace=Path.Combine(Root,"scratch","growing.apfswork");
        string target=Path.Combine(Root,"scratch","fixed.apfs");
        int n=0;
        bool? Show(Window dialog)
        {
            int index=n++;
            Need(index<5,"bounded creation choices");
            dialog.ShowInTaskbar=dialog.ShowActivated=false;
            dialog.Opacity=0;
            dialog.WindowStartupLocation=WindowStartupLocation.Manual;
            dialog.Left=dialog.Top=-32000;
            Exception? failure=null;
            bool handled=false;
            dialog.Loaded+=(_,_)=>dialog.Dispatcher.InvokeAsync(async ()=>
            {
                try
                {
                    if(dialog is LocalDriveDialog local)
                    {
                        Need(!local.Apply.IsEnabled && local.Confirm.IsChecked==false &&
                            local.KeepHere.IsChecked==false && local.SpaceSummary.Text.Length==0 &&
                            local.Plan==null,"no previous confirmation or space reading");
                        if(index==0)
                        {
                            local.FullPath.Text=workspace;
                            local.LabelInput.Text="Studio";
                            local.SetBatch(LocalDrives.EstimateCopy([("recording",8L<<30)]));
                            local.KeepHere.IsChecked=local.Confirm.IsChecked=true;
                            Need(local.Apply.IsEnabled,"first choice could proceed");
                            Click(local.Fixed);
                        }
                        else if(index==2)
                        {
                            Need(local.FullPath.Text==workspace && local.LabelInput.Text=="Field" &&
                                local.Choices.Files?.FileBytes==13L<<30 && !local.BatchNote.Text.Contains("private"),
                                "bring back only the label, totals and original local destination");
                            Click(local.Fixed);
                        }
                        else
                        {
                            Need(index==4 && local.FullPath.Text==workspace &&
                                local.Choices.Files is {FixedImageMiB:null,NeedsGrowingNames:true} &&
                                local.Confirm.IsEnabled,"the growing drive accepts the longer file name");
                            local.Close();
                        }
                    }
                    else if(dialog is NewVolumeDialog image)
                    {
                        Need(image.GrowingDrive.IsVisible && image.GrowingDrive.Focusable &&
                            AutomationProperties.GetAutomationId(image.GrowingDrive)=="GrowingDrive" &&
                            image.Confirm.IsChecked==false && !image.Apply.IsEnabled && !image.CreateDisk &&
                            image.Destination=="" && !image.UseGrowing,"a different format always starts disarmed");
                        if(index==1)
                        {
                            Need(image.LabelInput.Text=="Studio" && image.FullPath.Text.Length==0 &&
                                image.Capacity.SelectedIndex==9 && image.Estimate.Text.Contains("8.67 GB") &&
                                image.SizeHint.Text.Contains("75.47 GB"),"show both host budgets");
                            image.LabelInput.Text="Field";
                            image.SetDestination(target);
                            await image.EstimateFiles(["private"],_=>13L<<30);
                            Need(image.Capacity.SelectedIndex==-1 && !image.Confirm.IsEnabled &&
                                image.Estimate.Text.Contains("13.98 GB") && image.GrowingDrive.IsEnabled,
                                "alternative for large files has an independent host budget");
                            await CenterSnap(image,"fixed-"+language+"-growing");
                        }
                        else
                        {
                            Need(index==3 && image.FullPath.Text==target && image.Capacity.SelectedIndex==-1 &&
                                image.LabelInput.Text=="Field","distinct file locations and no stale size");
                            await image.EstimateFiles([new string('a',121)],_=>2);
                            Need(!image.Apply.IsEnabled && image.Estimate.Text.Contains(SetupText.FixedNames),
                                "offer the growing drive for a name the fixed writer rejects");
                        }
                        Click(image.GrowingDrive);
                    }
                    else throw new InvalidOperationException("unknown window");
                }
                catch(Exception error){failure=error;}
                finally
                {
                    handled=true;
                    if(dialog.IsVisible)dialog.Close();
                }
            });
            bool? answer=dialog.ShowDialog();
            if(failure!=null)throw failure;
            Need(handled,"dialog completed its explicit step");
            return answer;
        }

        var choice=center.ChooseNewDrive(Show);
        Need(choice==(null,null) && n==5,"cancel on the last visit returns no drive plan");
        n=0;
        var stopped=center.ChooseNewDrive(d=>
        {
            if(n==0)return Show(d);
            Need(++n==2 && d is NewVolumeDialog {UseGrowing:false},"second dialog");
            d.Close();
            return false;
        });
        Need(n==2 && stopped==(null,null),"ordinary fixed cancellation does not reopen the first dialog");
    }
}
