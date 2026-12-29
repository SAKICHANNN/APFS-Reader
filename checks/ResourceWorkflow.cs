using System.IO;
using System.Security.Cryptography;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Apfs.Mount;
using Apfs.Desktop;
using System.Windows;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static CheckBox UncheckedStreams()
    {
        var option=w.ModalContent.Children.OfType<CheckBox>()
            .Single(c=>AutomationProperties.GetAutomationId(c)=="IncludeResourceStreams");
        Need(option.IsEnabled && option.IsChecked==false && AutomationProperties.GetHelpText(option).Contains("AFP_Resource"),
            "each resource option starts off and explains stream compatibility");
        return option;
    }

    static TextBlock MountTotal(char letter)=>Rendered<TextBlock>(w.ModalContent)
        .Single(t=>AutomationProperties.GetAutomationId(t)=="MountTotal"+letter);

    static async Task MountedDirectoryPath(char? letter)
    {
        Need(w.PathCapture==null,"no external clipboard capture");
        var clipboard=new List<string>();
        w.PathCapture=new(w.LivePathDrive,clipboard.Add);
        try
        {
            var listing=w.Listing;
            var dir=listing.Items.OfType<FileRow>().Single(r=>r.Entry==w.Current!.Find("dir"));
            listing.SelectedItem=dir;
            listing.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            Need(w.CopyDriveMenu.IsEnabled==letter.HasValue,"drive path command follows actual mount");
            if(letter.HasValue)
            {
                w.CopyDriveMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await w.PendingPathCopy;
                Need(clipboard.Count==1 && clipboard[0]==letter.Value+@":\dir" &&
                    Directory.Exists(clipboard[0]) && File.Exists(Path.Combine(clipboard[0],"resourcefork")),
                    "actual Windows directory and current mount use the same path");
            }
            else Need(clipboard.Count==0,"drive path not produced after detach");
            Console.WriteLine("PASS  real mount path with memory clipboard  "+(letter?.ToString()??"detached"));
        }
        finally{w.Listing.SelectedItem=null;w.PathCapture=null;}
    }

    static async Task ResourceWorkflow(bool mount)
    {
        await w.OpenImageAsync(Path.Combine(Root,"fixtures","case_sensitive.img"));await w.PendingListing;
        var session=w.Reader!;
        var catalog=w.Current!;
        var entry=catalog.Find("dir/resourcefork")!;
        byte[] expected="Resource fork data\n"u8.ToArray();
        Need(entry.Length==0 && entry.Resource is {Readable:true,Length:19} &&
            catalog.ComputeHash(entry,attribute:entry.Resource)==Convert.ToHexStringLower(SHA256.HashData(expected)),
            "public fixture has a zero-byte primary and the known 19-byte fork");
        if(!w.MountOptions.IsEnabled)
        {
            Need(!mount,"WinFsp and a free drive letter required");
            return;
        }
        await Smallest("resource-controls",w.MountOptions,w.AttachButton,w.LetterChoice);
        var selected=((string)w.LetterChoice.SelectedItem)[0];
        Need(DriveLetters.Free(selected),"only use a free drive letter");
        Click(w.MountOptions);await Dialog("只读挂载选项");
        var toggle=UncheckedStreams();
        toggle.IsChecked=true;
        await Snap("resource-options");
        await Smallest("resource-options",w.DialogViewport,w.ModalButtons,toggle);
        Action("取消");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(session.Mount==null && !w.Veil.IsVisible && DriveLetters.Free(selected),"cancel did not mount");
        if(!mount)return;

        foreach(bool enabled in new[]{false,true})
        {
            var letter=((string)w.LetterChoice.SelectedItem)[0];
            Need(DriveLetters.Free(letter) && w.Reader==session && w.Current==catalog,"free letter on original fixture");
            if(enabled)
            {
                Click(w.MountOptions);await Dialog("只读挂载选项");
                UncheckedStreams().IsChecked=true;
                Action("只读挂载");
            }
            else
            {
                Click(w.AttachButton);
                if(catalog.NeedsAttention){await Dialog("确认挂载受限目录");Action("只读挂载");}
            }
            await Until(()=>w.MountedPanel.IsVisible && !w.Veil.IsVisible,"single drive mounted",30000);
            var group=session.Mount!;
            Need(group.Ready && group.Reference==null && group.Letter==letter && group.ResourceStreams==enabled &&
                w.MountStatusButton.IsEnabled && w.MountStatusButton.IsVisible,"single mount mode and status");
            Console.WriteLine($"mounted {group.Letters} streams={enabled}");
            await MountedDirectoryPath(letter);
            await MountedReveal(letter);
            group.Check();
            var path=Path.Combine(group.Root,@"dir\resourcefork");
            Need(File.ReadAllBytes(path).Length==0,"primary remains empty");
            var stream=path+":AFP_Resource";
            Click(w.MountStatusButton);await Dialog("挂载状态");
            var totals=MountTotal(letter);
            var setting=Rendered<TextBox>(w.ModalContent).Single(t=>AutomationProperties.GetName(t)=="Mac 资源分支");
            Need(enabled?setting.Text.Contains("AFP_Resource"):setting.Text=="关闭","status describes actual stream policy");
            if(enabled)
            {
                var activity=Rendered<TextBlock>(w.ModalContent).Single(t=>
                    AutomationProperties.GetAutomationId(t)=="MountActivity"+letter);
                string previous=totals.Text,priorActivity=activity.Text;
                group.Check();
                using(var file=File.OpenRead(stream))
                {
                    byte[] bytes=new byte[expected.Length];
                    file.ReadExactly(bytes);
                    Need(file.Length==expected.Length && bytes.SequenceEqual(expected),"exact AFP_Resource bytes");
                    await Until(()=>totals.Text!=previous && activity.Text!=priorActivity &&
                        group.Counters.BytesRead>=bytes.Length,"status timer updates data and activity while reading");
                    Console.WriteLine($"timer {previous} => {totals.Text}; {priorActivity} => {activity.Text}");
                    await Snap("resource-activity");
                    await Smallest("resource-activity",w.ModalButtons,w.DialogViewport,totals,activity);
                    Action("卸载…");await Dialog("卸载 "+group.Letters);
                    Need(Rendered<TextBlock>(w.ModalContent).Any(t=>AutomationProperties.GetAutomationId(t)=="ActiveAtStop"+letter),
                        "recent activity shown before detach");
                    await Snap("resource-unmount");
                    Action("返回");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                }
            }
            else
            {
                group.Check();
                try
                {
                    using var unexpected=File.OpenRead(stream);
                    throw new InvalidOperationException("resource stream visible on default mount");
                }
                catch(IOException ex)when((ex.HResult&0xffff) is 2 or 3 or 123){}
                await Snap("resource-disabled");
                Action("卸载…");await Dialog("卸载 "+group.Letters);
                Action("返回");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
            Need(group.Ready && group.Counters.Errors==0,"no unexpected host error");
            Need(session.Mount==group && group.Ready && !w.Veil.IsVisible && !DriveLetters.Free(letter),"cancel keeps mount");
            group.Check();
            Click(w.MountStatusButton);await Dialog("挂载状态");
            Action("卸载…");await Dialog("卸载 "+group.Letters);Action("卸载");
            await Until(()=>!w.Veil.IsVisible && session.Mount==null && !group.IsMounted &&
                w.MountPanel.IsVisible && !w.MountStatusButton.IsVisible && DriveLetters.Free(letter),"single drive released",30000);
            Need(!session.Failed && w.Current==catalog && group.Counters.Activity.OpenReadHandles==0,
                "clean host release without closing the catalog");
            await MountedDirectoryPath(null);
            await MountedReveal(null);
            Console.WriteLine($"released {group.Letters}");
        }
        Click(w.MountOptions);await Dialog("只读挂载选项");
        UncheckedStreams();Action("取消");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(session.Mount==null && !w.Veil.IsVisible,"resource opt-in did not persist");
        Console.WriteLine("PASS  default mount, explicit AFP_Resource, status timer, cancellation and release");
    }
}
