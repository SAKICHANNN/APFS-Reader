using System.IO;
using System.Windows;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task ChooseDeviceHistory(string run,Target target,DeviceVolume volume,DeviceDialogOperations template,
        string pairPath,string log,string copy)
    {
        var receipt=DeviceWorkspaceReceipt.Load(pairPath);
        foreach(var route in new[]{"guided","advanced","keep","edit","moved","resume"})
        {
            bool guided=route!="advanced";
            string companion=Path.ChangeExtension(log,".apfsidx");
            string index=route is "moved" or "resume"?Path.Combine(Path.GetDirectoryName(log)!,"Archive",
                Path.GetFileName(companion)):companion;
            var source=new DeviceHistoryRequest(volume,receipt,index,log);
            var step=EarlierDeviceStep(source,39);
            int checks=0,saves=0;
            List<DeviceReceipt> history=[];
            var api=template with{History=new((r,n,c,p)=>
            {
                checks++;
                Need(n==null && r.PartitionIndex==index && r.Workspace==log && r.Volume==volume &&
                    r.Receipt.Encode()==receipt.Encode(),"explicitly checked files");
                return Task.FromResult(step);
            },(r,path,v,c,p)=>
            {
                saves++;
                Need(v==step && path==copy,"separate copy path");
                return Task.FromResult(step);
            })};
            var d=new DeviceWorkspaceDialog(target,'U',volume,history.Add,api,guided)
            {
                ShowActivated=false,ShowInTaskbar=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
                Left=-32000,Top=-32000,Width=660,Height=706
            };
            async Task Work()
            {
                try
                {
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    if(guided)d.GuideMode.SelectedIndex=1;
                    else
                    {
                        d.ActionMode.SelectedIndex=2;
                        d.IndexFile.Text=index;
                        d.UsePair.IsChecked=true;
                    }
                    d.LogFile.Text=log;
                    Need(!d.Versions.IsVisible,"history needs the receipt");
                    await d.LoadDeviceReceipt(pairPath);
                    Need(d.Versions.IsVisible && d.Versions.Focusable && !d.Apply.IsEnabled && checks==0,
                        "paired history is independent from mount permission");
                    if(route is "moved" or "resume")
                    {
                        Need(d.OtherIndex.IsVisible && d.OtherIndex.Focusable && d.IndexFile.Text==companion,
                            "same-name index is still the default");
                        d.Acknowledge.IsChecked=true;
                        Need(d.Apply.IsEnabled,"ready for the original choice");
                        d.ChooseGuideIndex(index);
                        Need(d.IndexFile.Text==index && d.LogFile.Text==log && d.DeviceCode.Text=="" &&
                            d.GuideFiles.Text.Contains(index) && !d.Apply.IsEnabled && !d.Versions.IsVisible &&
                            d.Acknowledge.IsChecked!=true,"other folder with same name needs new receipt");
                        await d.LoadDeviceReceipt(pairPath+".missing");
                        Need(d.IndexFile.Text==index && d.DeviceCode.Text=="" && !d.Apply.IsEnabled,
                            "receipt read failure retains only the selected paths");
                        d.LogFile.Text=copy;
                        Need(d.IndexFile.Text==Path.ChangeExtension(copy,".apfsidx") && d.DeviceCode.Text=="",
                            "editing a path drops the index override");
                        d.LogFile.Text=log;
                        d.ChooseGuideIndex(index);
                        await d.LoadDeviceReceipt(pairPath);
                        Need(d.IndexFile.Text==index && d.Versions.IsVisible && d.DeviceCode.Text==receipt.Encode() &&
                            d.Acknowledge.IsChecked!=true,"receipt selection does not replace the chosen index");
                        if(route=="resume")
                        {
                            await CenterSnap(d,Path.Combine(run,"chosen-index"));
                            d.Acknowledge.IsChecked=true;
                            Click(d.Apply);
                            return;
                        }
                    }
                    else Need(d.OtherIndex.IsVisible==guided,"guide-only index choice");
                    if(route=="guided")await CenterSnap(d,Path.Combine(run,"guide-versions"));
                    d.Acknowledge.IsChecked=true;
                    Task? pick=null;
                    d.ReviewHistory(dialog=>
                    {
                        dialog.ShowActivated=false;
                        dialog.Opacity=0;
                        dialog.WindowStartupLocation=WindowStartupLocation.Manual;
                        dialog.Left=dialog.Top=-32000;
                        async Task Select()
                        {
                            try
                            {
                                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                                Need(!d.Apply.IsEnabled && checks==0,"no automatic read or prior consent");
                                Click(dialog.Retry);
                                await Until(()=>!dialog.Working,"earlier selection");
                                await dialog.SaveTo(copy);
                                Need(dialog.Selection==step && dialog.Result==copy,"verified copy");
                                if(route!="keep")Click(dialog.ChooseCopy);
                            }
                            finally{if(dialog.IsVisible)dialog.Close();}
                        }
                        dialog.Loaded+=(_,_)=>pick=Select();
                        dialog.ShowDialog();
                    });
                    await (pick??throw new Exception("missing history window"));
                    Need(history.Count==1 && history.Single() is {Pair:null} loose &&
                        loose.Sha256==step.TargetSha256 && loose.FileName==Path.GetFileName(copy) &&
                        !d.Apply.IsEnabled && d.Acknowledge.IsChecked!=true && d.Request==null,"save does not authorize use");
                    if(route=="keep")
                    {
                        Need(d.LogFile.Text==log && d.DeviceCode.Text==receipt.Encode() && d.Versions.IsVisible &&
                            d.Message.Text==HistoryText.KeptSelection,
                            "closing the history window leaves the original selected");
                        return;
                    }
                    Need(d.LogFile.Text==copy && d.IndexFile.Text==index && d.DeviceCode.Text=="" &&
                        !d.DeviceCodeField.IsVisible && !d.Versions.IsVisible && d.Acknowledge.IsEnabled,
                        "pair the earlier copy with the original index only");
                    if(route=="edit")
                    {
                        d.LogFile.Text=log;
                        d.LogFile.Text=copy;
                        d.Acknowledge.IsChecked=true;
                        Need(!d.Apply.IsEnabled && d.DeviceCodeField.IsVisible && d.DeviceCode.Text=="",
                            "changing files cannot reuse a verified copy");
                        return;
                    }
                    if(guided)
                    {
                        Need(!d.IndexDigest.IsVisible && !d.LogDigest.IsVisible && d.Instructions.Text.Contains("早期副本"),
                            "no manual digests");
                        await CenterSnap(d,Path.Combine(run,"guide-chosen"));
                    }
                    d.Acknowledge.IsChecked=true;
                    Click(d.Apply);
                }
                finally{if(d.IsVisible)d.Close();}
            }
            Task? job=null;
            d.Loaded+=(_,_)=>job=Work();
            bool? accepted=d.ShowDialog();
            await (job??throw new Exception("missing device window"));
            if(route=="resume")
            {
                Need(accepted==true && checks==0 && saves==0 && d.Request is {CreateWorkspace:false} resumed &&
                    resumed.ExpectedIndex==receipt.IndexSha256 && resumed.ExpectedWorkspace==receipt.WorkspaceSha256 &&
                    resumed.Workspace==log && resumed.PartitionIndex==index,"explicitly chosen paths on ordinary resume");
                continue;
            }
            Need(checks==1 && saves==1,"one preview and one save");
            if(route is "guided" or "advanced" or "moved")
                Need(accepted==true && d.Request is {Letter:'U',CreateWorkspace:false,CheckSpace:true} request &&
                    request.Workspace==copy && request.ExpectedWorkspace==step.TargetSha256 &&
                    request.PartitionIndex==index && request.ExpectedIndex==receipt.IndexSha256 &&
                    request.Volume==volume.VolumeId && request.Device==target,"explicit new request only, never mounted");
            else Need(accepted!=true && d.Request==null,"no automatic session");
        }
        Console.WriteLine("PASS  guided and advanced earlier copies require separate consent and use the original index");
    }
}
