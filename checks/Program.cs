using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Export;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static readonly string Root=Path.GetFullPath("artifacts");
    static readonly string Screens=Path.Combine(Root,"screens");
    static MainWindow w=null!;
    static Application app=null!;
    static int result=1;
    [STAThread]
    public static int Main(string[] args)
    {
        if(args is ["--center-native",..])return CenterExternal.RunNative(args);
        if(args.Length>0 && args[0] is "--center-external" or "--center-read" or "--center-image")return CenterExternal.Run(args);
        try
        {
            if(args is ["--revision-dialog" or "--disk-revision-dialog" or "--copy-dialog" or "--disk-copy-dialog",var language,..])
                UiLanguage.Start(["--lang",language],System.Globalization.CultureInfo.InvariantCulture);
            Directory.CreateDirectory(Screens);
            app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
            if(args.Contains("--plain-wpf"))return PlainWpf();
            foreach(string name in new[]{"Design","Artwork"})
                app.Resources.MergedDictionaries.Add(new ResourceDictionary{
                    Source=new Uri($"/APFSReader;component/{name}.xaml",UriKind.Relative)});
            app.DispatcherUnhandledException+=(_,e)=>
            {
                Console.Error.WriteLine(e.Exception);e.Handled=true;result=1;app.Shutdown(1);
            };
            _=app.Dispatcher.BeginInvoke(async ()=>
            {
                try
                {
                    await Checks(args);
                    result=0;
                }
                catch(Exception ex){Console.Error.WriteLine(ex);}
                finally
                {
                    w?.Reader?.Dispose();
                    app.Shutdown(result);
                }
            });
            app.Run();
        }
        catch(Exception ex){Console.Error.WriteLine(ex);}
        return result;
    }
    static void Need(bool condition,string goal)
    {
        if(!condition)throw new InvalidOperationException(goal+" / "+w?.ModalTitle.Text+" "+w?.ToastText.Text);
    }
    static async Task Until(Func<bool> condition,string goal,int limit=10000)
    {
        var sw=Stopwatch.StartNew();
        while(!condition() && sw.ElapsedMilliseconds<limit)await Task.Delay(30);
        Need(condition(),goal);
    }
    static async Task SetSize(double width,double height)
    {
        w.Width=width;w.Height=height;
        w.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
    static async Task Snap(string name,double scale=1)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Task.Delay(90);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var element=w.LayoutRoot;
        element.UpdateLayout();
        int width=(int)Math.Ceiling(element.ActualWidth*scale);
        int height=(int)Math.Ceiling(element.ActualHeight*scale);
        var image=new RenderTargetBitmap(width,height,96*scale,96*scale,PixelFormats.Pbgra32);
        image.Render(element);
        var png=new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file=File.Create(Path.Combine(Screens,name+".png"));
        png.Save(file);
        Console.WriteLine($"{name,-16} {width} x {height}");
    }
    static void Click(Button button)
    {
        Need(button.IsEnabled,"disabled "+button.Name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    static async Task Dialog(string title,int limit=10000)
    {
        await Until(()=>w.Veil.IsVisible && w.ModalTitle.Text==title,title,limit);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
    static void Action(string name)
    {
        var b=w.ModalButtons.Children.OfType<Button>().Single(x=>x.Content?.ToString()==name);
        Click(b);
    }
    static async Task Checks(string[] args)
    {
        if(args is ["--copy-dialog" or "--disk-copy-dialog",..])
        {
            await CopyDialogChecks(args);
            return;
        }
        if(args is ["--disk-revision-dialog",..])
        {
            await DiskRevisionDialogChecks(args);
            return;
        }
        if(args is ["--revision-dialog",..])
        {
            await RevisionDialogChecks(args);
            return;
        }
        if(args is ["--history-ui",var root,var imageSha,var workSha,var editsSha,var step])
        {
            await HistoryChecks(root,imageSha,workSha,editsSha,step);
            return;
        }
        if(args is ["--recovery-ui",var fixture]){await RecoveryChecks(fixture);return;}
        if(args is ["--disk-dialog",..])
        {
            if(args.Length!=3)throw new ArgumentException("Expected a saved disk test ID and receipt SHA-256.");
            await DiskDialogs(args[1],args[2]);
            return;
        }
        if(args is ["--history-dialog",..])
        {
            if(args.Length!=3)throw new ArgumentException("Expected private continuation test directory and saved receipt SHA-256.");
            await HistoryDialogs(args[1],args[2]);
            return;
        }
        if(args is ["--resume-dialog",..])
        {
            if(args.Length!=3)throw new ArgumentException("Expected a private test directory name and retained SHA-256.");
            await ResumeDialogs(args[1],args[2]);
            return;
        }
        if(args is ["--device-workspace-dialog"]){await DeviceDialogChecks();return;}
        if(args is ["--live-home"]){await CenterExternal.LiveHome();return;}
        if(args is ["--local-drive-ui"]){await LocalDriveWindows();return;}
        if(args is ["--english-setup"]){await EnglishSetup();return;}
        if(args is ["--english-browser"]){await EnglishBrowser();return;}
        if(args is ["--english-home"]){await EnglishHome();return;}
        if(args is ["--offline-start"]){await OfflineStart();return;}
        if(args is ["--desktop-navigation"]){await DesktopNavigation();return;}
        if(args is ["--new-volume-dialog"]){await NewVolumeDialogs();return;}
        if(args is ["--new-volume-modal"]){await NewVolumeDialogs(modal:true);return;}
        if(args.Contains("--icon")){Icon();return;}
        w=new MainWindow{ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-32000,Top=-32000};
        w.Show();
        await SetSize(1190,786);
        if(args.Contains("--drive-center")){w.ShowDevices([]);await CenterLayout();return;}
        if(args is ["--image-dialog",..]){w.ShowDevices([]);await ImageDialogs(args);return;}
        if(args.Contains("--space-budget-only")){w.ShowDevices([]);await SpaceBudgetChecks();return;}
        if(args.Contains("--index-allocation-only")){w.ShowDevices([]);await IndexAllocationWorkflow();return;}
        if(args.Contains("--coverage-stress")){await CoverageScaleWorkflow();return;}
        if(args.Contains("--latency")){await Latency();return;}
        if(args.Contains("--denial-only")){w.ShowDevices([]);await DeniedStatus();return;}
        if(args.Contains("--resource-ui-only"))
        {
            w.ShowDevices([]);
            bool mount=!args.Contains("--render-only");
            await ResourceWorkflow(mount);
            await w.OpenImageAsync(Path.Combine(AppContext.BaseDirectory,"Demo.apfs"));await w.PendingListing;
            await CompareToFirst();
            var panel=w.Differences;
            panel.Entries.SelectedItem=panel.Entries.Items.Cast<VersionPanel.Line>().Single(l=>l.Item.Reference?.ObjectId==42);
            await PairDialogs(mount);
            return;
        }
        if(args.Contains("--folder-choice-only")){await ReviewFolderChoice(false);return;}
        if(args.Contains("--unmount-review-only")){await UnmountReviewWorkflow();return;}
        if(args.Contains("--coverage-only") || args.Contains("--source-choices-only"))
        {
            w.ShowDevices([]);
            await w.OpenImageAsync(Path.Combine(AppContext.BaseDirectory,"Demo.apfs"));await w.PendingListing;
            if(args.Contains("--coverage-only"))await CoverageWorkflow();
            else await SourceChoiceWorkflow();
            return;
        }
        if(args.Contains("--batch-only"))
        {
            w.ShowDevices([]);
            await w.OpenImageAsync(Path.Combine(AppContext.BaseDirectory,"Demo.apfs"));await w.PendingListing;
            await BatchWorkflow();
            return;
        }
        if(args.Contains("--contrast-only"))
        {
            // A missing input otherwise opens an invisible error dialog
            // and prevents the unattended check from ever finishing.
            foreach(string sample in new[]{"Metadata.apfs","CrowdedVersions.apfs"})
                Need(File.Exists(Path.Combine(Root,"sample",sample)),"Missing synthetic contrast fixture "+sample);
            await ContrastChecks();return;
        }
        if(args.Contains("--helper-only")){await HelperUiChecks();return;}
        if(args.Contains("--device-choice-only")){await DeviceChoiceChecks();await DiscoveryExplanationChecks();return;}
        if(args.Contains("--help-only")){w.ShowDevices([]);await HelpChecks();return;}
        if(args.Contains("--identity-only")){w.ShowDevices([]);await IdentityWorkflow(!args.Contains("--render-only"));return;}
        if(args.Contains("--thumbnail-only")){w.ShowDevices([]);await MediaWorkflow();return;}
        if(args.Contains("--thumbnail-core-only")){await ShellThumbnailChecks();await MediaFailureChecks();return;}
        if(args.Contains("--explorer-selection-only")){await ExplorerSelectionChecks();return;}
        if(args.Contains("--path-copy-only")){await PathCopyChecks();return;}
        if(args.Contains("--path-display-only")){w.ShowDevices([]);await PathDisplayWorkflow();return;}
        if(args.Contains("--address-only")){w.ShowDevices([]);await AddressChecks();return;}
        if(args.Contains("--browse-return-only")){w.ShowDevices([]);await BrowseReturnChecks();return;}
        if(args.Contains("--browse-only")){await BrowseChecks();await BrowseReturnChecks();return;}
        if(args.Contains("--transfer-only")){w.ShowDevices([]);await TransferView();return;}
        if(args.Contains("--tags-only")){w.ShowDevices([]);await TagWorkflow();return;}
        if(args.Contains("--metadata-only"))
        {
            w.ShowDevices([]);
            await MetadataWorkflow();
            return;
        }
        if(args.Contains("--index-return-only")){w.ShowDevices([]);await IndexReturnChecks();return;}
        if(args.Contains("--index-only"))
        {
            w.ShowDevices([]);
            await Snap("index-home");
            await Smallest("index-home",w.OpenIndexButton,w.BundleButton,w.ImageTile,w.DemoButton);
            await IndexStartup();
            await IndexReturnChecks();
            await IndexLarge();
            await w.OpenImageAsync(Path.Combine(AppContext.BaseDirectory,"Demo.apfs"));await w.PendingListing;
            await IndexWorkflow();
            return;
        }
        if(args.Contains("--segments-only")){w.ShowDevices([]);await SegmentWorkflow();return;}
        if(args.Contains("--sparse-only"))
        {
            w.ShowDevices([]);
            await Snap("home-sparse");
            await Smallest("home-sparse",w.ImageTile,w.DemoButton,w.BundleButton);
            await SparseWorkflow();
            return;
        }
        if(args.Contains("--local-only"))
        {
            w.ShowDevices([]);
            await w.OpenImageAsync(Path.Combine(AppContext.BaseDirectory,"Demo.apfs"));await w.PendingListing;
            await LocalDialogs(true);
            await SpaceWorkflow(false);
            Need(w.Local.Current==null,"clear stale local plan after allocation check");
            return;
        }
        await BrowseChecks();
        await BrowseReturnChecks();
        await ShellThumbnailChecks();
        await MediaFailureChecks();
        await ExplorerSelectionChecks();
        await PathCopyChecks();
        await IdentityWorkflow(!args.Contains("--render-only"));
        await ContrastChecks();
        await IndexStartup();
        await IndexReturnChecks();
        await IndexLarge();
        await AddressChecks();
        await PathDisplayWorkflow();
        await TagWorkflow();
        await TransferView();
        await MetadataWorkflow();
        var target=new Target(7,2,"Archive SSD","USB",512,2_000_000_000_000,1048576,1_999_000_000_000,
            new("790378e9-b4df-4689-98de-52f29002c3d8"),new("f4238364-2580-46b8-b0a5-bb9997672f02"));
        w.ShowDevices([target]);
        await Snap("home");
        await Snap("home-150",1.5);
        Need(w.OpenDevice.IsEnabled,"sole disk selected");
        Click(w.DeviceInfo);await Dialog("设备详情");await Snap("device-info");Action("关闭");
        var second=target with{DiskNumber=8,DiskId=Guid.NewGuid(),PartitionId=Guid.NewGuid()};
        w.ShowDevices([second,target]);
        Need(w.OpenDevice.IsEnabled && w.DeviceSpecs.Text.Contains("磁盘 7"),"stable selection after reorder");
        w.ShowDevices([second]);
        Need(!w.OpenDevice.IsEnabled && !w.OpenDevice.IsVisible,"no silent switch");
        w.ShowDevices([]);
        w.ShowDevices([second,target]);
        Need(!w.OpenDevice.IsEnabled && w.DeviceBadge.Text=="等待选择","no silent switch after reconnect");
        await Snap("device-choice");
        Click((Button)w.Devices.Children[0]);
        Need(w.OpenDevice.IsEnabled && w.DeviceSpecs.Text.Contains("磁盘 8"),"manual device choice");
        w.ShowDevices([second,second with{DiskNumber=9}]);
        Need(!w.OpenDevice.IsEnabled && w.DeviceBadge.Text.Contains("重复"),"clone ambiguity");
        await Snap("device-clone");
        w.ShowDevices([second]);
        Need(!w.OpenDevice.IsEnabled,"explicit choice after removing a clone");
        Click((Button)w.Devices.Children[0]);
        w.ShowDevices([second with{DiskNumber=9}]);
        Need(!w.OpenDevice.IsEnabled,"do not follow a renumbered drive");
        Click((Button)w.Devices.Children[0]);
        Need(w.OpenDevice.IsEnabled && w.DeviceSpecs.Text.Contains("磁盘 9"),"manual reselect");
        Console.WriteLine("PASS  model collision, inventory reorder, clone and reconnect selection.");
        await DeviceChoiceChecks();
        await DiscoveryExplanationChecks();
        await HelperUiChecks();
        await UnmountReviewWorkflow();
        await CompactHome(target);
        await SetSize(934,621);await Snap("no-disk");
        await HelpChecks();
        await SetSize(1190,786);
        await w.OpenImageAsync(Path.Combine(AppContext.BaseDirectory,"Demo.apfs"));
        await w.PendingListing;
        Need(w.Current?.Stats.ReadableFiles==11 && w.Listing.Items.Count==4,"open demo");
        await Snap("browse");
        await SourceChoiceWorkflow();
        await IndexWorkflow();
        await Timeline(!args.Contains("--render-only"));
        await LocalDialogs(!args.Contains("--render-only"));
        await SpaceWorkflow(false);
        Need(w.Local.Current==null,"clear stale local plan after allocation check");
        await ReviewChecks(!args.Contains("--render-only"));
        await ProgressAndCancel();
        var cat=w.Current!;
        await Navigation();
        await w.Go(cat.Find("读取测试")!);
        Need(w.Listing.Items.Count==4,"nested");
        w.Listing.SelectedIndex=0;
        await Snap("selected");
        Click(w.DetailsButton);
        await Dialog("文件详情");
        await Snap("details");
        Action("计算哈希");
        await Dialog("两次读取一致");
        var children=w.ModalContent.Children.OfType<Border>().Select(x=>x.Child).ToArray();
        var comparison=children.OfType<TextBox>().Single(b=>!b.IsReadOnly);
        var value=children.OfType<TextBox>().Single(b=>b.IsReadOnly);
        var verdict=children.OfType<TextBlock>().Single();
        Need(value.Text==cat.ComputeHash(cat.Find("读取测试/内联压缩.txt")!) && verdict.Text.Contains("两遍读取"),"current digest");
        await Snap("hash");
        comparison.Text="\r\n"+value.Text.ToUpperInvariant()+" ";
        Need(verdict.Text.Contains("SHA-256 一致") && w.ModalTitle.Text=="与提供的摘要一致","match comparison");
        await Snap("hash-approved");
        comparison.Text+=value.Text;
        Need(verdict.Text.Contains("格式有误"),"no truncation to a valid prefix");
        comparison.Text=new string('0',64);
        Need(verdict.Text.Contains("SHA-256 不同") && w.ModalTitle.Text=="与提供的摘要不同" &&
            !cat.Faulted,"external mismatch is not a live read failure");
        await SetSize(934,621);
        await Snap("hash-different-small");
        await Smallest("hash",w.ModalButtons,w.DialogViewport,w.Dismiss);
        var paste=new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText,new string('0',4097)),
            false,DataFormats.UnicodeText);
        comparison.RaiseEvent(paste);
        Need(paste.CommandCancelled && comparison.Text.Length>0 && verdict.Text.Contains("格式有误") &&
            !w.Notification.IsVisible,"oversized paste cannot become an unpinned check");
        Action("关闭");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await SetSize(1190,786);
        w.BrowseScope.SelectedIndex=1;
        w.Search.Text="海岸";
        await w.PendingListing;
        Need(w.Listing.Items.Count==1,"search");
        await SetSize(934,621);
        await Snap("search-small");
        await CompactBrowser("search");
        w.Search.Clear();
        await w.PendingListing;
        w.TypeFilter.SelectedIndex=4;
        await w.PendingListing;
        Need(w.Listing.Items.Count==9,"document filter");
        w.TypeFilter.SelectedIndex=0;
        await w.PendingListing;
        await Snap("small");
        Need(w.DeviceScroll.ScrollableHeight==0,"compact sidebar fits normal workflow");
        await Snap("small-200",2);
        w.ShowDevices(Enumerable.Range(1,9).Select(n=>target with{DiskNumber=n,DiskId=Guid.NewGuid(),PartitionId=Guid.NewGuid()}).ToList());
        await CompactBrowser("browse");
        w.ShowDevices([]);
        if(!args.Contains("--render-only"))
        {
            string letter=(string)w.LetterChoice.SelectedItem;
            Click(w.AttachButton);
            await Until(()=>w.MountedPanel.IsVisible && !w.Veil.IsVisible,"attach through UI");
            Need(File.ReadAllText(letter+@"\欢迎使用.txt").Contains("示例卷"),"mounted demo");
            await Snap("mounted");
            await CompactBrowser("mounted");
            var unmount=w.MountedPanel.Children.OfType<Button>().First();
            Click(unmount);
            await Dialog("卸载 "+letter);
            Action("卸载");
            await Until(()=>w.MountPanel.IsVisible && !w.Veil.IsVisible && DriveLetters.Free(letter[0]),"drive release");
            var dest=Path.Combine(Root,"window-copy");Directory.CreateDirectory(dest);
            var task=w.ExecuteCopy(w.Reader!.Plan([cat.Root]),dest);
            await Until(()=>task.IsCompleted || w.Veil.IsVisible && w.ModalTitle.Text=="所选文件已复制并核对",
                "copy UI did not finish",30000);
            if(task.IsCompleted)await task;
            await Dialog("所选文件已复制并核对",3000);
            await Snap("copy-result");
            Action("关闭");var copy=await task;
            var check=w.ReviewBatch(copy.Folder);
            await Dialog("复核副本");await Snap("audit-start");
            Action("开始复核");await Dialog("副本与记录一致");await Snap("audit-done");
            Action("关闭");await check;
            var previous=w.CompareBatch(w.Reader!.Plan([cat.Root]),copy.Folder);
            await Dialog("核对并补拷");await Snap("supplement-start");
            Action("开始核对");await Dialog("所选项目与旧副本一致");await Snap("supplement-same");
            Action("关闭");Need(await previous==null,"no repeat copy");
            var one=VerifiedCopy.Run(w.Reader.Plan([cat.Find("欢迎使用.txt")!]),dest);
            var missing=w.CompareBatch(w.Reader.Plan([cat.Root]),one.Folder);
            await Dialog("核对并补拷");Action("开始核对");
            await Dialog("补拷范围");await Snap("supplement-plan");Action("仅核对");
            Need(await missing==null,"compare without filing a new batch");
            var choose=w.CompareBatch(w.Reader.Plan([cat.Root]),one.Folder);
            await Dialog("核对并补拷");Action("开始核对");await Dialog("补拷范围");Action("选择补拷位置");
            var remaining=await choose;
            Need(remaining is {Files:10,Folders:4,Comparison.MatchedFiles:1},"correct subset");
            var supplement=w.ExecuteCopy(remaining!,dest);
            await Dialog("本次补拷已核对",30000);Action("关闭");
            var patch=await supplement;
            Need(patch.Complete && patch.VerifiedFiles==10 && patch.VerifiedBytes+one.VerifiedBytes==copy.VerifiedBytes,
                "actual supplement payload");
            var review=w.ReviewBatch(patch.Folder);await Dialog("复核副本");Action("开始复核");
            await Dialog("补拷副本与本批记录一致");Action("关闭");await review;
            Console.WriteLine("PASS  complete comparison, preview without copying and supplementary archive");
            await BatchWorkflow();
            await CoverageWorkflow();
        }
        await SetSize(1190,786);
        await Partitions();
        Need(w.Review.Current==null && !w.Review.IsVisible,"discard results when changing catalogs");
        await Density();
        await GuardedHistory();
        await ImageWorkflow();
        await SegmentWorkflow();
        await SparseWorkflow();
        await w.OpenImageAsync(Path.Combine(Root,"sample","Gaps.apfs"));await w.PendingListing;
        Need(w.Current!.Stats.LocatedBranches==1 && w.AlertText.Text.Contains("有缺口"),"volume gap alert");
        w.BrowseScope.SelectedIndex=1;
        w.TypeFilter.SelectedIndex=(int)TypeFilterKind.Gaps;await w.PendingListing;
        Need(w.Listing.Items.Count==1 && ((FileRow)w.Listing.Items[0]).Entry.Name=="相片","affected folder filter");
        w.Listing.SelectedIndex=0;
        await Snap("gap-affected");
        InputKey(w.Listing,Key.Enter);await w.PendingListing;
        Need(w.Listing.Items.Count==2 && w.AlertText.Text.Contains("13 项") && w.AlertText.Text.Contains("列出 2 项"),"folder gap counts");
        await Smallest("gap",w.AlertText,w.Listing,w.ReviewButton,w.CloseSource);
        await w.Go(w.Current.Root);
        Need(!w.AlertText.Text.Contains("13 项"),"return to volume alert");
        await IndependentChecks(!args.Contains("--render-only"));
        await VolumeDetails(false);
        await IndexAllocationWorkflow();
        await w.OpenImageAsync(Path.Combine(Root,"sample","AllocationConflicts.apfs"));await w.PendingListing;
        await SpaceWorkflow(true);
        await w.OpenImageAsync(Path.Combine(Root,"sample","Adversarial.apfs"));await w.PendingListing;
        Need(w.TypeFilter.Items.Count==(int)TypeFilterKind.Conflicts && !w.TypeFilter.Items.Contains("分配冲突") &&
            w.TypeFilter.SelectedIndex==0,"discard previous volume conflict filter");
        w.BrowseScope.SelectedIndex=1;
        w.TypeFilter.SelectedIndex=6;
        await w.PendingListing;
        Need(w.Listing.Items.Count==8,"error-only search");
        await Snap("partial");
        await CompactBrowser("partial");
        var last=w.Current;
        var bad=w.OpenImageAsync(Path.Combine(Root,"fixtures","corrupt.img"));
        await Dialog("这是历史检查点");
        await Snap("fallback");
        Action("取消");await bad;
        Need(w.Current==last,"cancel checkpoint preview keeps previous view");
        bad=w.OpenImageAsync(Path.Combine(Root,"fixtures","corrupt.img"));
        await Dialog("这是历史检查点");
        Action("浏览历史目录");await bad;await w.PendingListing;
        Need(w.Current?.Historical==true && w.Current.Volume.Xid<=302,"explicit historical fallback");
        await Snap("history");
        await CompactBrowser("history");
        if(!args.Contains("--render-only"))await DeniedStatus();
        await ResourceWorkflow(!args.Contains("--render-only"));
        await VolumeDetails(true);
        var fork=w.Current!.Find("dir/resourcefork")!;
        var item=w.Details(fork);
        await Dialog("文件详情");await Snap("resource");
        Action("计算哈希");await Dialog("选择要核对的数据");
        Action("资源分支");await Dialog("两次读取一致");
        var blob=w.ModalContent.Children.OfType<Border>().Select(x=>x.Child).OfType<TextBox>().Single(t=>t.IsReadOnly);
        Need(blob.Text==w.Current!.ComputeHash(fork,attribute:fork.Resource),"independently selected fork digest");
        Action("关闭");await item;
        item=w.Details(fork);
        await Dialog("文件详情");Action("校验复制…");
        await Dialog("检查复制范围");await Snap("scope");Action("取消");await item;
        await w.OpenImageAsync(Path.Combine(Root,"fixtures","snapshot.img"));await w.PendingListing;
        Need(w.Current?.Stats.ReadableFiles==1027,"real APFS");
        await Snap("snapshot-volume");
        Click(w.VersionButton);await Dialog("选择容器检查点");
        Action("继续");await Dialog("选择卷状态");
        Action("查看快照");await Dialog("选择卷快照");
        await Snap("snap-picker");
        var query=w.ModalContent.Children.OfType<Border>().Select(x=>x.Child).OfType<TextBox>().Single();
        var snapshotChoice=w.ModalContent.Children.OfType<ComboBox>().Single();
        var confirm=w.ModalButtons.Children.OfType<Button>().Last();
        query.Text="no snapshot has this name";
        Need(!snapshotChoice.IsEnabled && !confirm.IsEnabled && snapshotChoice.SelectedIndex==-1,"no stale snapshot on empty filter");
        query.Text="snapshot 317";
        Need(snapshotChoice.IsEnabled && confirm.IsEnabled && snapshotChoice.Items.Count==1,"filtered choices");
        await Snap("snap-filter");
        await Smallest("snap",w.ModalButtons,w.DialogViewport,w.Dismiss);
        Action("读取快照");
        await Until(()=>w.Current?.Snapshot!=null && !w.Veil.IsVisible,"snapshot selected",20000);
        await w.PendingListing;
        Need(w.Current!.Snapshot!.Name=="Snapshot 317" && w.Current.Find("file")?.Readable==true,"filtered snapshot identity");
        await Snap("snapshot-active");
        await DiffSnapshots();
        w.BrowseScope.SelectedIndex=1;
        w.Search.Text="file";
        Need(!w.Current!.ConfirmReads(new string('0',64),new string('1',64)),"synthetic read disagreement");
        await Until(()=>w.Listing.Items.Count==0 && !w.AttachButton.IsEnabled && w.Alert.IsVisible,
            "stop showing stale entries after a session failure");
        await w.PendingListing;
        Need(!w.CopyButton.IsEnabled && !w.VersionButton.IsEnabled && !w.DetailsButton.IsEnabled &&
            !w.Search.IsEnabled && !w.TypeFilter.IsEnabled && w.AlertText.Text.Contains("SHA-256"),"stale commands disabled");
        Click(w.DiffButton);
        Need(w.Differences.IsVisible && !w.Differences.ChangeButton.IsEnabled && !w.Differences.HashButton.IsEnabled &&
            w.Differences.StateTitle.Text=="已停止读取","offline previous comparison cannot trigger reads");
        Click(w.Differences.BackButton);
        await Snap("disconnected");
        await CompactBrowser("disconnected");
        if(!args.Contains("--render-only"))
        {
            await w.OpenImageAsync(Path.Combine(AppContext.BaseDirectory,"Demo.apfs"));
            await w.PendingListing;
            string letter=(string)w.LetterChoice.SelectedItem;
            Click(w.AttachButton);
            await Until(()=>w.MountedPanel.IsVisible && !w.Veil.IsVisible,"attach before closing");
            await SpaceWhileMounted();
            w.Close();await Dialog("卸载 "+letter);Action("返回");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(w.IsVisible && w.Reader!.Mount!.IsMounted && File.Exists(letter+@"\欢迎使用.txt"),"cancel close retains mount");
            w.Close();await Dialog("卸载 "+letter);Action("卸载");
            await Until(()=>!w.IsVisible && w.Reader==null && DriveLetters.Free(letter[0]),"close while mounted releases drive");
            Console.WriteLine("PASS  cancel and confirm while mounted");
        }
        else
        w.Close();
        await Until(()=>!w.IsVisible && w.Reader==null,"normal window close");
        Console.WriteLine("PASS  desktop workflows and graceful window close");
    }
}
