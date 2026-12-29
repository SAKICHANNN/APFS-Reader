using System.IO;
using System.Windows;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Real credential reads, in-memory device and service. Never UAC,
    // desktop shell, a physical device handle, an index write or a drive.
    static async Task GuidedDeviceChecks(string run,Target target,DeviceVolume volume,DeviceDialogOperations ops,
        string pairPath,string oldPath,string log,string indexPin,string journalPin)
    {
        ReadMeterChecks();
        IProgress<Apfs.Core.ScanProgress>? feed=null;
        string index=Path.ChangeExtension(log,".apfsidx");
        volume=volume with{Files=351,Folders=9};
        int reads=0,checks=0,previews=0;
        var saved=new List<DeviceReceipt>();
        bool collision=false,conflict=false;
        TaskCompletionSource? hold=null;
        var api=new DeviceDialogOperations(ops.IndexBytes,(cancel,progress)=>
        {
            reads++;
            return Task.FromResult<IReadOnlyList<DeviceVolume>>([volume,volume with{VolumeId=Guid.NewGuid(),Files=67},
                volume with{VolumeId=Guid.NewGuid(),Files=67}]);
        },async (v,file,cancel,progress)=>
        {
            checks++;
            feed=progress;
            Need(v==volume && file==index,"select exactly one volume and companion");
            if(hold!=null)await hold.Task; // finish publishing even after late cancellation
            return new PartitionIndexReceipt(target.Size,ops.IndexBytes,journalPin,indexPin,indexPin,
                v.ContainerId,v.Checkpoint,v.VolumeId,conflict?v.VolumeXid-1:v.VolumeXid);
        },(_,_,_,_)=>throw new Exception("not recovering"),(_,_,_,_)=>throw new Exception("not publishing"))
        {
            PreviewNew=(v,location)=>
            {
                Interlocked.Increment(ref previews);
                Need(v==volume && location==log,"preflight the selected log");
                if(collision)throw new IOException("同名的辅助文件已经存在。");
            }
        };
        DeviceWorkspaceDialog Form(DeviceVolume? current=null)=>new(target,'U',current,saved.Add,api,guided:true)
        {
            ShowActivated=false,ShowInTaskbar=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-32000,Top=-32000,Width=668,Height=720
        };
        async Task RunModal(bool first)
        {
            var d=Form();
            Task? interaction=null;
            async Task TryEdit()
            {
                try
                {
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Need(d.GuideMode.IsVisible && !d.ActionMode.IsVisible && !d.Partition.IsVisible &&
                        !d.LogDigest.IsVisible && !d.IndexDigest.IsVisible && !d.IndexFile.IsVisible &&
                        !d.UsePair.IsVisible && !d.Apply.IsEnabled && !d.Acknowledge.IsEnabled &&
                        d.Instructions.Text.Contains("数小时") && d.Intro.Text.Contains("只读") &&
                        d.Instructions.Text.Contains("共读 "+Display.Size(2m*target.Size)),"guided home at rest");
                    if(first)await CenterSnap(d,Path.Combine(run,"guide-start"));
                    Click(d.ReadVolumes);
                    await Until(()=>!d.Running,"read disk names only");
                    Need(d.Volumes.Items.Count==3 && d.Volumes.SelectedIndex==-1 &&
                        !d.Apply.IsEnabled && !d.LogFile.IsEnabled,"ambiguous choices stay unselected");
                    var labels=d.Volumes.Items.Cast<object>().Select(item=>item.ToString()!).ToArray();
                    Need(labels[0]==volume.Name+"  ·  351 个文件  ·  9 个文件夹" &&
                        labels[1].StartsWith("第 2 项") && labels[2].StartsWith("第 3 项") &&
                        labels.Skip(1).All(s=>s.Contains("67 个文件")) && d.VolumeDetails.Text.Contains("只读"),
                        "distinguish matching names without relying on internal identifiers");
                    d.Volumes.SelectedIndex=0;
                    if(!first)d.GuideMode.SelectedIndex=1;
                    d.LogFile.Text=log;
                    Need(d.IndexFile.Text==index && d.LogFile.IsEnabled && !d.Apply.IsEnabled &&
                        d.GuideFiles.Text.Contains(Path.GetFileName(index)),"derive only a neighbouring index");
                    if(first)
                    {
                        await CenterSnap(d,Path.Combine(run,"guide-prepare"));
                        collision=true;
                        d.Acknowledge.IsChecked=true;
                        Click(d.Apply);
                        await Until(()=>!d.Running,"reject occupied location");
                        Need(checks==0 && previews==1 && d.Message.Text.Contains("已经存在") &&
                            !d.Apply.IsEnabled && d.Acknowledge.IsChecked!=true,"no expensive scan on collision");
                        collision=false;
                        conflict=true;
                        d.Acknowledge.IsChecked=true;
                        Click(d.Apply);
                        await Until(()=>!d.Running,"decline mismatched volume receipt");
                        Need(checks==1 && saved.Count==0 && d.Message.Text.Contains("不符") &&
                            !d.Apply.IsEnabled && d.Request==null,"no foreign receipt");
                        conflict=false;
                        d.Acknowledge.IsChecked=true;
                        Click(d.Apply);
                        await Until(()=>!d.Running,"capture companion index");
                        Need(checks==2 && previews==3 && saved.Single().Sha256==indexPin && d.IsVisible &&
                            !d.Apply.IsEnabled && d.Request==null && d.Acknowledge.IsChecked!=true &&
                            d.Apply.Content as string=="打开并编辑","long operation cannot auto-attach");
                        await CenterSnap(d,Path.Combine(run,"guide-checked"));
                    }
                    else
                    {
                        Need(!d.Acknowledge.IsEnabled && d.PickCode.IsVisible,"reopen needs a separate file");
                        await d.LoadDeviceReceipt(oldPath);
                        Need(!d.Apply.IsEnabled && d.Message.Text.Contains("不符"),"reject older version");
                        await d.LoadDeviceReceipt(pairPath);
                        Need(!d.Apply.IsEnabled && d.Acknowledge.IsEnabled && !d.DeviceCode.IsVisible &&
                            d.CodeLoaded.IsVisible && !d.PasteCode.IsVisible,"file-only guided receipt");
                        d.Acknowledge.IsChecked=true;
                        d.LogFile.Text=log+".different.apfswork";
                        Need(d.DeviceCode.Text=="" && !d.Apply.IsEnabled && !d.Acknowledge.IsEnabled &&
                            !d.CodeLoaded.IsVisible && d.Acknowledge.IsChecked!=true,"user path change clears bindings");
                        d.LogFile.Text=log;
                        await d.LoadDeviceReceipt(pairPath);
                        await CenterSnap(d,Path.Combine(run,"guide-reopen"));
                        d.Width=510;
                        d.Height=452;
                        d.ApplyContrast(true);
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        d.Viewport.ScrollToEnd();
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        Need(d.Viewport.ScrollableWidth==0 && d.Apply.ActualWidth>60 && d.Acknowledge.IsVisible,
                            "accessible compact controls");
                        await CenterSnap(d,Path.Combine(run,"guide-short"));
                    }
                    d.Acknowledge.IsChecked=true;
                    Need(d.Apply.IsEnabled,"fresh consent");
                    Click(d.Apply);
                    Need(!d.IsVisible,"dialog returns a request only");
                }
                finally{if(d.IsVisible)d.Close();}
            }
            d.Loaded+=(_,_)=>interaction=TryEdit();
            bool? accepted=d.ShowDialog();
            await (interaction??throw new InvalidOperationException("guide not loaded"));
            Need(accepted==true && d.Request is {} r && ReferenceEquals(r.Device,target) && r.Letter=='U' &&
                r.CreateWorkspace==first && r.Volume==volume.VolumeId && r.Checkpoint==volume.Checkpoint &&
                r.ExpectedContainer==volume.ContainerId && r.ExpectedVolumeXid==volume.VolumeXid &&
                r.ExpectedIndex==indexPin && r.ExpectedWorkspace==(first?null:journalPin) && r.CheckSpace &&
                r.PartitionIndex==index && r.Workspace==log,"matching guided request with no host");
        }
        await RunModal(true);
        await RunModal(false);
        Need(reads==2 && checks==2 && previews==3,"no rescan on ordinary reopen");
        foreach(bool cancel in new[]{false,true})
        {
            var d=Form(volume);
            hold=new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                d.Show();
                d.LogFile.Text=log;
                d.Acknowledge.IsChecked=true;
                int start=checks;
                Click(d.Apply);
                await Until(()=>d.Running && checks>start,"pending guided capture");
                if(cancel)
                {
                    await ReadMeterWindow(d,feed!,target.Size,run);
                    Click(d.Back);
                    feed!.Report(new("must not overwrite cancellation",1,1));
                    await Task.Delay(450);
                    Need(d.Message.Text.Contains("正在停止") && !d.Back.IsEnabled,"late reporting cannot hide cancellation");
                }
                else d.LogFile.Text=log+".other.apfswork";
                hold.SetResult();
                await Until(()=>!d.Running,"finish late guided capture");
                Need(d.Request==null && d.IsVisible && !d.Apply.IsEnabled && d.Message.Text.Contains("未打开盘符") &&
                    d.Acknowledge.IsChecked!=true,"late completion cannot mount or hide a published file");
            }
            finally{hold.TrySetResult();d.Close();}
        }
        Need(saved.Count==3 && reads==2 && checks==4 && previews==5,"retained every successfully published index");
        Console.WriteLine("PASS  guided device setup, paired file reopen, name collision, identity and late cancellation");
    }
}
