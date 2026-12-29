using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static WorkspaceVersion EarlierDeviceStep(DeviceHistoryRequest request,long n)=>new(new('F',64),
        40,n,524288,524288-(40-n)*8192,request.Receipt.WorkspaceSha256,new(n==39?'C':'D',64),2,75009)
    {
        Changes=new(1,new(n==39?@"\Photos\Edited.bin":@"\Photos\Original.bin",75009),null,null)
    };

    static async Task DeviceVersionChecks(string run,DeviceHistoryRequest request,string copy)
    {
        bool initial=UiLanguage.English;
        try
        {
            foreach(bool en in new[]{false,true})
            {
                UiLanguage.Start(["--lang",en?"en":"zh"],CultureInfo.CurrentUICulture);
                var latest=EarlierDeviceStep(request,39);
                var earlier=EarlierDeviceStep(request,38);
                foreach(var bad in new[]{latest with{Changes=null},latest with{TargetSha256=request.Receipt.IndexSha256},
                    latest with{TargetSha256=request.Receipt.WorkspaceSha256},latest with{TargetBytes=latest.SourceBytes},
                    latest with{CurrentGeneration=42},latest with{SourceSha256=new('0',64)},
                    latest with{Changes=new(1,null,null,null)},earlier})
                    Need(!DeviceHistoryOperations.Matches(request,null,bad),"refuse contradictory or stale step");
                int reads=0,saves=0;
                bool current=true,badReceipt=false;
                TaskCompletionSource<WorkspaceVersion>? gate=null;
                var ops=new DeviceHistoryOperations((r,n,c,p)=>
                {
                    reads++;
                    Need(r==request,"preview pins the device and both files");
                    return gate?.Task??Task.FromResult(EarlierDeviceStep(r,n??39));
                },(r,path,v,c,p)=>
                {
                    saves++;
                    Need(r==request && path==copy && v==earlier,"explicit earlier save");
                    return gate?.Task??Task.FromResult(badReceipt?latest:v);
                });
                HistoryDialog Window()=>new(request,ops,()=>current)
                {
                    ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
                    Left=-32000,Top=-32000,Width=en?624:494,Height=en?526:409
                };
                var d=Window();
                try
                {
                    d.Show();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Need(reads==0 && d.Selection==null && !d.Save.IsVisible && d.Retry.IsVisible &&
                        d.Notice.Text.Contains(en?"read-only":"只读"),"user selects the first disk check");
                    Click(d.Retry);
                    await Until(()=>!d.Working,"preview complete");
                    Need(d.Selection==latest && d.Save.IsEnabled && d.Details.Text.Contains(request.PartitionIndex) &&
                        d.Details.Text.Contains(request.Receipt.IndexSha256) && d.Details.Text.Contains("Edited.bin"),
                        "first step before deletion");
                    Click(d.Earlier);
                    await Until(()=>!d.Working,"move earlier");
                    Need(reads==2 && d.Selection==earlier && d.Details.Text.Contains("Original.bin") &&
                        d.Notice.Text.Contains(en?"receipt":"凭证"),"step before a rename");
                    d.Contrast(true);
                    Need(d.Save.Focusable && d.Earlier.Focusable && d.Save.IsEnabled,"contrast change retains version");
                    d.Contrast(false);
                    await CenterSnap(d,Path.Combine(run,en?"device-version-en":"device-version-zh"));
                    badReceipt=true;
                    await d.SaveTo(copy);
                    Need(d.Selection==null && d.Result==null && !d.ChooseCopy.IsVisible &&
                        d.Notice.Text==HistoryText.NotSaved,"mismatched publication cannot become a choice");
                    badReceipt=false;
                    await d.Preview(38);
                    gate=new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var job=d.SaveTo(copy);
                    Need(d.Working && !d.Save.IsEnabled && d.Result==null,"wait for final proof");
                    d.Close();
                    Need(d.IsVisible && d.Working && !d.Back.IsEnabled,"closing waits for device retirement");
                    gate.SetResult(earlier);
                    await job;
                    Need(d.IsVisible && saves==2 && d.Result==copy && d.Selection==earlier &&
                        d.ChooseCopy.IsVisible && !d.ChoseDeviceCopy && d.LocalStep==null &&
                        d.FileName.Text==Path.GetFileName(copy) && d.FileName.ToolTip?.ToString()==copy &&
                        d.Advice.Text.Contains(en?"original receipt":"原凭证"),"successful publication stays separate");
                    await CenterSnap(d,Path.Combine(run,en?"device-saved-en":"device-saved-zh"));
                    current=en;
                    Click(d.ChooseCopy);
                    Need(d.ChoseDeviceCopy==en && d.IsVisible!=en,"fresh selection required before choosing a copy");
                }
                finally{if(d.IsVisible)d.Close();}
                current=true;
                gate=new(TaskCreationOptions.RunContinuationsAsynchronously);
                d=Window();
                try
                {
                    d.Show();
                    var action=d.Preview();
                    current=false;
                    gate.SetResult(latest);
                    await action;
                    Need(d.Selection==null && d.Notice.Text==HistoryText.Changed && !d.Save.IsEnabled &&
                        !d.ChooseCopy.IsVisible,"ignore a delayed preview on a changed device");
                }
                finally{d.Close();}
            }
        }
        finally{UiLanguage.Start(["--lang",initial?"en":"zh"],CultureInfo.CurrentUICulture);}
        Console.WriteLine("PASS  explicit earlier device check, exact step, safe cancellation and copy selection");
    }
}
