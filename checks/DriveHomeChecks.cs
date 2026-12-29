using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task HomeChecks()
    {
        int scans=0;
        bool late=false,changed=false,stale=false;
        char[] letters=['T','U'];
        var opened=new List<string>();
        var requests=new List<DriveRequest>();
        var inventory=new List<DriveStatus>();
        var disk=new Target(7,4,"摄影存档 · USB","USB",512,4_000_000_000_000,1<<20,2_000_000_000_000,
            Guid.NewGuid(),Guid.NewGuid()){WindowsDriveLetter='K'};
        typeof(Target).GetProperty("HardwareToken",
            System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(disk,new string('9',64));
        var other=disk with{DiskNumber=10,PartitionNumber=2,DiskId=Guid.NewGuid(),PartitionId=Guid.NewGuid(),
            Model="随行硬盘",WindowsDriveLetter=null,Size=1_000_000_000_000};
        var alias=disk with{PartitionId=Guid.NewGuid(),DiskNumber=12,DiskId=Guid.NewGuid(),WindowsDriveLetter=null};
        var duplicate=alias with{DiskNumber=13,DiskId=Guid.NewGuid()};
        var found=new AvailableDisks([disk,other,alias,duplicate],0);
        DriveCenter? window=null;
        var ops=new DriveHomeOperations(_=>{scans++;return Task.FromResult(found);},(request,token,progress,choose)=>
        {
            token.ThrowIfCancellationRequested();
            requests.Add(request);
            var status=new DriveStatus
            {
                Letter=request.Letter!.Value,HostPid=12111,SessionId=Guid.NewGuid(),StartedUtc=DateTimeOffset.UtcNow,
                SourceKind=request.Demo?"demo":request.Device!=null?"device":"image",
                SourceName=request.Demo?"示例":request.Device?.Model??Path.GetFileName(request.Images.Single()),
                VolumeId=Guid.NewGuid(),ContainerId=Guid.NewGuid(),VolumeName="旅行相册",VolumeSerialNumber=702,
                VolumeXid=20,Checkpoint=21,Partition=1,Capacity=request.Device?.Size??4_194_304
            };
            inventory.Add(stale?status with{SessionId=Guid.NewGuid()}:status);
            progress.Report("late progress");
            if(late)Click(window!.Cancel);
            return Task.FromResult(status);
        },(status,token)=>Task.FromResult(changed?status with{VolumeSerialNumber=19}:status),opened.Add);
        var w=window=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>(inventory.ToArray()),letters:()=>letters)
        {
            HomeOps=ops,ShowActivated=false,ShowInTaskbar=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-32000,Top=-32000
        };
        w.EnableBrowser(()=>{});
        w.ShowHome(true);
        try
        {
            w.Show();
            await Until(()=>w.Actions.IsEnabled && w.FindDisks.IsVisible,"home startup");
            Need(scans==0 && requests.Count==0 && !w.Sources.IsVisible && !w.Streams.IsVisible &&
                !w.Letters.IsVisible && !w.LocalChanges.IsVisible && w.Empty.IsVisible &&
                !w.CreateNative.IsVisible && w.OpenSample.IsVisible && w.ExploreFiles.IsVisible,
                "no automatic enumeration, mount, sample selection or advanced setup");
            foreach(var item in new[]{w.HomeImage,w.FindDisks,w.OpenSample,w.HomeCreate,w.HomeEdit,w.ChangeView,w.ExploreFiles})
                Need(item.IsVisible && item.IsEnabled && item.Focusable && item.ActualWidth>40 &&
                    !string.IsNullOrWhiteSpace(AutomationProperties.GetAutomationId(item)),"accessible "+item.Name);
            Click(w.ChangeView);
            Need(!w.Home.IsVisible && !w.HomeCreate.IsVisible && !w.HomeEdit.IsVisible && w.Connect.IsVisible && w.CreateNative.IsVisible && w.Letters.IsVisible,"tools route");
            w.LocalChanges.IsChecked=true;
            w.SelectLog(Path.Combine(Root,"scratch","not-opened.apfswork"),true);
            Click(w.ChangeView);
            await w.FindHomeDisks();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(scans==1 && requests.Count==0 && w.HomeDisks.Items.Count==2 && w.ScanNote.IsVisible &&
                w.ScanNote.Text.Contains("2 个") && w.LocalChanges.IsChecked==true,"ambiguous devices excluded, no mount");
            var items=w.HomeDisks.Items.Cast<HomeDisk>().ToArray();
            Need(items[0].Title==disk.Model && items[0].Subtitle.Contains("K:") &&
                !items[0].Subtitle.Contains(disk.PartitionId.ToString()) && !items[0].Subtitle.Contains("分区") &&
                items[1].Target==other,"human names and capacity without leaking identifiers");
            Need(items[0].LocalEdit==Visibility.Visible && items[1].LocalEdit==Visibility.Visible &&
                (items[0] with{Editing=true}).LocalEdit==Visibility.Collapsed,"only unopened drives offer local editing");
            var setup=w.HomeDeviceDialog(items[0]);
            Need(setup.GuideMode.Visibility==Visibility.Visible && setup.ActionMode.Visibility==Visibility.Collapsed &&
                !setup.Apply.IsEnabled && setup.Request==null && requests.Count==0 && scans==1 &&
                setup.Source.Text==items[0].Title+"  ·  "+items[0].Subtitle && !setup.Source.Text.Contains("分区"),
                "opening the guide is offline");
            setup.Close();
            await CenterSnap(w,"home-choose");
            await w.FindHomeDisks();
            bool refused=false;
            try{w.HomeDeviceDialog(items[0]).Close();}catch(IOException){refused=true;}
            Need(refused && requests.Count==0 && scans==2,"no stale edit selection");
            await w.OpenHomeDisk(items[0]);
            Need(requests.Count==0 && w.Notice.Text.Contains("重新查找"),"stale button cannot start");
            var pick=(HomeDisk)w.HomeDisks.Items[1];
            await w.OpenHomeDisk(pick);
            Need(requests.Count==1 && requests[0] is {Demo:false,Letter:'T',CheckSpace:false,ResourceStreams:false,
                Workspace:null,AllowPartial:false,CreateWorkspace:false,Images.Length:0} &&
                ReferenceEquals(requests[0].Device,other) && opened.SequenceEqual([@"T:\"]) &&
                w.Cards.Items.Count==1 && w.Notice.Text.Contains("资源管理器"),"automatic letter and exact verified root");
            await CenterSnap(w,"home-connected");
            w.RecoveryContrast(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(w.HomePanel.Background==SystemColors.WindowBrush && w.HomePrompt.Foreground==SystemColors.WindowTextBrush &&
                !w.HomeArt.IsVisible && w.FindDisks.Style==w.OpenSample.Style && w.Notice.Foreground==SystemColors.WindowTextBrush,
                "high-contrast home including notice and actions");
            await CenterSnap(w,"home-contrast");
            w.RecoveryContrast(false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(w.HomeArt.IsVisible && w.FindDisks.Style!=w.OpenSample.Style && w.HomeTitle.Text=="打开其他磁盘",
                "restore home palette and art");
            Need(w.HomeDisks.Items.Count==0 && ((DriveCard)w.Cards.Items[0]).Details.StartsWith("随行硬盘  ·  1 TB"),
                "acknowledged drive replaces chooser with correct size");
            await w.OpenHomeDisk(pick);
            Need(requests.Count==1 && opened.Count==1,"previous disk button invalid after connection");
            await w.FindHomeDisks();
            pick=(HomeDisk)w.HomeDisks.Items[1];
            Need(pick.Connected=='T' && pick.LocalEdit==Visibility.Collapsed &&
                pick.Opened?.SessionId==inventory[0].SessionId && pick.OpenLabel=="打开 T:","connected disk opens the verified letter");
            await w.OpenHomeDisk(pick);
            Need(requests.Count==1 && opened.Count==2,"same connection opens again without duplicate drive");
            var clean=inventory[0];
            Need(DriveCard.ReviewHint(clean)=="" && new DriveCard(clean,true).ShowWarning==Visibility.Collapsed,
                "clean drive not flagged");
            inventory[0]=clean with{DeniedDataRequests=317};
            await w.Reload();
            var denied=(DriveCard)w.Cards.Items[0];
            Need(denied.ShowWarning==Visibility.Visible && denied.Warning.Contains("预览或复制") &&
                denied.Warning.Contains("核对副本") && new DriveCard(denied.Status with{Warning="已有提示\n仍保留"},true).Warning.Contains("已有提示 仍保留") &&
                !denied.Warning.Contains("317") && !denied.Warning.Contains("损坏") &&
                !denied.Activity.Contains("可以查看") && denied.Technical.Contains("317") &&
                w.Notice.Text.Contains("校验复制") && !w.Notice.Text.Contains("317"),"denied requests kept distinct from file count, preserve existing warning");
            const string result="T: 已卸载。拔线前请从 Windows 安全移除设备。";
            string ended=DriveCenter.WithReadReminder(denied.Status,result);
            Need(ended.StartsWith("T: ") && ended.EndsWith(result[3..]) &&
                ended.Contains("保留原件") && ended.IndexOf("T:")==ended.LastIndexOf("T:") &&
                DriveCenter.WithReadReminder(clean,result)==result &&
                DriveCenter.WithReadReminder(denied.Status,"新镜像已核验。").EndsWith("新镜像已核验。"),
                "preserve detach and separate export messages alongside the reminder");
            await CenterSnap(w,"home-read-notice");
            var issue=clean with{Errors=1,DeniedDataRequests=7,OpenReadHandles=1};
            var busyCard=new DriveCard(issue,true);
            Need(busyCard.Activity.Contains("正在使用") && busyCard.Warning.Contains("异常") &&
                busyCard.Warning.Contains("保留原件") && !busyCard.Warning.Contains("损坏") &&
                DriveCard.ReviewHint(issue)==DriveCard.ReviewHint(issue with{DeniedDataRequests=0}),
                "open handles and error take priority over denied reads");
            inventory[0]=clean;
            await w.Reload();
            Need(((DriveCard)w.Cards.Items[0]).ShowWarning==Visibility.Collapsed &&
                !w.Notice.Text.Contains("校验复制") && requests.Count==1 && opened.Count==2,
                "warnings reflect the new inventory with no extra Explorer handoff");
            await w.FindHomeDisks();
            var original=inventory[0];
            pick=(HomeDisk)w.HomeDisks.Items[1];
            foreach(var mismatch in new[]{original with{HostPid=original.HostPid+1},original with{SourceKind="image"},
                original with{NeedsAttention=true},original with{VolumeName="同名盘"},original with{VolumeId=Guid.NewGuid()}})
            {
                inventory[0]=mismatch;
                await w.OpenHomeDisk(pick);
                Need(requests.Count==1 && opened.Count==2 && w.Notice.Text.Contains("发生变化"),"same id different connection held");
            }
            inventory[0]=original;
            changed=true;
            await w.OpenHomeDisk(pick);
            Need(opened.Count==2 && w.Notice.Text.Contains("已变化"),"changed Windows identity withheld");
            changed=false;
            letters=['T'];
            await w.OpenFromHome(new(){Demo=true});
            Need(requests.Count==1 && w.Notice.Text.Contains("没有空闲"),"no available letter");
            letters=['T','U'];
            late=true;
            await w.OpenFromHome(new(){Demo=true});
            Need(opened.Count==2 && requests.Count==2 && requests[1] is {Letter:'U',Demo:true,Workspace:null} &&
                w.Notice.Text.Contains("已连接") && w.Notice.Text.Contains("未打开") && w.Cards.Items.Count==2,
                "postcommit cancel retains visible drive without opening Explorer");
            late=false;
            inventory.Clear();
            stale=true;
            await w.OpenFromHome(new(){Images=[Path.Combine(Root,"scratch","not-opened.apfs")]});
            Need(opened.Count==2 && requests.Count==3 && w.Notice.Text.Contains("未自动打开"),"wrong session in inventory");
            found=new([],0);
            await w.FindHomeDisks();
            Need(w.HomeDisks.Items.Count==0 && w.HomeTitle.Text.Contains("没找到") && !w.ScanNote.IsVisible &&
                w.Notice.Text.StartsWith("本次查找") && w.Cards.Items.Count==1,
                "new scan clears prior rows without picking example");
            await CenterSnap(w,"home-no-disks");
            Click(w.ChangeView);
            Need(w.LocalChanges.IsChecked==true && w.LogName.Text.Contains("not-opened"),"no loss of advanced draft");
        }
        finally{w.Close();}
        Console.WriteLine("PASS  read warnings, request counts, active files, priority, clean refresh and retained advice");
        Console.WriteLine("PASS  home selection, automatic letters, verified Explorer handoff, identity changes and late cancel");
    }
}
