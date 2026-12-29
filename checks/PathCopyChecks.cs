using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Desktop;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task PathCopyChecks()
    {
        const ModifierKeys full=ModifierKeys.Control|ModifierKeys.Shift;
        var writes=new List<string>();
        MainWindow.PathDrive? mount=null;
        int checks=0;
        MainWindow.PathDrive Ready()=>new(new object(),'R',()=>Interlocked.Increment(ref checks));
        var grid=w.Listing;
        w.PathCapture=new(()=>mount,writes.Add);
        void OpenMenu()=>grid.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        static void Invoke(MenuItem command)=>command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        async Task Send(ModifierKeys modifiers)
        {
            Need(w.TryPathKey(Key.C,modifiers),"list owns path key");
            await w.PendingPathCopy;
        }
        async Task Race(System.Action invalidate,bool fromKeyboard=false)
        {
            using var gate=new ManualResetEventSlim();
            var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            mount=new(new object(),'R',()=>
            {
                started.SetResult();
                if(!gate.Wait(5000))throw new TimeoutException();
            });
            var prior=writes.Count;
            if(fromKeyboard)Need(w.TryPathKey(Key.C,full),"keyboard race starts in grid");
            else Invoke(w.CopyDriveMenu);
            var pending=w.PendingPathCopy;
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                invalidate();
            }
            finally{gate.Set();}
            await pending;
            Need(writes.Count==prior,"stale request published a path");
        }

        foreach(var bad in new[]{"",".","..","a.","a ","CON.txt","LPT¹.jpg",@"a\b","a/b","a:b","A\rB","A\nB",
            "a\u0085b","a\u2028b","a\u2029b","a\u202eb","a\ufeffb","a\u2066b","a\0b",new string('a',256)})
            Need(!MainWindow.SafeDriveName(bad),"reject ambiguous Windows component");
        Need(MainWindow.SafeDriveName("旅行 2026 🌊.raw"),"ordinary Unicode filename");
        w.ShowDevices([]);
        var metadata=Path.Combine(Root,"sample","Metadata.apfs");
        await w.OpenImageAsync(metadata);await w.PendingListing;
        OpenMenu();
        Need(!w.CopyDriveMenu.IsEnabled && !w.CopyVolumeMenu.IsEnabled && !w.RevealMenu.IsEnabled &&
            w.CopyVolumeMenu.InputGestureText=="Ctrl+C" && w.CopyDriveMenu.InputGestureText=="Ctrl+Shift+C",
            "menu presents both keys and disables empty selection");
        await w.Go(w.Current!.Find("精选")!);
        w.BrowseScope.SelectedIndex=1;
        w.TypeFilter.SelectedIndex=(int)TypeFilterKind.MultipleNames;
        await w.PendingListing;
        var first=grid.Items.Cast<FileRow>().Single(r=>r.Name=="入选.raw");
        var other=grid.Items.Cast<FileRow>().Single(r=>r.Name=="原片.raw");
        Need(MainWindow.PathTextLength([first,other],true)==first.Entry.Path.Length+other.Entry.Path.Length+6 &&
            MainWindow.PathTextLength([first],false)==first.Entry.Path.Length,"account for prefixes and line terminators");
        int copies=1+(16*1024*1024+2)/(first.Entry.Path.Length+4);
        try{MainWindow.PathTextLength(Enumerable.Repeat(first,copies),true);throw new InvalidOperationException("no clipboard size guard");}
        catch(IOException ex)when(ex.Message.Contains("32 MiB")){}
        grid.SelectedItem=first;
        grid.CurrentCell=new(first,grid.Columns[0]);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var cell=Rendered<DataGridCell>((DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(first))
            .Single(x=>x.Column==grid.Columns[0]);
        Need(cell.Focus() && grid.IsKeyboardFocusWithin,"keyboard focus in grid");
        Need(!w.CopyDriveMenu.IsEnabled && w.CopyVolumeMenu.IsEnabled && w.LocateEntryMenu.IsEnabled && !w.RevealMenu.IsEnabled,
            "unmounted volume and location available");
        await Send(full);
        Need(writes.Count==0 && w.ToastText.Text.Contains("请先只读挂载"),"no volume fallback");
        await Send(ModifierKeys.Control);
        Need(writes.SequenceEqual([@"\精选\入选.raw"]),"Ctrl+C keeps volume path");
        mount=Ready();
        OpenMenu();
        Need(w.CopyDriveMenu.IsEnabled && w.CopyDriveMenu.ToolTip.ToString()!.Contains("R:"),"ready current letter");
        await Send(full);
        Need(writes.Count==2 && writes.Last()==@"R:\精选\入选.raw" && checks==1,"single verified Windows path");
        grid.SelectedItems.Add(other);
        Need(!w.OpenEntryMenu.IsEnabled && !w.LocateEntryMenu.IsEnabled,"multi-select actions reflect scope");
        Invoke(w.CopyDriveMenu);await w.PendingPathCopy;
        Need(writes.Count==3 && writes.Last()=="R:\\精选\\入选.raw\r\nR:\\原片.raw" && checks==2 &&
            grid.SelectedItem==first && grid.SelectedItems.Count==2 && grid.CurrentCell.Item==first && cell.IsKeyboardFocused &&
            w.BrowseScope.SelectedIndex==1 && w.TypeFilter.SelectedIndex==(int)TypeFilterKind.MultipleNames &&
            w.Address.Text==@"\精选","two paths to same inode, scope and focus preserved");
        await Snap("path-copy-simulated");
        await Smallest("path-copy-simulated",grid,w.CopyButton);
        await Race(()=>
        {
            Need(w.Search.Focus(),"focus text field during pending transfer");
            Console.WriteLine($"Path copy handoff, active={w.IsActive}, search={w.Search.IsKeyboardFocusWithin}, grid={grid.IsKeyboardFocusWithin}");
        },fromKeyboard:true);
        Console.WriteLine($"Path copy return, active={w.IsActive}, search={w.Search.IsKeyboardFocusWithin}, grid={grid.IsKeyboardFocusWithin}");
        Need(w.Search.IsKeyboardFocusWithin && !w.TryPathKey(Key.C,full) && !w.TryPathKey(Key.C,ModifierKeys.Control),
            "text field keeps its own clipboard commands");
        Invoke(w.CopyVolumeMenu);await w.PendingPathCopy;
        Need(writes.Count==4 && writes.Last()=="\\精选\\入选.raw\r\n\\原片.raw","mounted Ctrl+C menu unchanged");
        mount=new(new object(),'R',()=>throw new IOException("模拟挂载已停止"));
        Invoke(w.CopyDriveMenu);await w.PendingPathCopy;
        Need(writes.Count==4 && w.ToastText.Text.Contains("模拟挂载已停止"),"drive verification failed closed");
        await Race(()=>mount=null);
        await Race(()=>mount=Ready());
        const string parent=@"C:\Example\APFS Reader 0123456789abcdef0123456789abcdef";
        var folder=new MainWindow.PathDrive(new object(),parent,()=>Interlocked.Increment(ref checks));
        Need(MainWindow.PathTextLength([first,other],parent.Length)==
            first.Entry.Path.Length+other.Entry.Path.Length+2+2*parent.Length,"each full prefix counts");
        mount=folder;
        OpenMenu();
        Need(w.CopyDriveMenu.IsEnabled && Equals(w.CopyDriveMenu.Header,"复制 Windows 路径") &&
            w.CopyDriveMenu.ToolTip.ToString()!.Contains("临时文件夹"),"folder path expiry hint");
        Invoke(w.CopyDriveMenu);await w.PendingPathCopy;
        string both=parent+@"\精选\入选.raw"+Environment.NewLine+parent+@"\原片.raw";
        Need(writes.Count==5 && writes.Last()==both && checks==3 && w.ToastText.Text.Contains("Windows 路径"),
            "current folder prefix on every line");
        await Race(()=>mount=mount! with {Prefix=parent});
        await Race(()=>grid.SelectedItems.Remove(other));
        await Race(()=>w.Search.Text="原片");
        await w.PendingListing;
        Need(!w.CopyDriveMenu.IsEnabled && grid.SelectedItems.Count==0,"new search clears selection");

        grid.SelectedIndex=0;
        Need(w.LocateEntryMenu.IsEnabled && w.LocateEntryMenu.Visibility==Visibility.Visible,"locate command visible");
        Invoke(w.LocateEntryMenu);await w.PendingListing;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(grid.SelectedItem is FileRow located && located.Entry==other.Entry && w.Address.Text==@"\" &&
            w.BrowseScope.SelectedIndex==0,"explicit location finds the exact selected path");

        await w.OpenImageAsync(Path.Combine(Root,"sample","Adversarial.apfs"));await w.PendingListing;
        await w.Go(w.Current!.Find("边界")!);
        var alias=grid.Items.Cast<FileRow>().First(r=>r.Entry.Renamed && r.Entry.Readable);
        var safe=grid.Items.Cast<FileRow>().First(r=>!r.Entry.Renamed && r.Entry.Readable);
        mount=Ready();
        grid.SelectedItem=alias;
        Need(!w.CopyDriveMenu.IsEnabled && w.CopyVolumeMenu.IsEnabled,"reject renamed display path");
        grid.SelectedItems.Add(safe);
        Invoke(w.CopyDriveMenu);await w.PendingPathCopy;
        Need(writes.Count==5 && w.ToastText.Text.Contains("未复制盘符路径"),"reject whole mixed batch");
        await w.OpenImageAsync(Path.Combine(Root,"fixtures","case_sensitive.img"));await w.PendingListing;
        grid.SelectedItem=grid.Items.Cast<FileRow>().Single(r=>r.Name=="symlink-dir");
        Need(!w.CopyDriveMenu.IsEnabled,"no symlink traversal");
        grid.SelectedItem=grid.Items.Cast<FileRow>().Single(r=>r.Name=="dir");
        Invoke(w.CopyDriveMenu);await w.PendingPathCopy;
        Need(writes.Count==6 && writes.Last()==@"R:\dir","folder path");
        await Race(()=>w.Current!.ConfirmReads("one","two"));
        await Until(()=>w.Reader!.Failed && grid.Items.Count==0,"source fault removed stale listing");
        OpenMenu();
        Need(!w.CopyDriveMenu.IsEnabled && !w.CopyVolumeMenu.IsEnabled && !w.RevealMenu.IsEnabled && writes.Count==6,"disconnect disables menu");
        Click(w.CloseSource);await Until(()=>w.Reader==null,"close path fixture");
        w.PathCapture=null;
        Console.WriteLine("PASS  path key/menu with memory sink and simulated mounts, focus, mixed selection, stale requests");
    }
}
