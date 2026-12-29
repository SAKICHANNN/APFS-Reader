using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Desktop;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task HelpChecks()
    {
        string[] titles=["首次挂载","资源管理器","核对副本","常见问题","快捷键"];
        string[] names=["help","help-explorer","help-copies","help-questions","help-keys"];
        string[][] expected=[
            ["以文件夹打开","设备详情","Apfs.Bridge.exe","未签名","管理员确认","只读挂载","仅卸载","卸载并关闭来源","安全移除","初始化或格式化"],
            ["不占用盘符","复制 Windows 路径","Ctrl+Shift+C","复制盘符路径","Ctrl+C","卷内路径","当前版","整批","AFP_Resource","挂载状态","确认复制完成"],
            ["校验复制到…","对照本地副本…","核对记录.jsonl","复核副本","复核单批","多批复核","全部可用候选","批次与历史","未列出的路径","核对并补拷…","清单核对","独立线索","原始摘要"],
            ["WinFsp 2.x","不改动其他磁盘服务","加密卷","休眠","读取助手退出","Finder 标签","路径与标识","离线目录","并排挂载","分配表","补零","User-Guide.txt","LICENSE-lzfse.txt"],
            ["Ctrl+Shift+C","Ctrl+C","Ctrl+Shift+V","Ctrl+Shift+O","Ctrl+Shift+F","Ctrl+Shift+I","Alt+Enter","F5","Esc"]
        ];
        Need(w.HelpButton.Focus(),"focus launcher");
        InputKey(w.HelpButton,Key.F1);await Dialog("使用帮助");
        var panel=(HelpPanel)w.ModalWorkspace.Content;
        var tabs=panel.Topics;
        var scroll=panel.Scroll!;
        TabItem SelectedTab()=>(TabItem)tabs.SelectedItem;
        static async Task Layout()
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            w.UpdateLayout();
        }
        async Task Send(Key key)
        {
            Need(SelectedTab().IsKeyboardFocused,"keyboard focus on active help topic "+SelectedTab().Header);
            InputKey(SelectedTab(),key);
            await Layout();
        }
        void InBounds(FrameworkElement element)
        {
            var at=element.TranslatePoint(new Point(),w.LayoutRoot);
            Need(element.IsVisible && element.ActualHeight>12 && element.ActualWidth>20 && at.X>=0 && at.Y>=0 &&
                at.X+element.ActualWidth<=w.LayoutRoot.ActualWidth+1 && at.Y+element.ActualHeight<=w.LayoutRoot.ActualHeight+1,
                "help element outside window "+element.Name);
        }
        Need(tabs.Items.Cast<TabItem>().Select(t=>t.Header.ToString()).SequenceEqual(titles) &&
            w.ModalButtons.Children.OfType<Button>().Any(b=>b.Content.Equals("检查本机组件") && b.IsEnabled),
            "five task topics and component diagnostics");
        double width=w.Width,height=w.Height,minW=w.MinWidth,minH=w.MinHeight;
        try
        {
            foreach(bool small in new[]{false,true})
            {
                if(small)
                {
                    w.MinWidth=760;w.MinHeight=480;
                    await SetSize(760,480);
                }
                for(int i=0;i<titles.Length;i++)
                {
                    Need(tabs.SelectedIndex==i && SelectedTab().IsKeyboardFocused && scroll.VerticalOffset==0,
                        "new topic starts at top "+titles[i]);
                    Need(scroll.ViewportHeight>=170 && scroll.ScrollableWidth==0,"vertical-only help scrolling");
                    foreach(TabItem tab in tabs.Items)
                    {
                        InBounds(tab);
                        Need(tab.ActualWidth>=tab.Header.ToString()!.Length*14+8,"tab title fits");
                    }
                    InBounds(w.Dismiss);InBounds(w.ModalButtons);InBounds(scroll);
                    var text=string.Join("\n",Rendered<TextBlock>(scroll).Select(t=>t.Text));
                    foreach(string term in expected[i])Need(text.Contains(term),"help missing "+term);
                    if(titles[i]=="常见问题")
                    {
                        var line=Rendered<TextBlock>(scroll).Single(t=>t.Text.Contains(
                            "WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos"));
                        var link=line.Inlines.OfType<Hyperlink>().Single();
                        Need(link.NavigateUri.AbsoluteUri=="https://github.com/winfsp/winfsp" &&
                            link.Inlines.OfType<Run>().Single().Text==link.NavigateUri.AbsoluteUri,"complete WinFsp link");
                    }
                    string name=(small?"tiny-":"")+names[i];
                    await Snap(name);
                    Console.WriteLine($"{name} viewport {scroll.ViewportHeight:0}, content {scroll.ExtentHeight:0}");
                    if(small)
                    {
                        Need(scroll.ScrollableHeight>0,"small page needs scrolling");
                        await Send(Key.Down);Need(scroll.VerticalOffset>0,"scroll line");
                        await Send(Key.Up);Need(scroll.VerticalOffset==0,"scroll line back");
                        await Send(Key.PageDown);Need(scroll.VerticalOffset>0,"scroll page");
                        await Send(Key.PageUp);Need(scroll.VerticalOffset==0,"scroll page back");
                        await Send(Key.End);
                        Need(Math.Abs(scroll.VerticalOffset-scroll.ScrollableHeight)<1,"last line reachable");
                        if(i==3)await Snap(name+"-credits");
                        await Send(Key.Home);Need(scroll.VerticalOffset==0,"return to start");
                        await Send(Key.End);
                    }
                    await Send(Key.Right);
                }
                Need(tabs.SelectedIndex==0,"right wraps");
                await Send(Key.Left);Need(tabs.SelectedIndex==4,"left wraps");
                await Send(Key.Right);
            }
        }
        finally
        {
            w.MinWidth=minW;w.MinHeight=minH;
            await SetSize(width,height);
        }
        await Send(Key.Escape);
        Need(!w.Veil.IsVisible && w.HelpButton.IsKeyboardFocused && w.ModalWorkspace.Content==null &&
            w.DialogViewport.Visibility==Visibility.Visible,"escape restores focus and standard dialog mode");
        Click(w.HelpButton);await Dialog("使用帮助");
        Need(w.ModalWorkspace.Content is HelpPanel {Topics.SelectedIndex:0,Scroll.VerticalOffset:0},"reopen from sidebar");
        Action("关闭");await Layout();
        Need(!w.Veil.IsVisible && w.HelpButton.IsKeyboardFocused,"close restores original focus");
        Click(w.HelpButton);await Dialog("使用帮助");
        Action("检查本机组件");await Dialog("组件检查通过");await Snap("health");Action("关闭");
        await Layout();
        Need(!w.Veil.IsVisible && w.HelpButton.IsKeyboardFocused,"component check restores focus");
        Console.WriteLine("PASS  five help topics, wide and compact layouts, scroll and focus, credits and component check");
    }
}
