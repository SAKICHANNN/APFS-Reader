using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task CenterLayout()
    {
        Need(w.DrivesButton.IsVisible && w.DrivesButton.IsEnabled,"盘符管理入口");
        await Snap("drive-dashboard");
        using var source=Session.Demo();
        var view=source.Inspect(source.Layout.Single());
        var cat=source.Read(view.Selection.Volumes.Single());
        var choice=DriveCenter.Capture(source);
        Need(choice.Request is {Demo:true,Partition:1,Volume:not null,Checkpoint:20,ExpectedVolumeXid:20,ExpectedContainer:not null} &&
             choice.Request.Volume==cat.Volume.Uuid && !choice.Review,"绑定当前选择");
        var first=new DriveStatus
        {
            SessionId=Guid.NewGuid(),Letter='T',HostPid=101,StartedUtc=DateTimeOffset.UtcNow,
            SourceName="内置示例",SourceKind="demo",VolumeName=cat.Volume.Name,VolumeId=cat.Volume.Uuid,
            ContainerId=view.Container.Uuid,VolumeSerialNumber=1024,Partition=1,Checkpoint=20,VolumeXid=20,
            Capacity=view.Container.Capacity,FreeBytes=cat.ExplorerFreeBytes,Reads=8,BytesRead=15138,
            LastReadAgo=TimeSpan.FromSeconds(4)
        };
        var older=first with{SessionId=Guid.NewGuid(),Letter='U',HostPid=103,Checkpoint=16,VolumeXid=16,VolumeSerialNumber=1025,
            NeedsAttention=true,ResourceStreams=true,OpenReadHandles=1,VolumeName="历史目录 · "+new string('卷',80),
            Warning="该目录来自旧检查点。原有数据块可能已被复用，文件内容可能与当时不同。"};
        DriveStatus[] state=[];
        var center=new DriveCenter(choice,list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>(state))
        {
            ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-32000,Top=-32000,Width=875,Height=680
        };
        try
        {
            center.Show();
            await Until(()=>center.Actions.IsEnabled && center.Empty.IsVisible,"空白列表");
            Need(center.Cards.Items.Count==0 && ReferenceEquals(center.Sources.SelectedItem,choice) && center.Sources.ActualWidth>230,
                "空盘符列表和内置来源");
            await CenterSnap(center,"drive-center-empty");
            DriveIssue[] issues=[new('U',"模拟慢卷")];
            center.ShowInventory([],issues);
            Need(!center.Empty.IsVisible && center.InventoryWarning.IsVisible &&
                center.InventoryWarning.Text.Contains("U:") && center.Cards.Items.Count==0,"超时不能伪装为空列表");
            center.ShowInventory([first],issues);
            Need(!center.Empty.IsVisible && center.InventoryWarning.IsVisible &&
                center.Cards.Items.Count==1 && ((DriveCard)center.Cards.Items[0]).Status==first,
                "慢卷不影响已核实盘符");
            await CenterSnap(center,"drive-center-partial");
            DriveIssue saving=new('V',"private details"){Saving=true};
            center.ShowInventory([],[saving]);
            Need(!center.Empty.IsVisible && center.InventoryWarning.IsVisible &&
                center.InventoryWarning.Text.Contains("V: 正在保存") && !center.InventoryWarning.Text.Contains("private") &&
                center.Cards.Items.Count==0,"正在复核不能显示为空闲或允许卸载");
            center.ShowInventory([first],[saving,..issues]);
            Need(center.InventoryWarning.Text.Contains("V: 正在保存") &&
                center.InventoryWarning.Text.Contains("U: 暂时无法核实") && center.Cards.Items.Count==1 &&
                ((DriveCard)center.Cards.Items[0]).Status==first,"保存中和通信故障分别提示");
            await CenterSnap(center,"drive-center-saving");
            state=[first];
            await center.Reload();
            Need(!center.Empty.IsVisible && !center.InventoryWarning.IsVisible && center.Cards.Items.Count==1,"已连接盘符");
            await CenterSnap(center,"drive-center");
            center.LocalChanges.IsChecked=true;
            Need(center.LocalSetup.IsVisible && !center.Connect.IsEnabled && !center.Streams.IsEnabled &&
                center.ReviewSpace.IsChecked==true && !center.ReviewSpace.IsEnabled,"编辑模式先选工作区并固定分配核查");
            center.SelectLog(Path.Combine(Root,"scratch","仅用于展示.apfswork"),true);
            Need(center.LogName.Text.Contains("新建") && center.Connect.Content.ToString()=="挂载工作区",
                "明确标记新建文件");
            state=[first with {ReadOnly=false,WorkspaceName="仅用于展示.apfswork",WorkspaceGeneration=40,
                WorkspaceBytes=618496,BytesWritten=31264,WorkspaceFreeBytes=1024L*1024*1024}];
            await center.Reload();
            Need(!center.LogActions.IsVisible,"新文件无维护操作");
            await CenterSnap(center,"drive-center-workspace");
            center.SelectLog(Path.Combine(Root,"scratch","此前的工作区.apfswork"),false);
            Need(center.LogActions.IsVisible && center.CheckLog.IsEnabled && center.CompactLog.IsEnabled,
                "已有文件提供离线校验和压实另存");
            await CenterSnap(center,"drive-center-maintain");
            center.LocalChanges.IsChecked=false;
            Need(!center.LocalSetup.IsVisible && center.LogName.ToolTip==null &&
                center.Connect.Content.ToString()=="只读挂载","只读模式不保留工作区路径");
            state=[first,older];
            center.Height=490;center.Width=710;
            await center.Reload();
            Need(center.Cards.Items.Count==2 && center.Cards.Items[1] is DriveCard {Mode:"只读",ShowWarning:Visibility.Visible} &&
                center.Actions.IsEnabled,"两个独立卷");
            await CenterSnap(center,"drive-center-compact");
            Need(center.Scroll.ScrollableWidth==0 && center.Sources.ActualWidth>=200 && center.Connect.ActualWidth>75,
                "紧凑窗口的来源和挂载按钮");
            center.Scroll.ScrollToBottom();
            await CenterSnap(center,"drive-center-warning");
            var hist=source.Inspect(source.Layout.Single(),16);
            source.Read(hist.Selection.Volumes.Single());
            var restricted=DriveCenter.Capture(source);
            Need(restricted.Review && restricted.Request.Checkpoint==16 && !restricted.Request.AllowPartial,
                "旧版本没有自动同意挂载");
            center.Sources.ItemsSource=new[]{restricted,choice};
            center.Sources.SelectedIndex=0;
            Need(!center.Connect.IsEnabled && !center.LocalChanges.IsEnabled && center.AllowRisk.IsVisible && center.AllowRisk.IsChecked!=true,
                "切换到旧版须先检查");
            center.AllowRisk.IsChecked=true;
            center.Sources.SelectedIndex=1;
            Need(center.AllowRisk.IsChecked!=true && !center.AllowRisk.IsVisible,"切换选择不继承同意");
        }
        finally{center.Close();}
        Console.WriteLine("PASS  rendered drive center sizes, pinned view, explicit history acknowledgement and reset");
    }

    static async Task CenterSnap(Window center,string name)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var root=(FrameworkElement)center.Content;
        root.UpdateLayout();
        int width=(int)Math.Ceiling(root.ActualWidth),height=(int)Math.Ceiling(root.ActualHeight);
        var image=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
        image.Render(root);
        var png=new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file=File.Create(Path.Combine(Screens,name+".png"));
        png.Save(file);
        Console.WriteLine($"{name,-16} {width} x {height}");
    }
}
