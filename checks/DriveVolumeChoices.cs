using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task HomeVolumeChecks()
    {
        var a=new ReadOnlyVolume(1,Guid.NewGuid(),20,800_000_000_000,Guid.NewGuid(),20,"拾光档案",12799,460,VolumeRestriction.None);
        var b=a with{Volume=Guid.NewGuid(),Name="海边相册",Files=3311,Folders=99};
        var unready=a with{Volume=Guid.NewGuid(),Name="Mac 系统",Restriction=VolumeRestriction.Sealed};
        var locked=a with{Volume=Guid.NewGuid(),Name="工作资料",Restriction=VolumeRestriction.Encrypted};
        var rows=HomeVolume.Describe([a with{Name="同名\n相册"},b with{Name="同名 相册"}]);
        Need(rows[0].Title=="同名 相册" && rows[1].Summary.Contains("同名卷") && rows[0].Summary!=rows[1].Summary,
            "disambiguate equal display names without using the text as identity");
        ReadOnlyVolume[] offer=[a,b,unready,locked];
        var connected=new List<DriveStatus>();
        var revealed=new List<string>();
        List<int> chosen=[];
        int requests=0;
        var ops=new DriveHomeOperations(_=>throw new Exception("probe not requested"),
            (request,cancel,progress,choose)=>Task.Run(async ()=>
            {
                requests++;
                int index=await choose(offer,cancel)??throw new OperationCanceledException(cancel);
                cancel.ThrowIfCancellationRequested();
                var item=offer[index];
                chosen.Add(index);
                var status=new DriveStatus
                {
                    Letter=request.Letter!.Value,HostPid=11339,SessionId=Guid.NewGuid(),StartedUtc=DateTimeOffset.UtcNow,
                    SourceKind="image",SourceName=Path.GetFileName(request.Images.Single()),
                    VolumeId=item.Volume,ContainerId=item.Container,VolumeName=item.Name,VolumeSerialNumber=9100,
                    VolumeXid=item.Version,Checkpoint=item.Checkpoint,Partition=item.Partition,Capacity=item.Capacity
                };
                connected.Add(status);
                return status;
            },cancel),(s,_)=>Task.FromResult(s),revealed.Add);
        var win=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>(connected.ToArray()),letters:()=>['T','U'])
        {
            HomeOps=ops,ShowActivated=false,ShowInTaskbar=false,Opacity=0,
            WindowStartupLocation=WindowStartupLocation.Manual,Left=-32000,Top=-32000
        };
        win.EnableBrowser(()=>throw new Exception("unexpected navigation"));
        win.ShowHome(true);
        var image=new DriveRequest{Images=[Path.Combine(Root,"scratch","not-opened-multiple.apfs")]};
        static IEnumerable<Button> All(DependencyObject parent)
        {
            for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
            {
                var child=VisualTreeHelper.GetChild(parent,i);
                if(child is Button button)yield return button;
                foreach(var deeper in All(child))yield return deeper;
            }
        }
        Button Row(int i)=>All(win.VolumeRows).Single(c=>AutomationProperties.GetAutomationId(c)=="OpenVolume"+i);
        async Task Show()
        {
            await Until(()=>win.Volumes.IsVisible && win.VolumeRows.Items.Count==offer.Length,"volume chooser");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            win.UpdateLayout();
            Need(!win.Actions.IsEnabled && win.Cancel.IsEnabled && !win.ExploreFiles.IsEnabled &&
                !win.ChangeView.IsEnabled && !win.FindDisks.IsVisible && !win.Scroll.IsVisible && !win.Busy.IsVisible,
                "only volume choices and cancellation available");
        }
        try
        {
            win.Show();
            await Until(()=>win.Actions.IsEnabled && win.Empty.IsVisible,"initial inventory");
            var one=win.OpenFromHome(image);
            await Show();
            Need(!one.IsCompleted && chosen.Count==0 && Row(0).IsEnabled && Row(1).IsEnabled &&
                !Row(2).IsEnabled && !Row(3).IsEnabled && AutomationProperties.GetName(Row(1)).Contains(b.Name) &&
                AutomationProperties.GetName(Row(3)).Contains("已加密"),"multi-volume consent and availability");
            var previous=Row(0);
            await CenterSnap(win,"home-volumes");
            Click(win.Cancel);
            await one;
            Need(!win.Volumes.IsVisible && win.Actions.IsEnabled && connected.Count==0 && win.Notice.Text.Contains("已取消"),
                "cancel did not publish");
            var next=win.OpenFromHome(image);
            await Show();
            previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Row(3).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(chosen.Count==0 && !next.IsCompleted,"previous or unavailable button cannot choose");
            var second=Row(1);
            Click(second);
            second.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await next;
            Need(chosen.SequenceEqual([1]) && connected.Single().VolumeId==b.Volume &&
                revealed.SequenceEqual([@"T:\"]) && !win.Volumes.IsVisible && win.Cards.Items.Count==1,
                "chosen second row opened exactly once");
            offer=[a];
            await win.OpenFromHome(new(){Images=[Path.Combine(Root,"scratch","not-opened-single.apfs")]});
            Need(chosen.SequenceEqual([1,0]) && revealed.SequenceEqual([@"T:\",@"U:\"]) &&
                win.Cards.Items.Count==2 && requests==3 && !win.Volumes.IsVisible,"single volume needs no extra click");
            connected.Clear();
            offer=[unready,locked];
            var none=win.OpenFromHome(new(){Images=[Path.Combine(Root,"scratch","not-opened-unavailable.apfs")]});
            await Show();
            Need(!Row(0).IsEnabled && !Row(1).IsEnabled && win.VolumePrompt.Text.Contains("都无法打开"),
                "unavailable volumes clearly explained");
            win.Close();
            await none;
            await Until(()=>!win.IsVisible,"close cancels outstanding choice");
            Need(connected.Count==0 && revealed.Count==2 && requests==4,"no late volume opened");
        }
        finally{if(win.IsVisible)win.Close();}
        Console.WriteLine("PASS  WPF named selection, no auto-pick of a second volume, unavailable, cancel, close and retry");
    }
}
