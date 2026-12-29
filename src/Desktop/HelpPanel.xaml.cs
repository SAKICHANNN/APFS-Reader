using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Apfs.Desktop;

public partial class HelpPanel:UserControl
{
    internal ScrollViewer? Scroll=>Topics.Template?.FindName("Viewport",Topics) as ScrollViewer;

    internal HelpPanel(TextBlock credit)
    {
        InitializeComponent();
        if(UiLanguage.English){EnglishTopics(credit);return;}
        Notice(Start,"Windows 提示初始化或格式化时，请取消。勿同时修改或修复源盘。");
        Step(1,"先选对来源","可先试「内置示例卷」。读移动硬盘时，在「设备概览」核对型号、容量、磁盘和分区号。同名盘请再看「设备详情」。检测到的原盘符仍可能被其他程序写入。");
        Step(2,"点「只读打开」","Windows 会为未签名的只读助手 Apfs.Bridge.exe 请求管理员确认。仅在来源和路径可信时允许。打开本机镜像无需管理员权限。");
        Step(3,"选一种打开方式","点「以文件夹打开」即可在资源管理器中复制，不占用盘符。需要盘符时，选择空闲盘符并点「只读挂载」。两种方式都需要 WinFsp。只在本程序内浏览和校验复制，无需挂载。");
        Step(4,"拔线前先结束复制","关闭在此卷中打开的文件和程序。移动硬盘请点「卸载」，选「卸载并关闭来源」，再从 Windows 安全移除。「仅卸载」仍会保留连接。");

        Section(Explorer,"不占用盘符，直接在资源管理器中打开","选「以文件夹打开」，小窗口中显示为「文件夹」。点击「在资源管理器中打开」。复制完成前请保持本窗口打开。点「打开文件夹」可重新进入同一位置。卸载后临时文件夹和路径失效，已另存到其他位置的文件会保留。");
        Section(Explorer,"关掉窗口后继续使用盘符", "打开「盘符管理」并挂载。关窗后后台进程会继续运行，重新打开就能卸载。请先保存并关闭占用盘符的文件。退出登录或移除设备前主动卸载。");
        Section(Explorer,"在 Windows 应用里编辑", "在「盘符管理」选择内置示例或受支持的单个平面镜像当前卷，勾选「本地可编辑」。点「新建工作区」，用本机固定 NTFS 盘的新文件保存改动。挂载后可创建、改名、保存和删除文件。原镜像和物理盘始终只读。");
        Section(Explorer,"再次使用或精简工作区", "原镜像和改动文件需一起保管。选回同一来源、分区和卷，点「打开已有工作区」。在卸载状态下可以「校验改动」或「压实另存」。精简后的文件仍需要原镜像。");
        Section(Explorer,"把文件复制到电脑", "打开只读文件夹或盘符，选中文件，复制到另一块磁盘。副本可能保留只读属性，要编辑请另存工作副本。直接复制不会生成核对记录。");
        Section(Explorer,"缩略图看起来还是上个卷的", "仅挂载一个卷，右键选中可信的 JPEG 或 MP4，点「从当前文件提取缩略图…」。Windows 会重新提取并可能在本机保留缩略图。已打开的窗口未必同时刷新。");
        Section(Explorer,"在资源管理器中选中一项", "挂载后在列表选中一项，按 Ctrl+Enter，或右键选「在资源管理器中定位」。仅定位当前版，不打开文件。遇到链接、名称疑问或过长路径，请在本程序内查看。");
        Section(Explorer,"把路径粘贴到其他程序", "在本程序列表选中项目，按 Ctrl+Shift+C，或右键选「复制盘符路径」。使用临时文件夹时，菜单显示为「复制 Windows 路径」。多选时每项一行，如 R:\\照片\\海岸.raw。Ctrl+C 只复制卷内路径，无需挂载。标有「已转义」的文字仅供查看，请从列表选择，不能粘贴到地址栏定位。");
        Notice(Explorer,"挂载就绪后才能复制盘符路径，双盘只取当前版。若名称已转换、归属存疑、路径含换行或项目不可读，整批都不复制。卸载后路径失效。");
        Section(Explorer,"保留 Mac 资源分支", "文件夹模式下展开「Mac 文件选项」，盘符模式下点齿轮，可启用 AFP_Resource，仅限未压缩的普通文件。复制工具或目标格式可能丢弃分支，重要文件建议用「校验复制到…」。");
        Section(Explorer,"确认可以卸载", "请在资源管理器中确认复制完成。「挂载状态」分开显示拒读和异常。缓存、预览和重试都会影响次数。卸载时请逐个确认盘符的错误和新活动。即使没有近期活动，也不能据此拔线。");

        Section(Copies,"还没复制，想同时核对", "选中文件或目录，点「校验复制到…」，选择另一块磁盘。程序会新建批次，对比两次源端读取与目标回读的 SHA-256。独立资源分支另存到「附加数据」，其他可读扩展属性可选。");
        Section(Copies,"路径和文件能对应上吗？", "在「整卷」中筛选「名称与归属」。路径冲突时会停止读取。其余提示可在详情和核对记录中查看，即使哈希相同也要另行核对名称。");
        Section(Copies,"已经从资源管理器复制", "选中原项目，右键选「对照本地副本…」并选择对应副本。预检后点「核对正文…」。目录按 Windows 显示路径匹配，筛选只改变显示，不查本地多出的文件或 Mac 附加数据。有差异请保留两份。");
        Section(Copies,"拔盘后复核已有批次", "点「复核副本 → 复核单批…」，选择批次里的「核对记录.jsonl」。输入当时单独保存的记录摘要，可检查记录是否改变。记录和扩展属性可能含个人信息，请妥善保管。");
        Section(Copies,"补拷缺少或不同的文件", "打开同一卷版本，重新选中项目，右键选「核对并补拷…」，再选旧批次记录。未匹配的项目可以另存为新批次，请保留新旧各批。");
        Section(Copies,"已有可信的 SHA-256 清单", "在对应目录点「清单核对」，按原始路径匹配。预检不读正文。若缺失项有「独立线索」，可用可信的清单指纹确认后核对并另存。线索不会加入卷目录。");
        Section(Copies,"检查几个批次能否互补", "按 Ctrl+Shift+V 选「多批复核…」，选择同一卷版本的批次文件夹。先预检记录，再决定是否检查全部可用候选。若只需要其中一批列出的路径，也可指定范围。");
        Section(Copies,"看懂匹配的范围", "已匹配的路径也可能有其他副本未读或不同。双击记录看明细，再看「批次与历史」。未列出的路径和原盘都不在本次核对范围内。关闭前请先保存需要的报告。");
        Notice(Copies,"核对一致只能说明本次读取的内容相符。判断历史原件是否完整，还需要可信的原始摘要或独立原件。");

        Section(Questions,"找不到硬盘，或「只读挂载」不可用？", "检查连接和 GPT 分区后点「重新检测」。点「未开放」查看已识别但不能打开的分区。设备异响或频繁掉线时请停止读取。挂载需要 WinFsp 2.x 及其 .NET 接口。没有空闲盘符时可使用「以文件夹打开」，它需要本机 NTFS 上可写的应用数据目录。下方「检查本机组件」不访问物理盘，也不验证硬盘状况。");
        Section(Questions,"哪些卷可以打开？", "支持常见未加密 APFS 数据卷。分段 DMG 需多选同一套的全部文件。暂不支持加密卷、融合容器、密封系统卷及加密的 DMG。不写入源盘，不改动其他磁盘服务。");
        Section(Questions,"电脑从休眠恢复了？", "物理盘会话收到休眠或恢复通知后会停止读取。请重新核对设备、分区和版本再打开。拔线前关闭来源，若未能确认读取助手退出，请先保持连接。");
        Section(Questions,"找不到文件？", "默认只查「本目录」这一层。按 Ctrl+Shift+F 搜索整卷，选中单个结果后点「所在目录」。按 Alt+← 回到原搜索和选中的那一项。离线目录也支持这一操作。");
        Section(Questions,"在哪里查看 Finder 标签？", "选中一项，打开「详情 → 概览 → 查看 Finder 标签」。仅在目录中有对应属性时显示。程序会读取两次并核对标签文字和色码。核对结果只适用于标签，文件内容需单独校验。");
        Section(Questions,"同一文件有多个名字？", "在文件详情的「路径与标识」查看源记录，并定位到其他名字。WinFsp 2.2 向 Windows 报告的链接数固定为 1。多个路径不代表有多份独立副本。");
        Section(Questions,"拔盘后还能查目录吗？", "在「卷详情」保存离线目录，之后用 Ctrl+Shift+I 打开 .apfsindex。目录不含文件正文，可能含私人文件名，请妥善保管。");
        Section(Questions,"如何比较两个版本？", "先卸载盘符，按 Ctrl+Shift+D 对照检查点或快照。双击结果可定位。字段相同不保证正文相同，可对两边的普通文件各读两次比对 SHA-256。历史数据块可能已被复用，请核对可信原件。");
        Section(Questions,"如何同时打开两个版本？", "在「版本对照」中点「并排挂载…」，指定两个不同的盘符。点「管理双盘…」选择要打开的盘。两个只读盘符一起卸载。");
        Section(Questions,"如何检查分配表？", "挂载前在「卷详情 → 空间」核对。部分大卷可选「限额核对」，超出 512 MiB 会停止。索引引用冲突会单列。当前视图会拦截使用空闲块的数据流。切换卷或重开来源需再核对，文件内容仍需另行确认。");
        Section(Questions,"如何核对镜像？", "卸载盘符后，在「卷详情 → 镜像」计算文件或包成员及逻辑扇区的 SHA-256。稀疏包对缺失分片按格式补零，需用可信摘要确认内容。");
        Section(Questions,"APFS Reader  "+typeof(App).Assembly.GetName().Version?.ToString(3)+"   ·   Windows x64",
            "便携包根目录的「User-Guide.txt」包含详细步骤、格式限制和命令行示例。");
        Questions.Children.Add(credit);
        Questions.Children.Add(Paragraph("LZFSE / LZVN 解码组件 © Apple Inc.。许可见随附的 LICENSE-lzfse.txt。"));

        ShortcutGroup("查找和浏览",("Ctrl+F","搜索当前范围"),("Ctrl+Shift+F","搜索整卷"),("Ctrl+L","输入卷内路径"),
            ("Ctrl+C","文件列表中复制卷内路径"),("Ctrl+Shift+C","复制 Windows 路径，仅限已挂载的当前版"),
            ("Ctrl+Enter","在资源管理器中选中当前卷里的文件或文件夹"),
            ("Alt+← / →","后退或前进"),("Alt+↑","上一级"),("Alt+Enter","查看所选项目详情"));
        ShortcutGroup("打开与保存",("Ctrl+O","打开镜像，分段 DMG 请多选全部文件"),
            ("Ctrl+Shift+O","打开 sparsebundle 文件夹"),("Ctrl+Shift+S","保存离线目录"),("Ctrl+Shift+I","打开离线目录"));
        ShortcutGroup("核对和对照",("Ctrl+Shift+V","复核副本"),("Ctrl+Shift+L","对照本地副本"),
            ("Ctrl+Shift+H","清单核对"),("Ctrl+Shift+D","版本对照"));
        ShortcutGroup("窗口与帮助",("F5","刷新设备"),("F1","打开使用帮助"),("← / →","切换帮助主题"),
            ("↑ / ↓ 或 PgUp / PgDn","滚动帮助内容"),("Esc","清除搜索、返回或关闭对话框"));
    }

    Brush ColorFor(string name)=>(Brush)FindResource(name);
    TextBlock Paragraph(string text)=>new(){Text=text,Style=(Style)FindResource("Note"),FontSize=14,
        TextWrapping=TextWrapping.Wrap,LineHeight=22,Margin=new(0,3,4,11)};
    TextBlock Heading(string text)=>new(){Text=text,TextWrapping=TextWrapping.Wrap,FontWeight=FontWeights.SemiBold,
        FontSize=15,Foreground=ColorFor("Ink"),Margin=new(0,2,4,0)};
    void Section(Panel page,string title,string text)
    {
        page.Children.Add(Heading(title));
        page.Children.Add(Paragraph(text));
    }
    void Step(int number,string title,string text)
    {
        var line=new DockPanel();
        line.Children.Add(new Border{Width=25,Height=25,Margin=new(0,0,11,0),CornerRadius=new(8),
            VerticalAlignment=VerticalAlignment.Top,Background=new SolidColorBrush(Color.FromRgb(234,242,255)),
            Child=new TextBlock{Text=number.ToString(),Foreground=ColorFor("Accent"),FontWeight=FontWeights.SemiBold,
                VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center}});
        var content=new StackPanel();
        Section(content,title,text);
        line.Children.Add(content);Start.Children.Add(line);
    }
    void Notice(Panel page,string text)
    {
        var note=Paragraph(text);
        note.Foreground=ColorFor("Amber");note.Margin=new(0);note.FontSize=13;note.LineHeight=21;
        page.Children.Add(new Border{Padding=new(12,8,12,8),CornerRadius=new(8),Margin=new(0,0,4,10),
            Background=new SolidColorBrush(Color.FromRgb(255,246,231)),Child=note});
    }
    void ShortcutGroup(string name,params (string keys,string action)[] rows)
    {
        Keys.Children.Add(Heading(name));
        var group=new StackPanel();
        foreach(var (keys,action) in rows)
        {
            var row=new DockPanel{Margin=new(0,3,0,3)};
            row.Children.Add(new TextBlock{Text=keys,Width=154,Foreground=ColorFor("Accent"),FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
            row.Children.Add(new TextBlock{Text=action,Foreground=ColorFor("Ink"),TextWrapping=TextWrapping.Wrap});
            group.Children.Add(row);
        }
        Keys.Children.Add(new Border{Background=ColorFor("Paper"),Padding=new(13,6,13,6),CornerRadius=new(8),
            Margin=new(0,6,4,12),Child=group});
    }

    void StartReading(object sender,RoutedEventArgs e)=>((TabItem)Topics.SelectedItem).Focus();
    void TopicChanged(object sender,SelectionChangedEventArgs e)
    {
        if(e.OriginalSource==Topics && IsLoaded)Scroll?.ScrollToTop();
    }
    void HelpKey(object sender,KeyEventArgs e)
    {
        if(Keyboard.Modifiers!=ModifierKeys.None || Scroll is not {} scroll)return;
        switch(e.Key)
        {
            case Key.Left:case Key.Right:
                int n=Topics.Items.Count;
                int index=(Topics.SelectedIndex+(e.Key==Key.Right?1:-1)+n)%n;
                Topics.SelectedIndex=index;
                ((TabItem)Topics.Items[index]).Focus();
                break;
            case Key.Up:scroll.LineUp();break;
            case Key.Down:scroll.LineDown();break;
            case Key.PageUp:scroll.PageUp();break;
            case Key.PageDown:scroll.PageDown();break;
            case Key.Home:scroll.ScrollToTop();break;
            case Key.End:scroll.ScrollToBottom();break;
            default:return;
        }
        e.Handled=true;
    }
}
