using System.IO;
using System.Windows;
using Apfs.Desktop;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task AdvancedSelectionChecks(Target device,DeviceVolume first,DeviceVolume other,
        DeviceDialogOperations template,string index,string log,string copy,string digest,WorkspaceRecoveryResult result)
    {
        List<DeviceReceipt> saved=[];
        var receipt=new PartitionIndexReceipt(device.Size,template.IndexBytes,result.SourceSha256,digest,
            result.TargetSha256,first.ContainerId,first.Checkpoint,first.VolumeId,first.VolumeXid);
        var capture=new TaskCompletionSource<PartitionIndexReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var review=new TaskCompletionSource<WorkspaceRecoveryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var publish=new TaskCompletionSource<WorkspaceRecoveryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api=template with
        {
            Volumes=(_,_)=>Task.FromResult<IReadOnlyList<DeviceVolume>>([first,other]),
            Capture=(_,_,_,_)=>capture.Task,Preview=(_,_,_,_)=>review.Task,Recover=(_,_,_,_)=>publish.Task
        };
        var d=new DeviceWorkspaceDialog(device,'T',null,saved.Add,api);
        void NoUse(string why)=>Need(d.Request==null && d.Receipt.Text=="" &&
            d.Outcome.Visibility==Visibility.Collapsed && d.Use.Visibility==Visibility.Collapsed,why);
        void StartIndex()
        {
            d.Volumes.SelectedIndex=0;
            d.IndexFile.Text=index;
            d.Acknowledge.IsChecked=true;
            Click(d.Apply);
        }
        try
        {
            Click(d.ReadVolumes);
            StartIndex();
            Need(d.Running && !d.Fields.IsEnabled,"index in flight");
            d.Volumes.SelectedIndex=1;
            capture.SetResult(receipt);
            await Until(()=>!d.Running,"volume changed");
            Need(saved.Single().Volume==first.VolumeId && saved[0].FileName==Path.GetFileName(index) &&
                saved[0].Sha256==digest && d.Message.Text.Contains("之前"),"index credited to original choice");
            NoUse("cannot select a delayed index for another volume");
            foreach(var bad in new[]{receipt with{IndexSha256=new('0',64)},receipt with{PartitionSha256="!"},
                receipt with{BindingSha256=new('0',64)},receipt with{VolumeXid=1}})
            {
                capture=new();
                capture.SetResult(bad);
                StartIndex();
                NoUse("incomplete partition evidence");
                Need(saved.Count==1,"no unverified history");
            }
            capture=new(TaskCreationOptions.RunContinuationsAsynchronously);
            StartIndex();
            Click(d.Back);
            capture.SetResult(receipt);
            await Until(()=>!d.Running,"index finished on cancel");
            Need(saved.Count==2 && d.Receipt.Text==digest && !d.Apply.IsEnabled &&
                d.Request==null && d.Use.Visibility==Visibility.Visible,"late publication stays explicit");
            d.Receipt.Text=result.TargetSha256;
            Click(d.Use);
            Need(d.ActionMode.SelectedIndex==0 && d.IndexDigest.Text=="","cannot substitute displayed digest");
            d.Receipt.Text=digest;
            Click(d.Use);
            d.ActionMode.SelectedIndex=3;
            d.LogFile.Text=log;
            d.Destination.Text=copy;
            Click(d.Apply);
            Need(d.Running,"preview pending");
            d.Destination.Clear();
            d.Destination.Text=copy;
            review.SetResult(result);
            await Until(()=>!d.Running,"returned to same name");
            NoUse("even transient edits invalidate previews");
            Need(d.Apply.IsEnabled && d.Acknowledge.IsChecked!=true,"fresh preview required");
            Click(d.Apply);
            d.Acknowledge.IsChecked=true;
            Click(d.Apply);
            Need(d.Running,"recovery pending");
            d.Volumes.SelectedIndex=1;
            publish.SetResult(result);
            await Until(()=>!d.Running,"recovery after volume change");
            NoUse("late recovery cannot attach here");
            Need(saved.Count==3 && saved.Last().Volume==first.VolumeId &&
                saved.Last().FileName==Path.GetFileName(copy) && saved.Last().Sha256==result.TargetSha256 &&
                d.LogFile.Text=="" && d.LogDigest.Text=="","original recovery receipt preserved");
        }
        finally{d.Close();}
        Console.WriteLine("PASS  advanced device receipts, late publication and changed volume, files or digest");
    }
}
