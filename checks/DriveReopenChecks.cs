using System.IO;
using System.Windows;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task ReopenManager()
    {
        var disk=new Target(8,1,"Demo archive","USB",512,16L<<30,1<<20,4L<<30,Guid.NewGuid(),Guid.NewGuid());
        typeof(Target).GetProperty("HardwareToken",System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.SetValue(disk,new string('B',64));
        var inventory=new List<DriveStatus>();
        var opened=new List<string>();
        int requests=0,checks=0,scans=0;
        var ops=new DriveHomeOperations(_=>
        {
            scans++;
            return Task.FromResult(new AvailableDisks([disk],0));
        },(request,token,progress,choose)=>
        {
            requests++;
            var status=new DriveStatus
            {
                SessionId=Guid.NewGuid(),Letter=request.Letter!.Value,HostPid=600+requests,
                StartedUtc=DateTimeOffset.UtcNow,SourceKind=request.Demo?"demo":request.Device!=null?"device":"image",
                SourceName=request.Demo?"Demo":request.Device?.Model??Path.GetFileName(request.Images.Single()),
                VolumeName="Archive",VolumeId=Guid.NewGuid(),ContainerId=Guid.NewGuid(),
                VolumeSerialNumber=(uint)(701+requests),VolumeXid=20,Checkpoint=20,Partition=1,
                Capacity=request.Device?.Size??4_194_304
            };
            inventory.Add(status);
            return Task.FromResult(status);
        },(status,ct)=>
        {
            checks++;
            return Task.FromResult(inventory.Single(r=>r.SessionId==status.SessionId));
        },opened.Add);

        DriveCenter manager=null!;
        MainWindow browser=null!;
        var windows=new DesktopWindows(app,()=>
            manager=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>(inventory.ToArray()),
                letters:()=>['T','U','V','W','X'])
            {
                HomeOps=ops,ShowInTaskbar=false,ShowActivated=false,Opacity=0,
                WindowStartupLocation=WindowStartupLocation.Manual,Left=-32000,Top=-32000
            },
            ()=>browser=new MainWindow {ShowInTaskbar=false,ShowActivated=false,Opacity=0,
                WindowStartupLocation=WindowStartupLocation.Manual,Left=-32000,Top=-32000});
        async Task Ready()=>await Until(()=>manager.Actions.IsEnabled && manager.IsVisible &&
            manager.Cards.Items.Count==inventory.Count,"inventory has settled");
        async Task<HomeDisk> Find()
        {
            await manager.FindHomeDisks();
            return manager.HomeDisks.Items.Cast<HomeDisk>().Single();
        }

        windows.Start([]);
        await Ready();
        var demo=new DriveRequest{Demo=true};
        var image=new DriveRequest{Images=[Path.Combine(Root,"scratch","one","archive.apfs")]};
        await manager.OpenFromHome(demo);
        await manager.OpenFromHome(image);
        await manager.OpenHomeDisk(await Find());
        Need(requests==3 && checks==3 && opened.SequenceEqual(new[]{@"T:\",@"U:\",@"V:\"}),
            "each selected source opens once");
        Click(manager.ExploreFiles);
        await Until(()=>browser.IsVisible && browser.DrivesButton.IsEnabled,"browser is still running");
        var first=manager;
        manager.Close();
        await Until(()=>!first.IsVisible && browser.IsVisible,"manager closed");
        Click(browser.DrivesButton);
        await Ready();
        Need(first!=manager && requests==3 && opened.Count==3 && scans==1,"reopen is passive");
        Click(manager.ChangeView);
        await manager.OpenFromHome(demo);
        await manager.OpenFromHome(image);
        var row=await Find();
        Need(row.Connected=='V' && row.LocalEdit==Visibility.Collapsed,"reopened manager recognizes disk");
        await manager.OpenHomeDisk(row);
        Need(requests==3 && checks==6 && opened.Skip(3).SequenceEqual(new[]{@"T:\",@"U:\",@"V:\"}),
            "manager rechecks the three sessions without mounting a second letter");
        await manager.OpenFromHome(new(){Images=[Path.Combine(Root,"scratch","two","archive.apfs")]});
        Need(requests==4 && checks==7 && opened.Last()==@"W:\","same name at another path is a different image");

        row=await Find();
        inventory[2]=inventory[2] with{SessionId=Guid.NewGuid(),VolumeSerialNumber=999};
        await manager.OpenHomeDisk(row);
        Need(requests==4 && checks==7 && opened.Count==7 && manager.Notice.Text.Contains("发生变化"),
            "an old button cannot reconnect to a reused letter");
        await manager.OpenHomeDisk(row);
        Need(requests==4 && checks==7 && opened.Count==7 && manager.Notice.Text.Contains("发生变化"),
            "a second click on a pruned row still cannot create a new drive");
        inventory.RemoveAt(0);
        await manager.OpenFromHome(demo);
        Need(requests==4 && checks==7 && opened.Count==7 && manager.Notice.Text.Contains("发生变化"),
            "disappearance during refresh never becomes an implicit mount");
        manager.Close();
        browser.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(app.Windows.Count==0,"reopen test windows closed");
        Console.WriteLine("PASS  manager recreation, source identity, stale letters and silent remount prevention");
    }
}
