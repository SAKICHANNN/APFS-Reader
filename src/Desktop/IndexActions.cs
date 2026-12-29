using System.IO;
using System.Windows;
using System.Windows.Controls;
using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
using Microsoft.Win32;
using static Apfs.Export.DirectoryIndex;
namespace Apfs.Desktop;

public partial class MainWindow
{
    bool CanChooseSource=>!changingSource && !OverlayOpen && !Review.IsVisible && !Differences.IsVisible && !Local.IsVisible && !Offline.IsVisible;
    static bool IsIndex(string name)=>name.EndsWith(".apfsindex",StringComparison.OrdinalIgnoreCase);
    string? beforeIndex;
    void SetupIndex()
    {
        Offline.BackButton.Click+=(_,_)=>CloseIndex();
        Offline.ChangeButton.Click+=PickIndex;
        Offline.InfoButton.Click+=async (_,_)=>await Protect(IndexInfo);
        Offline.DetailsButton.Click+=async (_,_)=>await Protect(IndexDetails);
        Offline.Inspect+=async ()=>await Protect(IndexDetails);
        Offline.Message+=Toast;
        Offline.CopyButton.Click+=(_,_)=>IndexCopyPath();
        Offline.Copy+=IndexCopyPath;
    }
    void CloseIndex()
    {
        if(Offline.Visibility!=Visibility.Visible)return;
        Offline.Visibility=Visibility.Collapsed;
        Offline.Clear();
        Workspace.IsEnabled=SideRail.IsEnabled=true;
        Title=beforeIndex??"APFS Reader  ·  只读盘";beforeIndex=null;
        if(BrowserPage.IsVisible)VolumeInfoButton.Focus();
        else OpenIndexButton.Focus();
    }
    async void PickIndex(object sender,RoutedEventArgs e)
    {
        if(!CanChooseSource && (!Offline.IsVisible || OverlayOpen))return;
        var picker=new OpenFileDialog{Title="选择保存的 APFS 离线目录",Multiselect=false,CheckFileExists=true,
            AddToRecent=false,DereferenceLinks=false,Filter="APFS 离线目录|*.apfsindex"};
        if(picker.ShowDialog(this)==true)await OpenIndexAsync(picker.FileName);
    }
    internal Task OpenIndexAsync(string path,string? expected=null)=>Protect(async ()=>
    {
        if(closed || (!CanChooseSource && (!Offline.IsVisible || OverlayOpen)))return;
        if(!IsIndex(path))throw new ArgumentException("请选择 .apfsindex 离线目录文件。");
        var next=await Work("打开离线目录","核对目录结构和文件尾摘要。不访问记录中的来源。",
            (ct,p)=>Task.Run(()=>DirectoryIndex.Open(path,expected,ct,p),ct));
        if(closed)return;
        Notification.Visibility=Visibility.Collapsed;autoHide.Stop();
        Workspace.IsEnabled=SideRail.IsEnabled=false;
        beforeIndex??=Title;
        Title="离线目录  ·  APFS Reader";
        Offline.Visibility=Visibility.Visible;
        Offline.Bind(next);Offline.Query.Focus();
        await Offline.Pending;
    });
    async void SaveIndex(object sender,RoutedEventArgs e)
    {
        if(!CanChooseSource || Reader is not {Failed:false} s)return;
        await Protect(()=>ChooseSaveIndex(s));
    }
    async Task ChooseSaveIndex(Session source)
    {
        if(source!=Reader || source.Catalog is not {} cat || !CanChooseSource || source.Failed)return;
        var lines=new List<UIElement>{
            Facts(("卷名",Label(cat.Volume.Name)),("卷版本",cat.Volume.Xid.ToString()),("范围","当前版本所有可见路径，不受筛选影响"),
                ("目录状态",cat.Quality)),
            Body("离线目录包含原始文件名、路径、大小、时间及卷标识。不会保存文件内容。请存到可信位置。")
        };
        if(cat.Historical || cat.Partial)lines.Add(Body("记录只反映当前打开的版本和可见部分，缺失路径不会补齐。"));
        if(await Ask("保存离线目录","\uE74E",lines,[("back","取消"),("save","选择文件夹…")])!="save" ||
            closed || source!=Reader || source.Failed)return;
        var picker=new OpenFolderDialog{Title="选择保存离线目录的本机文件夹",Multiselect=false,
            AddToRecent=false,DereferenceLinks=false};
        if(picker.ShowDialog(this)!=true)return;
        await SaveIndexTo(source,picker.FolderName);
    }
    internal async Task SaveIndexTo(Session source,string folder)
    {
        if(source!=Reader || source.Failed || closed || !CanChooseSource)return;
        var result=await Work("保存离线目录","正在导出可见记录，随后回读并核对。",
            (ct,p)=>Task.Run(()=>source.SaveIndex(folder,p,ct),ct));
        if(closed)return;
        var n=result.Totals;
        var next=await Ask("离线目录已保存","\uE73E",[
            Facts(("目录文件",Label(result.Path)),("文件大小",Display.Size(result.Length)),
                ("保存记录",$"{n.Entries:N0} 项  ·  其中 {n.Issues:N0} 项受限或异常"),("SHA-256",result.Sha256)),
            Body("已逐项回读目录。建议将上方摘要单独保存，日后可核对目录文件。该摘要不校验 APFS 文件正文。")
        ],[("done","关闭"),("copy","复制摘要"),("view","查看离线目录")]);
        if(next=="copy")CopyIndexText(result.Sha256,"已复制离线目录文件的 SHA-256。");
        if(next=="view")await OpenIndexAsync(result.Path,result.Sha256);
    }
    internal Action<string>? IndexCopyCapture {get;set;}
    void IndexCopyPath()
    {
        if(OverlayOpen || !Offline.IsVisible || Offline.Current is not {} index || Offline.Selected is not {} row)return;
        if(IndexPathText.ForCopy(index,row) is not {} path){Toast(IndexPathText.Blocked);return;}
        CopyIndexText(path,"已复制保存的卷内显示路径。");
    }
    void CopyIndexText(string text,string confirmation)
    {
        try
        {
            if(IndexCopyCapture is {} capture)capture(text);
            else Clipboard.SetText(text);
            Toast(confirmation);
        }
        catch(System.Runtime.InteropServices.ExternalException){Toast("剪贴板正忙，请稍后再试。");}
    }
    async Task IndexInfo()
    {
        if(OverlayOpen || !Offline.IsVisible || Offline.Current is not {} index)return;
        var src=index.Origin;
        var n=index.Totals;
        var lines=new List<UIElement>{
            Facts(("卷名",Label(src.VolumeName)),("保存时间",Display.Stamp(src.SavedUtc)+"  ·  本地时间"),
                ("卷版本",src.VolumeXid.ToString()+(src.Historical?"  ·  历史版本":"")),
                ("目录范围",src.Partial?"仅部分路径":"保存时可见的目录"),
                ("目录大小",Display.Size(index.Length)),("SHA-256",index.Sha256)),
            Body((index.Pinned?"已与打开时给定的摘要比对。":"已检查目录内的摘要和结构。")+
                "要排查保存后是否变动，请比对独立留存的摘要。目录文件不含 APFS 文件正文。"),
            Caption("保存时的统计"),
            Facts(("普通文件",$"{n.Files:N0} 项  ·  {n.WithLayout:N0} 项有可读布局记录"),
                ("布局总长度",Display.Size(n.LayoutBytes)),("文件夹",$"{n.Folders:N0} 个，不含根目录"),
                ("按扩展名",$"图片 {n.Images:N0}  ·  视频 {n.Videos:N0}  ·  音频 {n.Audio:N0}  ·  文档 {n.Documents:N0}"),
                ("转换名称",n.Aliases.ToString("N0")),("受限或异常",n.Issues.ToString("N0")),
                ("已定位缺口",$"{n.GapFolders:N0} 个目录  ·  {n.MissingBranches:N0} 个分支"),
                ("路径不可达",$"{src.UnreachableFiles:N0} 项未收入路径列表"),
                ("独立线索",$"{src.IndependentCandidates:N0} 项，仅记录数量")),
            Body("类型由扩展名推测。受限或异常项目包括未跟随的链接和名称待核对的文件。数量无法用来判断文件损坏。"),
            Caption("来源标识"),
            Facts(("容器 UUID",src.Container?.ToString()??"未记录"),("卷 UUID",src.Volume.ToString()),
                ("检查点",src.Checkpoint?.ToString()??"未记录"),("快照版本",src.Snapshot?.ToString()??"未记录"),
                ("空间核对",src.SpaceConsistent switch{true=>"记录一致",false=>"有差异",_=>"未记录"}))
        };
        if(src.ImageFormat!=null)lines.Add(Facts(("镜像格式",Label(src.ImageFormat)),
            ("稀疏补零",src.ZeroBytes is long count?Display.Size(count):"未记录")));
        var choice=await Ask("来源与摘要","\uE946",lines,[("back","关闭"),("copy","复制摘要"),("compare","核对摘要…")]);
        if(choice=="copy")CopyIndexText(index.Sha256,"已复制打开时计算的目录文件 SHA-256。");
        if(choice!="compare" || closed || Offline.Current!=index)return;
        var expected=new TextBox{MaxLength=256,IsUndoEnabled=false,FontFamily=new System.Windows.Media.FontFamily("Consolas"),
            FontSize=13,MinHeight=40,TextWrapping=TextWrapping.Wrap,VerticalContentAlignment=VerticalAlignment.Center};
        System.Windows.Automation.AutomationProperties.SetName(expected,"独立留存的 SHA-256");
        var field=new Border{Style=(Style)FindResource("InputShell"),Height=64,Child=expected};
        if(await Ask("核对目录摘要","\uE9D5",[
            Body("请粘贴之前单独保存的 64 位十六进制 SHA-256。将与打开这份目录时计算的摘要比较，不会重新读取本机文件。"),
            Caption("留存的 SHA-256"),field],[("cancel","取消"),("check","核对")])!="check" || closed)return;
        string value=expected.Text.Trim();
        bool valid=value.Length==64 && value.All(char.IsAsciiHexDigit);
        bool same=valid && string.Equals(value,index.Sha256,StringComparison.OrdinalIgnoreCase);
        await Ask(!valid?"摘要格式有误":same?"目录摘要一致":"目录摘要不一致",same?"\uE73E":"\uE7BA",[
            Body(!valid?"请输入 64 位十六进制数字。":same?"这份离线目录与给定摘要相符。目录中的文件正文仍需另行核对。":
                "这份目录的摘要与留存值不同。请先核对目录文件和保存时间，保留两个版本。"),
            Facts(("打开时计算",index.Sha256),("输入的摘要",Label(value)))
        ],[("done","关闭")],!same);
    }
    async Task IndexDetails()
    {
        if(OverlayOpen || !Offline.IsVisible || Offline.Current is not {} index || Offline.Selected is not {} row)return;
        var lines=new List<UIElement>{
            Facts(("原始路径",IndexPathText.Original(row.OriginalPath)),("显示路径",IndexPathText.Display(row.VirtualPath)),
                ("对象编号",row.ObjectId==0?"未记录":row.ObjectId.ToString()),("记录类型",new IndexPanel.Line(row,false).State),
                ("创建时间",Display.Stamp(row.CreatedUtc)),("修改时间",Display.Stamp(row.ModifiedUtc)))
        };
        if(row.Folder)
        {
            lines.Add(Facts(("可见子项",row.Children.ToString("N0")),("本层缺口",$"{row.MissingBranches:N0} 个分支"),
                ("报告子项数",row.ReportedChildren?.ToString("N0")??"未单独记录")));
        }
        if(row.Kind==EntryKind.File)
        {
            lines.Add(Facts(("记录长度",row.Length is {} size?$"{Display.Size(size)}  ·  {size:N0} 字节":"未记录"),
                ("保存时布局",row.WithLayout?"当时可读取，未核对正文":"当时不可读取"),
                ("存储形式",row.Compressed?"APFS 压缩":"未标记 APFS 压缩"),
                ("资源分支",row.Resource?"有":"未记录"),("扩展属性",$"{row.Attributes:N0} 项  ·  {row.UnavailableAttributes:N0} 项受限")));
        }
        if(row.IdentityNotice!=null)lines.Add(Facts(("名称待核对",Label(row.IdentityNotice))));
        if(row.Problem!=null)lines.Add(Facts(("保存时限制",Label(row.Problem))));
        string raw=row.OriginalPath;
        bool slash=raw.Contains('\\'),printable=!slash && !IndexPathText.DisplayOnly(raw);
        string hint=slash?"原名含反斜杠，粘贴时可能被误认为目录分隔符。要定位此项，请从列表复制显示路径。":
            !printable?"路径中有不可见字符，已转义显示。请从列表直接进入，避免定位到其他同名项目。":
            "原始路径仅供核对。要在此目录中定位，请复制列表中的显示路径。";
        lines.Add(Body(hint));
        var navigate=(row.Folder?"enter":"parent",row.Folder?"进入文件夹":"在目录中定位");
        var choice=await Ask("离线记录详情","\uE890",lines,
            printable?[("close","关闭"),("copy","复制原始路径"),navigate]:[("close","关闭"),navigate],row.Issue);
        if(closed || Offline.Current!=index || !ReferenceEquals(Offline.Selected,row))return;
        if(choice=="copy" && printable)CopyIndexText(raw,"已复制原始路径，仅供核对。");
        if(choice is "enter" or "parent")Offline.Navigate(row);
    }
}
