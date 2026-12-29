using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Core;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task TagWorkflow()
    {
        async Task Load(string image)
        {
            await w.OpenImageAsync(Path.Combine(Root,"sample",image+".apfs"));await w.PendingListing;
            Need(w.Current is not null && !w.Veil.IsVisible,"new tag volume ready");
        }
        static string Title(Entry entry)=>entry.IsFolder?"文件夹详情":"文件详情";
        static Button? ReaderButton()=>((EntryPanel)w.ModalWorkspace.Content).Overview.Children
            .OfType<Button>().SingleOrDefault(b=>AutomationProperties.GetAutomationId(b)=="ReadFinderTags");
        static string Text()=>string.Join("\n",w.ModalContent.Children.OfType<TextBlock>().Select(t=>t.Text));
        static (string Name,string Color)[] Labels()
        {
            var tiles=w.ModalContent.Children.OfType<WrapPanel>().Single(x=>x.Name=="TagTiles");
            return tiles.Children.OfType<Border>().Select((b,i)=>
            {
                var panel=((DockPanel)b.Child).Children.OfType<StackPanel>().Single();
                var box=panel.Children.OfType<TextBox>().Single();
                var color=panel.Children.OfType<TextBlock>().Single();
                Need(box.IsReadOnly && AutomationProperties.GetAutomationId(box)=="TagName"+i &&
                     AutomationProperties.GetName(box).Contains(box.Text) && AutomationProperties.GetName(box).Contains(color.Text),
                     "tag is selectable and the accessible label conveys color");
                return (box.Text,color.Text);
            }).ToArray();
        }
        await Load("FinderTagsClean");
        Need(!w.Current!.NeedsAttention,"tag sample has no risk");
        var first=w.Current.Find("精选.CR3")!;
        var task=w.Details(first);
        await Dialog(Title(first));
        var original=(EntryPanel)w.ModalWorkspace.Content;
        var show=ReaderButton()!;
        await Snap("tags-detail");
        await Smallest("tags-detail",show,w.ModalButtons);
        Click(show);await Dialog("Finder 标签  ·  7");
        var labels=Labels();
        Need(labels.Select(t=>t.Name).SequenceEqual(["精选","待修","北海道 🌊","归档","e\u0301","蓝色","自定义"]) &&
            labels[3].Color.Contains("无色") && labels[5].Color=="未记录色码" && labels[6].Color.Contains("未知颜色") &&
            labels[6].Color.Contains("9") && Text().Contains("两次读取"),"original names, suffixes, unknown and unspecified");
        await Snap("tags");
        await Smallest("tags",()=>
        {
            Need(w.DialogViewport.ScrollableHeight>0 && w.DialogViewport.ScrollableWidth==0,"tag list scrolls vertically only");
        },w.DialogViewport,w.ModalButtons);
        Action("返回详情");await Dialog(Title(first));
        Need(w.ModalWorkspace.Content==original && ReaderButton()==show && original.Pages.Items.Count==4,"restore same details");
        Click(show);await Dialog("Finder 标签  ·  7");Click(w.Dismiss);await Dialog(Title(first));
        Action("关闭");await task;
        foreach(var (path,count) in new[]{("导出.TIF",7),("空列表.txt",0),("色码.txt",8),("拍摄",1),("拍摄/样片.NEF",4),("无标签.JPG",-1)})
        {
            var item=w.Current!.Find(path)!;
            task=w.Details(item);await Dialog(Title(item));
            if(count<0)Need(ReaderButton()==null,"no action for unrelated attributes");
            else
            {
                Click(ReaderButton()!);await Dialog($"Finder 标签  ·  {count}");
                if(count==0)Need(Text().Contains("列表为空") && !w.ModalContent.Children.OfType<WrapPanel>().Any(),"empty array");
                else
                {
                    var rows=Labels();
                    Need(rows.Length==count,"all tags");
                    if(count==7)Need(rows.SequenceEqual(labels),"XML and binary labels match");
                    if(count==4)Need(rows[0]==rows[3] && rows[1].Name=="原片/北" && rows[2].Name==@"..\旁片",
                        "duplicates and separators are labels, not paths");
                    if(count==8)Need(rows.Select((t,i)=>t.Color.Contains("色码 "+i)).All(ok=>ok),"all stored colors");
                }
                Action("返回详情");await Dialog(Title(item));
            }
            Action("关闭");await task;
        }
        await Load("FinderTags");
        Need(w.Current!.NeedsAttention,"partial sample");
        foreach(var (path,error) in new[]{("精选.CR3",""),("过大.txt","64 KiB"),("损坏.txt","无法解析"),("异常方向.txt","无法解析")})
        {
            var item=w.Current!.Find(path)!;
            task=w.Details(item);await Dialog(Title(item));
            Click(ReaderButton()!);await Dialog("确认读取标签");
            if(error.Length==0)
            {
                await Snap("tags-confirm");
                Action("返回");await Dialog(Title(item));Click(ReaderButton()!);await Dialog("确认读取标签");
                Action("读取标签");await Dialog("Finder 标签  ·  7");
                Need(Labels().SequenceEqual(labels),"consented partial volume");
                Action("返回详情");
            }
            else
            {
                Action("读取标签");await Dialog("操作没有完成");
                Need(Text().Contains(error) && !w.ModalContent.Children.OfType<WrapPanel>().Any(),"failed read shows no stale tags");
                Action("关闭");
            }
            await Dialog(Title(item));Action("关闭");await task;
        }
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Click(w.CloseSource);await Until(()=>w.Reader==null,"close tags volume");
        Console.WriteLine("PASS  WPF Finder tags, explicit read, round trip, directory, empty and absent, limits and errors");
    }
}
