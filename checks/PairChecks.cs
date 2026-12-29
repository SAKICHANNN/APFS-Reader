using Apfs.Mount;
using System.IO;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task PairDialogs(bool includeMount)
    {
        var panel=w.Differences;
        var review=panel.Current!;
        if(MountRuntime.Version==null || DriveLetters.Choices().Count<2)
        {
            Need(!includeMount,"WinFsp and two free letters required for paired UI tests");
            return;
        }
        Click(panel.PairButton);await Dialog("并排挂载两个版本");
        var boxes=w.ModalContent.Children.OfType<Border>().Select(b=>b.Child)
            .OfType<DockPanel>().SelectMany(r=>r.Children.OfType<ComboBox>()).ToArray();
        Need(boxes.Length==2 && boxes[0].Name=="CurrentLetter" && boxes[1].Name=="ReferenceLetter" &&
            boxes[0].SelectedItem!=boxes[1].SelectedItem,"distinct presets");
        var commit=w.ModalButtons.Children.OfType<Button>().Last();
        Need(commit.IsEnabled,"pair enabled");
        var toggle=UncheckedStreams();
        toggle.IsChecked=true;
        await Snap("pair-select");
        await Smallest("pair-select",w.ModalButtons,w.DialogViewport,w.Dismiss,boxes[0],boxes[1]);
        await Smallest("pair-streams",()=>Need(toggle.IsChecked==true,"pair choice preserved on resize"),
            w.ModalButtons,w.DialogViewport,w.Dismiss,toggle);
        boxes[1].SelectedIndex=boxes[0].SelectedIndex;
        Need(!commit.IsEnabled,"duplicate drive blocked before commit");
        boxes[1].SelectedIndex=(boxes[0].SelectedIndex+1)%boxes[1].Items.Count;
        Need(commit.IsEnabled,"choice repaired");
        Action("取消");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(w.Reader!.Mount==null && review==panel.Current && panel.HashButton.IsEnabled,"cancel leaves comparison usable");
        if(!includeMount)return;
        Click(panel.PairButton);await Dialog("并排挂载两个版本");
        UncheckedStreams().IsChecked=true;
        Action("挂载两个只读盘");await Dialog("双盘已只读挂载",30000);
        var group=w.Reader.Mount!;
        var other=group.Reference!;
        Need(group.ResourceStreams && other.ResourceStreams,"explicit stream choice applies to both drives");
        Console.WriteLine($"pair {group.Letters} streams=on");
        Need(group.Ready && review==group.Comparison && !panel.HashButton.IsEnabled && !panel.ChangeButton.IsEnabled,
            "attached identity and locked view changes");
        Need(w.ModalButtons.Children.OfType<Button>().Count(b=>b.Content?.ToString()?.StartsWith("打开 ")==true)==2,
            "separate explorer choices");
        await Snap("pair-ready");
        await Smallest("pair-ready",w.ModalButtons,w.DialogViewport,w.Dismiss);
        Action("返回");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(panel.PairButton.IsEnabled && panel.StateTitle.Text=="双盘只读","dual actions reachable");
        await Snap("pair-hint");
        await Smallest("pair-hint",panel.PairButton,panel.QueryBox,panel.ChangeButton,panel.BackButton);
        Click(panel.BackButton);
        Need(w.MountedPanel.IsVisible && w.ExplorerButton.Content?.ToString()=="管理双盘…" &&
            w.QualityText.Text.Contains(other.Letter+":") && w.Alert.IsVisible && !w.VersionButton.IsEnabled,
            "main window reflects both drives and warns about historical version");
        await MountedReveal(group.Letter,pair:true);
        await Smallest("paired-main",w.MountedPanel,w.QualityPill,w.ExplorerButton,w.Alert,w.MountStatusButton);
        Click(w.MountStatusButton);await Dialog("挂载状态");
        Need(MountTotal(group.Letter)!=MountTotal(other.Letter),"separate counters for each drive");
        await Snap("pair-status");
        await Smallest("pair-status",w.ModalButtons,w.DialogViewport,w.Dismiss);
        Action("返回目录");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var entry=review.Diff.Rows.Single(r=>r.Reference?.ObjectId==111).Reference!;
        w.Address.Text=Path.Combine(other.Root,entry.Path.TrimStart('\\'));
        InputKey(w.Address,Key.Enter);
        await Until(()=>panel.IsVisible && panel.Selected?.Reference==entry,"route reference drive explicitly");
        Need(w.Reader.Mount==group && w.Reader.Catalog?.Historical==false,"reference path does not swap current tree");
        Click(panel.BackButton);
        w.Close();
        await Dialog("卸载 "+group.Letters);Action("返回");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(group.Ready && w.IsVisible,"cancel close retains both drives");
        Click(w.ExplorerButton);await Dialog("双盘已只读挂载");Action("卸载双盘…");
        await Dialog("卸载 "+group.Letters);Action("卸载");
        await Until(()=>!w.Veil.IsVisible && w.Reader.Mount==null && w.MountPanel.IsVisible &&
            DriveLetters.Free(other.Letter) && DriveLetters.Free(group.Letter),"release pair");
        Click(w.DiffButton);
        Need(panel.IsVisible && review==panel.Current && panel.ChangeButton.IsEnabled,"unmounted review retained");
        Click(panel.PairButton);await Dialog("并排挂载两个版本");
        UncheckedStreams();Action("挂载两个只读盘");
        await Dialog("双盘已只读挂载",30000);
        var again=w.Reader.Mount!;
        Need(!again.ResourceStreams && !again.Reference!.ResourceStreams,"pair stream setting resets on next mount");
        Console.WriteLine($"pair {again.Letters} streams=off");
        await Task.Run(again.Reference!.Dispose);
        await Until(()=>!again.IsMounted && !w.Veil.IsVisible && w.Reader.Mount==null && panel.ChangeButton.IsEnabled,
            "lost drive dismisses stale pair dialog");
        Need(!w.Reader.Failed && DriveLetters.Free(again.Letter) && DriveLetters.Free(again.Reference.Letter),
            "unexpected host stop did not leave stale drive");
        ((RadioButton)panel.Scopes.Children[3]).IsChecked=true;
        await panel.PendingFilter;
        Console.WriteLine("PASS  dual mount UI, versioned address bar, release, close cancellation, loss of one host");
    }
}
