using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
using Microsoft.Win32;
namespace Apfs.Desktop;

public partial class MainWindow
{
    void SetupLocal()
    {
        Local.BackButton.Click+=(_,_)=>CloseLocal();
        Local.InfoButton.Click+=async (_,_)=>await Protect(LocalInfo);
        Local.ChangeButton.Click+=async (_,_)=>await Protect(()=>ChooseLocal(Local.Current?.Source));
        Local.DetailsButton.Click+=async (_,_)=>await Protect(LocalDetails);
        Local.Inspect+=async ()=>await Protect(LocalDetails);
        Local.ReadButton.Click+=async (_,_)=>await Protect(LocalRead);
        Local.SaveButton.Click+=async (_,_)=>await Protect(ChooseLocalReport);
        Local.SubsetButton.Click+=async (_,_)=>await Protect(ChooseLocalSubset);
    }
    void UpdateLocalButton()
    {
        bool ready=Local.Current!=null && Local.Current.Catalog==Current;
        LocalButton.IsEnabled=ready || Reader is {Failed:false};
        LocalButton.Content=layoutBand?.Slim==true || (UiLanguage.English && layoutBand?.Narrow==true)?
            null:ready?BrowserText.LocalResults:BrowserText.CompareCopy;
        LocalButton.ToolTip=ready && Reader?.Failed==true?BrowserText.StoppedLocal:
            ready?BrowserText.LastLocal:
                BrowserText.CheckLocal;
    }
    internal void CloseLocal(bool clear=false)
    {
        if(clear){Local.Clear();UpdateLocalButton();}
        if(Local.Visibility==Visibility.Collapsed)return;
        Local.Visibility=Visibility.Collapsed;
        Workspace.IsEnabled=SideRail.IsEnabled=true;
        if(!clear)LocalButton.Focus();
    }
    void ShowLocal()
    {
        if(Current==null || Local.Current?.Catalog!=Current)return;
        Notification.Visibility=Visibility.Collapsed;autoHide.Stop();
        Workspace.IsEnabled=SideRail.IsEnabled=false;
        Local.Visibility=Visibility.Visible;
        Local.UpdateAvailability();UpdateLocalButton();
        Local.BackButton.Focus();
    }
    void OpenLocal(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen || Current==null || Review.IsVisible || Differences.IsVisible || Local.IsVisible)return;
        if(Local.Current?.Catalog==Current)ShowLocal();
        else NewLocal(sender,e);
    }
    internal bool TryLocalKey(Key key,ModifierKeys modifiers)
    {
        if(key!=Key.L || modifiers!=(ModifierKeys.Control|ModifierKeys.Shift) || OverlayOpen ||
            Current==null || !BrowserPage.IsVisible || Local.IsVisible || Differences.IsVisible || Review.IsVisible)return false;
        StartLocal();
        return true;
    }
    void NewLocal(object sender,RoutedEventArgs e)=>StartLocal();
    async void StartLocal()
    {
        if(OverlayOpen || Current==null || Local.IsVisible || Differences.IsVisible || Review.IsVisible)return;
        if(Reader?.Failed!=false){Toast("来源已停读，请重新打开后再对照。");return;}
        if(listingRequest!=null){Toast("请等列表更新完成后再对照。");return;}
        if(Listing.SelectedItems.Count>1){Toast("请选一个文件或一个文件夹进行本地对照。");return;}
        var entry=Listing.SelectedItems.Count==1?((FileRow)Listing.SelectedItems[0]!).Entry:Whole?null:here;
        if(entry==null){Toast("请先选择一个文件或文件夹，或退出全卷筛选。");return;}
        await Protect(()=>ChooseLocal(entry));
    }
    async Task ChooseLocal(Entry? entry)
    {
        if(entry==null || OverlayOpen || Reader is not {Failed:false,Catalog:{} cat} s)return;
        if(!entry.IsFolder && !entry.Readable){Toast("请选择可读取的普通文件或文件夹。");return;}
        List<UIElement> info=[
            Facts(("APFS 来源",IndexPathText.Display(cat.Volume.Name)),("卷内路径",IndexPathText.Display(entry.Path)),("核对方式",entry.IsFolder?"按 Windows 显示路径逐层匹配":"只核对指定的一对文件")),
            Body(entry.IsFolder?"请选择与此目录对应的本地文件夹。若复制了整个文件夹，请进入它，不要选它的上一级。":
                "请选择对应的本地文件。明确指定单个文件时，允许文件名不同。"),
            Body("先预检名称、类型和大小，不读取文件正文。跳过链接及检测到的云占位项目。不会修改副本。")];
        if(Local.Current!=null)info.Add(Body("新预检成功后将替换上次本地结果。需要保留时请先导出报告。"));
        if(await Ask("对照本地副本","\uE8B7",info,[("cancel","取消"),("pick",entry.IsFolder?"选择对应文件夹":"选择本地文件")])!="pick" ||
            Reader!=s || s.Failed || closed)return;
        string target;
        if(entry.IsFolder)
        {
            var picker=new OpenFolderDialog{Title="选择对应的本地文件夹",Multiselect=false,AddToRecent=false,DereferenceLinks=false};
            if(picker.ShowDialog(this)!=true)return;
            target=picker.FolderName;
        }
        else
        {
            var picker=new OpenFileDialog{Title="选择对应的本地文件",Multiselect=false,AddToRecent=false,
                DereferenceLinks=false,CheckFileExists=true};
            if(picker.ShowDialog(this)!=true)return;
            target=picker.FileName;
        }
        await LocalPreview(entry,target);
    }

    internal async Task LocalPreview(Entry entry,string target)
    {
        if(Reader is not {Failed:false,Catalog:{} cat} s || OverlayOpen)return;
        int? disk=s.Device?.DiskNumber;
        var review=await Work("预检普通副本","只检查对应的本地路径和文件信息。",
            (ct,p)=>Task.Run(()=>LocalReview.Preview(cat,entry,target,disk,ct,p),ct));
        if(Current!=cat || Reader!=s || closed)return;
        Local.Bind(review);
        ShowLocal();
    }

    async Task LocalRead()
    {
        if(Local.Current is not {} review || Current!=review.Catalog || Reader?.Failed!=false || OverlayOpen)return;
        if(review.State!=ReviewState.Preview)
        {
            if(await Ask("重新预检本地副本","\uE8B7",[Body("将重新检查相同的本地路径。成功后会替换现有结果。不会读取正文。"),
                Facts(("APFS 路径",IndexPathText.Display(review.Source.Path)),("本地位置",IndexPathText.Display(review.LocalPath)))],
                [("cancel","取消"),("again","重新预检")])=="again")
                await LocalPreview(review.Source,review.LocalPath);
            return;
        }
        if(review.Eligible==0)return;
        var twice=new CheckBox{Content="两边各复读一次，检查前后结果是否稳定",Margin=new(0,6,0,8)};
        var budget=Body("");
        void UpdateBudget()
        {
            string amount=Display.Size(review.EligibleBytes*(twice.IsChecked==true?2m:1m));
            budget.Text=$"APFS 预计读取 {amount}，本地预计读取 {amount}。";
        }
        twice.Checked+=(_,_)=>UpdateBudget();
        twice.Unchecked+=(_,_)=>UpdateBudget();
        UpdateBudget();
        List<UIElement> fields=[
            Body($"核对全部 {review.Eligible:N0} 个大小相符且可读的文件。列表筛选不影响范围。"),
            twice,budget,
            Facts(("APFS 卷",IndexPathText.Display(review.Catalog.Volume.Name)),("卷内路径",IndexPathText.Display(review.Source.Path)),("本地位置",IndexPathText.Display(review.LocalPath))),
            Body("按文件正文估算，不含文件系统管理信息。不检查本地多出的项目、资源分支或扩展属性。两份相符不能证明历史原件完整。")];
        if(review.Limited)
        {
            fields.Insert(0,Body(review.Catalog.Historical?
                "旧检查点的数据块可能已被复用，请保留两份。":"来源受限，结果仅适用于可见文件。"));
            fields.Insert(4,Body(Display.Risk(review.Catalog)));
        }
        if(review.Totals.NameReview>0)
            fields.Insert(0,Body($"有 {review.Totals.NameReview:N0} 项需另行核对名称或归属。即使正文相符，也请查看路径和原名。"));
        if(await Ask("核对本地副本正文","\uE9D5",fields,[("cancel","取消"),("read","开始核对")],review.Limited)!="read" ||
            Current!=review.Catalog || Reader?.Failed!=false || closed)return;
        bool repeat=twice.IsChecked==true;
        var result=await Work("核对两边正文","确认所选位置和文件身份。",(ct,p)=>
            Task.Run(()=>review.Verify(repeat,true,ct,p),ct));
        if(Current!=review.Catalog || closed)return;
        Local.Bind(result,true);ShowLocal();
    }

    async Task LocalInfo()
    {
        if(OverlayOpen || Local.Current is not {} review)return;
        var t=review.Totals;
        List<UIElement> info=[
            Facts(("卷",IndexPathText.Display(review.Catalog.Volume.Name)),("APFS 路径",IndexPathText.Display(review.Source.Path)),("本地位置",IndexPathText.Display(review.LocalPath)),
                ("目录",$"{t.FoldersPresent:N0} / {t.Directories:N0} 个已找到"),("普通文件",$"{t.Files:N0} 个"),
                ("相符正文",$"{t.Matches:N0} 个  ·  {Display.Size(t.MatchedBytes)}"),("不同正文",$"{t.Mismatches:N0} 个"),
                ("大小不同",$"{t.SizeMismatches:N0} 个"),("本地未找到",$"{t.Missing:N0} 项"),
                ("受限或已变化",$"{t.Blocked+t.Changed:N0} 项"),("读取异常",$"{t.ReadErrors+t.Unstable:N0} 项"),
                ("尚未核对正文",$"{t.Pending:N0} 个"),("含独立资源分支",$"{t.WithResource:N0} 项")),
            Body("目录按 Windows 盘符中显示的相对路径匹配，保留大小写。单独指定文件时只核对这两个文件。"),
            Body("仅核对当前能列出的主数据。未检查本地多出的文件、时间戳是否相同、Mac 资源分支或其他属性。仅凭两份数据相符不能确认原始内容。"),
            Body("要换一个 APFS 范围，返回文件列表后，右键需要的项目，选择「对照本地副本…」。")];
        if(t.NameReview>0)info.Insert(0,Body($"名称与归属待核对 {t.NameReview:N0} 项，其中 {t.RenamedPaths:N0} 项的路径含已转换的名称。"+
            (t.DisplayWarnings>0?$"含方向、换行或控制字符 {t.DisplayWarnings:N0} 项。":"")+
            "在「全部项目」中筛选「名称与归属」，可查看原路径和当前的对应位置。正文核对结果单独统计。"));
        if(review.StopReason!=null)info.Insert(0,Body(review.StopReason));
        if(review.Limited)info.Insert(0,Body(Display.Risk(review.Catalog)));
        await Ask("本地副本核对范围","\uE946",info,[("close","关闭")],review.Limited || t.Attention!=0);
    }

    async Task LocalDetails()
    {
        if(OverlayOpen || Local.Current is not {} review || Local.Selected is not {} item)return;
        var e=item.Source;
        string path=review.Source.IsFolder?Path.Combine(review.LocalPath,item.Relative):review.LocalPath;
        List<UIElement> details=[Facts(("盘符内路径",IndexPathText.Display(e.Path)),("本地位置",IndexPathText.Display(path)),("APFS 大小",e.IsFolder?"文件夹":
            e.Readable?$"{e.Length:N0} 字节":e.Status),("本地大小",item.LocalLength is long size?$"{size:N0} 字节":
            item.Status==LocalStatus.Folder?"文件夹":"未确认"))];
        if(item.Reason!=null)details.Insert(0,Body(item.Reason));
        if(item.NeedsNameReview)
        {
            string reason=(e.IdentityNotice??"")+(e.Renamed?"当前名称已转换。":"")+
                (item.AncestorRenamed?"上级目录名称已转换。":"")+
                (item.DisplayWarning?"路径含方向、换行或控制字符，转义文字仅供查看。":"");
            details.Insert(0,Body("请核对名称与归属。"+reason));
            details.Insert(1,Facts(("APFS 原路径",IndexPathText.Original(e.OriginalPath)),
                ("本地相对路径",IndexPathText.Display(item.Relative))));
        }
        if(item.SourceHash!=null || item.LocalHash!=null)
        {
            details.Add(Caption("SHA-256"));
            details.Add(Facts(("APFS 正文",item.SourceHash??"未完成"),("本地正文",item.LocalHash??"未完成")));
            if(item.SourceRepeat!=null || item.LocalRepeat!=null)
                details.Add(Facts(("APFS 复读",item.SourceRepeat??"未完成"),("本地复读",item.LocalRepeat??"未完成")));
        }
        if(item.Different)details.Add(Body("当前两份内容有差异。单凭这次比较无法判断哪一个版本正确，请保留两份。"));
        if(e.Resource!=null)details.Add(Body("这项包含独立的 Mac 资源分支。本次没有核对资源分支。"));
        bool locate=Reader?.Failed==false && Current==review.Catalog;
        if(await Ask(item.Label,"\uE8A5",details,locate?[( "close","关闭"),("locate","定位源项目")]:[("close","关闭")],item.Issue)=="locate" &&
           Reader?.Failed==false && Current==review.Catalog)
        {
            CloseLocal();
            await LocateCompared(e);
        }
    }

    async Task ChooseLocalReport()
    {
        if(OverlayOpen || Local.Current is not {} review)return;
        if(await Ask("导出本地副本报告","\uE74E",[
            Body($"报告包含这次核对的全部 {review.Rows.Count:N0} 项，不受列表筛选影响。将写入原始名称、相对路径、大小、状态和读到的摘要。"),
            Body("请选择本地副本文件夹以外的位置。报告含私人路径，请妥善保管。报告不包含文件正文。")],
            [("back","取消"),("save","选择文件夹")])!="save")return;
        var picker=new OpenFolderDialog{Title="选择报告位置",Multiselect=false,AddToRecent=false,DereferenceLinks=false};
        if(picker.ShowDialog(this)==true)await SaveLocalReport(review,picker.FolderName);
    }
    internal async Task<SavedReport> SaveLocalReport(LocalReview review,string folder)
    {
        var report=await Work("保存副本核对报告","正在核对保存位置。",(ct,p)=>Task.Run(()=>review.Save(folder,p,ct),ct));
        await ShowSavedReport(report,"本地核对项目");
        return report;
    }
}
