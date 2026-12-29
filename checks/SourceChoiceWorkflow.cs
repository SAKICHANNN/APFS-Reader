using System.IO;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Core;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task SourceChoiceWorkflow()
    {
        await w.PendingListing;
        var session=w.Reader!;
        var cat=w.Current!;
        Need(session is {Device:null,Mount:null,Failed:false} && session.Location==Session.DemoPath &&
            w.ListingTitle.Text=="根目录" && w.Local.Current==null && !w.Veil.IsVisible,"fresh unmounted demo");
        static string Fact(Border facts,string label)=>((Grid)facts.Child).Children.OfType<TextBox>()
            .Single(x=>AutomationProperties.GetName(x)==label).Text;
        static ComboBox Options()=>w.ModalContent.Children.OfType<ComboBox>().Single();
        static Border Details()=>(Border)w.ModalContent.Children.OfType<ContentControl>().Single().Content;
        static void Identity(Border details,VolumeHeader expected)
        {
            Need(Fact(details,"卷名")==expected.Name && Fact(details,"卷 UUID")==expected.Uuid.ToString("D") &&
                Fact(details,"卷对象 ID")==expected.Id.ToString() && Fact(details,"更新时间")==Display.Stamp(expected.ModifiedUtc),
                "identity follows the selected volume");
        }

        // Identical names, roles, counts and versions. Never pass these headers to Read.
        var a=cat.Volume with {Name="同名相册",Id=100,Uuid=Guid.NewGuid()};
        var b=a with {Id=101,Uuid=Guid.NewGuid()};
        var blocked=a with {Id=102,Uuid=Guid.NewGuid(),Unsupported="此卷已加密。"};
        var pick=w.PickVolume(session,[blocked,a,b],42);
        await Dialog("选择 APFS 卷");
        Need(Options().SelectedIndex==1 && Options().Items[1].ToString()!=Options().Items[2].ToString(),
            "first supported volume and distinguishable choices");
        Identity(Details(),a);
        Choice(2);Identity(Details(),b);
        Choice(0);Action("继续");
        await Dialog("暂时无法读取此卷");
        Identity(w.ModalContent.Children.OfType<Border>().Single(),blocked);
        Need(w.ModalContent.Children.OfType<TextBlock>().Any(t=>t.Text==blocked.Unsupported),"show the actual reason");
        Action("返回选卷");await Dialog("选择 APFS 卷");
        Need(!pick.IsCompleted && Options().Items.Count==3,"retry stays in the same choice");
        Choice(2);Identity(Details(),b);Action("继续");
        Need(ReferenceEquals(await pick,b),"exact header after retry");
        pick=w.PickVolume(session,[blocked,a],42);
        await Dialog("选择 APFS 卷");Choice(0);Action("继续");
        await Dialog("暂时无法读取此卷");Action("取消");
        Need(await pick==null,"cancel does not fall back to another volume");
        pick=w.PickVolume(session,[blocked],42);
        await Dialog("暂时无法读取此卷");Action("知道了");
        Need(await pick==null,"one unsupported volume has no retry loop");

        var many=Enumerable.Range(0,17).Select(i=>a with {Id=(ulong)(300+i),Uuid=Guid.NewGuid()}).ToArray();
        pick=w.PickVolume(session,many,42);
        await Dialog("选择 APFS 卷");
        var query=(TextBox)w.ModalContent.Children.OfType<Border>().Single().Child;
        query.Text="无此卷";
        Need(Options().SelectedIndex<0 && !w.ModalButtons.Children[1].IsEnabled &&
            w.ModalContent.Children.OfType<ContentControl>().Single().Content==null,"no stale choice when filter is empty");
        query.Text=many[14].Uuid.ToString("D").ToUpperInvariant();
        Need(Options().Items.Count==1 && w.ModalButtons.Children[1].IsEnabled,"filter by UUID");
        Identity(Details(),many[14]);Action("继续");
        Need(ReferenceEquals(await pick,many[14]) && w.Reader==session && w.Current==cat,
            "filtered selection preserves exact source identity without changing the session");

        string empty=Path.Combine(Root,"scratch","source-choice",Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        w.Listing.UnselectAll();
        await w.LocalPreview(cat.Root,empty);await w.Local.PendingFilter;
        var saved=w.Local.Current!;
        Need(w.Local.IsVisible && saved.Source==cat.Root,"root comparison saved");
        Click(w.Local.BackButton);
        async Task CheckNew(Entry entry)
        {
            Need(!w.TryLocalKey(Key.L,ModifierKeys.Control) &&
                w.TryLocalKey(Key.L,ModifierKeys.Control|ModifierKeys.Shift),"only Ctrl+Shift+L starts a local comparison");
            await Dialog("对照本地副本");
            Need(Fact(w.ModalContent.Children.OfType<Border>().Single(),"卷内路径")==entry.Path &&
                w.ModalContent.Children.OfType<TextBlock>().Any(t=>t.Text.Contains("新预检成功后")),
                "new comparison targets the current source and warns about replacing results");
            Action("取消"); // Stop before the system picker.
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(!w.Local.IsVisible && ReferenceEquals(w.Local.Current,saved),"cancel preserves previous comparison");
            Click(w.LocalButton);
            Need(w.Local.IsVisible && ReferenceEquals(w.Local.Current,saved) && !w.Veil.IsVisible,
                "results button still shows previous comparison");
            Click(w.Local.BackButton);
        }
        var selected=w.Listing.Items.Cast<FileRow>().Single(r=>r.Name=="欢迎使用.txt");
        w.Listing.SelectedItem=selected;
        await CheckNew(selected.Entry);
        var folder=cat.Find("旅行手记")!;
        await w.Go(folder,false);w.Listing.UnselectAll();
        await CheckNew(folder);
        w.CloseLocal(true);await w.Go(cat.Root,false);
        Need(w.Local.Current==null && w.Current==cat && w.Reader==session && session.Mount==null &&
            !w.Veil.IsVisible && w.ListingTitle.Text=="根目录","restore demo browser");
        Console.WriteLine("PASS  volume identities, retry, UUID filter, new local comparison vs previous result");
    }
}
