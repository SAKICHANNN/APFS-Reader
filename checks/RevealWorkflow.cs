using Apfs.Desktop;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.IO;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Use real WinFsp handles and real Shell PIDLs. Replace the last call,
    // so unattended tests cannot open a window or start an associated app.
    static async Task MountedReveal(char? letter,bool pair=false)
    {
        Need(w.PathCapture==null && w.RevealCapture==null,"capture boundaries");
        var grid=w.Listing;
        var catalog=w.Current!;
        var output=new List<string>();
        int Observe(string path)
        {
            if(w.Dispatcher.CheckAccess())throw new InvalidOperationException("The Shell call must run off the UI thread");
            lock(output)output.Add(path);
            return 0;
        }
        void Select(FileRow row)
        {
            grid.SelectedItem=row;
            grid.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        }
        void Invoke()=>w.RevealMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        async Task Check(FileRow row)
        {
            Select(row);
            Need(w.RevealMenu.IsEnabled && w.RevealMenu.InputGestureText=="Ctrl+Enter","menu on actual current drive");
            var n=output.Count;
            Invoke();
            var pending=w.PendingReveal;
            Invoke();
            Need(pending==w.PendingReveal,"double activation cannot replace pending request");
            await pending.WaitAsync(TimeSpan.FromSeconds(12));
            Need(output.Count==n+1 && output[^1]==letter+":"+row.Entry.Path,
                "unique PIDL for mounted item "+row.Name+" "+w.ToastText.Text);
        }
        try
        {
            w.RevealCapture=new(Observe);
            await w.PendingListing;
            if(pair)
            {
                var first=grid.Items.Cast<FileRow>().First(r=>MainWindow.SafeDrivePath(r.Entry));
                await Check(first);
                Console.WriteLine("PASS  paired drive reveal uses the current edition only");
                return;
            }
            var folder=grid.Items.Cast<FileRow>().Single(r=>r.Entry==catalog.Find("dir"));
            if(!letter.HasValue)
            {
                Select(folder);
                Need(!w.RevealMenu.IsEnabled,"detached menu");
                Invoke();await w.PendingReveal;
                Need(output.Count==0 && w.ToastText.Text.Contains("只读挂载"),"detached selection blocked");
                return;
            }
            await Check(folder);
            await w.Go(folder.Entry,false);
            var file=grid.Items.Cast<FileRow>().Single(r=>r.Entry==catalog.Find("dir/resourcefork"));
            await Check(file);
            grid.CurrentCell=new(file,grid.Columns[0]);
            grid.ScrollIntoView(file);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var cell=Rendered<DataGridCell>((DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(file))
                .Single(x=>x.Column==grid.Columns[0]);
            Need(cell.Focus() && grid.IsKeyboardFocusWithin,"focus for Ctrl+Enter");
            Need(!w.TryRevealKey(Key.Enter,ModifierKeys.None) && !w.TryRevealKey(Key.Enter,ModifierKeys.Alt),
                "other Enter actions stay available");
            Need(w.TryRevealKey(Key.Enter,ModifierKeys.Control),"reveal shortcut");
            await w.PendingReveal;
            Need(output.Count==3 && output[1]==output[2] && grid.SelectedItem==file,
                "key and menu identify the same file");
            var once=w.PendingReveal;
            Need(w.TryRevealKey(Key.Enter,ModifierKeys.Control,true) && w.PendingReveal==once,"key repeat suppressed");
            async Task Race(System.Action change)
            {
                Select(file);
                bool reached=false;
                w.RevealCapture=new(Observe,()=>w.Dispatcher.Invoke(()=>
                {
                    reached=true;
                    change();
                }));
                Invoke();
                await w.PendingReveal.WaitAsync(TimeSpan.FromSeconds(12));
                await Until(()=>!ExplorerSelection.Busy,"release canceled shell worker");
                Need(reached && output.Count==3,"abandoned selection cannot send to Shell");
            }
            await Race(()=>{grid.SelectedItem=null;grid.SelectedItem=file;});
            await Race(()=>{Click(w.HomeButton);Click(w.CurrentButton);});
            w.RevealCapture=new(Observe);
            Select(file);
            grid.SelectedItems.Add(grid.Items.Cast<FileRow>().First(r=>r.Entry!=file.Entry));
            grid.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            Need(!w.RevealMenu.IsEnabled,"multiple items are never sent as a single target");
            Invoke();await w.PendingReveal;
            Need(output.Count==3,"multiple choice dispatch suppressed");
            await w.Go(catalog.Root,false);
            Console.WriteLine("PASS  directory, file and keyboard PIDLs, repeated keys, abandoned selection, home switch and multi-select");
        }
        finally
        {
            grid.SelectedItem=null;
            w.RevealCapture=null;
        }
    }

    static async Task DeniedStatus()
    {
        await w.OpenImageAsync(Path.Combine(Root,"sample","IdentityWarnings.apfs"));await w.PendingListing;
        var session=w.Reader!;
        Click(w.AttachButton);await Dialog("确认挂载受限目录");
        Need(Rendered<TextBlock>(w.ModalContent).Any(x=>x.Text.Contains("已拦截 2 条") &&
            x.Text.Contains("2 条路径的名称与归属待核对")),"pre-mount warning contains separate path counts");
        Action("只读挂载");
        await Until(()=>session.Mount is {Ready:true} && !w.Veil.IsVisible,"mount identity warnings",30000);
        var group=session.Mount!;
        var weak=w.Listing.Items.Cast<FileRow>().Single(r=>r.Entry==session.Catalog!.Find("待核对.txt"));
        w.Listing.SelectedItem=weak;
        w.Listing.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Need(!w.RevealMenu.IsEnabled && !w.CopyDriveMenu.IsEnabled,"uncertain path cannot be sent to Explorer");
        Click(w.MountStatusButton);await Dialog("挂载状态");
        var total=MountTotal(group.Letter);
        long before=group.Counters.DeniedDataRequests;
        await Task.Run(()=>
        {
            try
            {
                using var stream=File.OpenRead(Path.Combine(group.Root,"冲突甲.txt"));
                throw new InvalidOperationException("identity conflict allowed");
            }
            catch(IOException ex)when((ex.HResult&0xffff)==1392){}
        });
        await Until(()=>group.Counters.DeniedDataRequests>before &&
            total.Text.Contains($"拒读 {group.Counters.DeniedDataRequests:N0} 次") && total.Text.Contains("异常 0 次"),
            "denial and exception counts update independently");
        Need(Rendered<TextBlock>(w.ModalContent).Any(x=>AutomationProperties.GetAutomationId(x)=="MountDenied"+group.Letter &&
            x.Text.Contains("正文") && x.IsVisible),"denial kind visible");
        await Snap("mount-denied");
        await Smallest("mount-denied",w.ModalButtons,w.DialogViewport,total);
        Action("卸载…");await Dialog("卸载 "+group.Letters);Action("卸载");
        await Until(()=>session.Mount==null && !w.Veil.IsVisible && Apfs.Mount.DriveLetters.Free(group.Letter),
            "denied fixture released",30000);
        Console.WriteLine("PASS  mounted name warnings and live policy refusal versus exception count");
    }
}
