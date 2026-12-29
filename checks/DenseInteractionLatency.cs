using System.Collections.Specialized;
using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Desktop;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Extra phases after the unchanged --latency sequence. Report observations
    // without timing gates. No forced collection or retained-heap inference.
    static async Task DenseInteractionLatency()
    {
        var grid=w.Listing;
        using var process=Process.GetCurrentProcess();
        async Task Measure(string phase,Func<Task> action)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var hooks=w.Dispatcher.Hooks;
            DispatcherOperation? active=null;
            double start=0,longest=0,gap=0,previous=0;
            var watch=new Stopwatch();
            double Time()=>watch.Elapsed.TotalMilliseconds;
            void Begin(object? _,DispatcherHookEventArgs e)
            {
                if(active!=null)return;
                active=e.Operation;
                start=Time();
            }
            void End(object? _,DispatcherHookEventArgs e)
            {
                if(active!=e.Operation)return;
                longest=Math.Max(longest,Time()-start);
                active=null;
            }
            void Pulse()
            {
                double now=Time();
                gap=Math.Max(gap,now-previous);
                previous=now;
            }
            var beat=new DispatcherTimer(DispatcherPriority.Input){Interval=TimeSpan.FromMilliseconds(12)};
            beat.Tick+=(_,_)=>Pulse();
            hooks.OperationStarted+=Begin;
            hooks.OperationCompleted+=End;
            beat.Start();
            try
            {
                const double MiB=1024*1024;
                long total=GC.GetTotalAllocatedBytes(true),sta=GC.GetAllocatedBytesForCurrentThread();
                watch.Start();
                var pending=action();
                double sync=Time();
                await pending;
                double ready=Time();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Pulse();
                double idle=Time();
                double ui=(GC.GetAllocatedBytesForCurrentThread()-sta)/MiB;
                double allocated=(GC.GetTotalAllocatedBytes(true)-total)/MiB;
                double heap=GC.GetTotalMemory(false)/MiB;
                process.Refresh();
                Console.WriteLine(FormattableString.Invariant(
                    $"Dense {phase,-19} sync={sync:F1} ready={ready:F1} idle={idle:F1} callback={Math.Max(sync,longest):F1} gap={gap:F1} sta={ui:F1} alloc={allocated:F1} heap={heap:F1} rss={process.WorkingSet64/MiB:F1} rows={grid.Items.Count} selected={grid.SelectedItems.Count} focus={grid.IsKeyboardFocusWithin}"));
            }
            finally
            {
                beat.Stop();
                hooks.OperationStarted-=Begin;
                hooks.OperationCompleted-=End;
            }
        }

        Console.WriteLine("Dense extras: wall ms (including stalls), longest synchronous UI call or dispatcher callback, 12ms input heartbeat gap; MiB STA/process allocations, managed heap and working set at idle");
        const int count=100000;
        Need(grid.Items.Count==count && grid.SelectedItems.Count==0,"dense latency starting point");
        var first=(FileRow)grid.Items[0];
        var current=(FileRow)grid.Items[321];
        var column=grid.Columns[0];
        await Measure("focus-row",async ()=>
        {
            grid.ScrollIntoView(current);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            grid.SelectedItem=current;
            grid.CurrentCell=new(current,column);
            var row=(DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(current);
            Need(Rendered<DataGridCell>(row).Single(c=>c.Column==column).Focus(),"keyboard focus before select all");
        });
        await Measure("select-full",()=>{grid.SelectAll();return Task.CompletedTask;});
        Need(grid.SelectedItems.Count==count && w.CopyButton.IsEnabled,"all selected for copy");
        var primary=grid.SelectedItem;
        var selection=grid.SelectedItems.Cast<FileRow>().ToArray();
        for(int repeat=0;repeat<2;repeat++)
        {
            await Measure(repeat==0?"sort-full-down":"sort-full-up",()=>w.OrderByColumn(column));
            Need(grid.Items[repeat==0?count-1:0]==first && grid.SelectedItem==primary && grid.CurrentCell.Item==current &&
                grid.CurrentCell.Column==column && grid.SelectedItems.Count==count && w.CopyButton.IsEnabled &&
                grid.SelectedItems.Cast<FileRow>().SequenceEqual(selection) &&
                selection.ToHashSet().SetEquals(grid.Items.Cast<FileRow>()) && VisualRows(grid)<160,
                "full sort: exact primary, current cell, all paths, virtualization and copy scope");
            Need(Keyboard.FocusedElement is DataGridCell cell && cell.DataContext==current && cell.Column==column,
                "full sort restores keyboard focus to the same row and column");
            Console.WriteLine("Dense focus cell matches current: True");
        }
        Need(w.Search.Focus(),"focus search");
        await Measure("rapid-after-full",()=>
        {
            w.Search.Text="相片";var a=w.PendingListing;
            w.Search.Text=".jpg";var b=w.PendingListing;
            w.Search.Text="098764";
            return Task.WhenAll(a,b,w.PendingListing);
        });
        Need(grid.Items.Count==1 && grid.SelectedItems.Count==0 && !w.CopyButton.IsEnabled &&
            ((FileRow)grid.Items[0]).Name.Contains("098764") && w.Search.IsKeyboardFocusWithin,"quick edits clear previous selection");
        await Measure("clear-search",()=>{w.Search.Clear();return w.PendingListing;});
        Need(grid.Items.Count==count && !w.CopyButton.IsEnabled,"clear restores full scope");
        await Measure("sort-empty",()=>w.OrderByColumn(column));
        Need(w.Search.IsKeyboardFocusWithin && grid.Items[^1] is FileRow tail && tail!=first && tail.Entry==first.Entry && grid.SelectedItems.Count==0 && !w.CopyButton.IsEnabled,
            "fresh results and no selected items");
        await Measure("whole-search",()=>
        {
            w.BrowseScope.SelectedIndex=1;
            w.Search.Text="098764";
            return w.PendingListing;
        });
        Need(grid.Items.Count==1,"one whole-volume result");
        grid.SelectedIndex=0;
        var match=((FileRow)grid.SelectedItem).Entry;
        await Measure("locate-hit",()=>{Click(w.LocateButton);return w.PendingListing;});
        Need(grid.Items.Count==count && grid.SelectedItems.Count==1 && grid.SelectedItem is FileRow located &&
            located.Entry==match && grid.CurrentCell.Item==located && w.CopyButton.IsEnabled &&
            w.BrowseScope.SelectedIndex==0 && w.Search.Text=="" && VisualRows(grid)<160,"locate exact entry and copy scope");
        await Measure("sort-one",()=>w.OrderByColumn(column));
        Need(grid.SelectedItems.Count==1 && grid.SelectedItem is FileRow sorted && sorted.Entry==match &&
            grid.CurrentCell.Item==sorted && w.CopyButton.IsEnabled && VisualRows(grid)<160,"one selected path preserved");

        // Enqueue target changes during the actual view reset. Input queued
        // before recycling finishes must take priority over focus recovery.
        foreach(bool type in new[]{false,true})
        {
            var item=(FileRow)grid.SelectedItem;
            grid.CurrentCell=new(item,grid.Columns[2]);
            grid.ScrollIntoView(item);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var row=(DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(item);
            Need(Rendered<DataGridCell>(row).Single(c=>c.Column==grid.Columns[2]).Focus(),"focus size cell");
            Task? input=null;
            void OnReset(object? _,NotifyCollectionChangedEventArgs e)
            {
                if(input!=null || e.Action!=NotifyCollectionChangedAction.Reset)return;
                input=w.Dispatcher.InvokeAsync(()=>
                {
                    Need(w.Search.Focus(),"queued search focus");
                    if(type)w.Search.Text="019876";
                },DispatcherPriority.Input).Task;
            }
            var changes=(INotifyCollectionChanged)grid.Items;
            changes.CollectionChanged+=OnReset;
            try{await w.OrderByColumn(column);}
            finally{changes.CollectionChanged-=OnReset;}
            Need(input!=null,"view reset observed");
            await input!;
            await w.PendingListing;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(w.Search.IsKeyboardFocusWithin,"sorting did not take keyboard focus back from search");
            if(type)
                Need(grid.Items.Count==1 && ((FileRow)grid.Items[0]).Name.Contains("019876") &&
                    grid.SelectedItems.Count==0 && !w.CopyButton.IsEnabled,"queued input replaces stale selection");
            else
                Need(grid.SelectedItems.Count==1 && grid.SelectedItem==item && grid.CurrentCell.Item==item &&
                    grid.CurrentCell.Column==grid.Columns[2] && w.CopyButton.IsEnabled,"focus change keeps current path and column");
        }
        Console.WriteLine("PASS  dense sort, path order, primary row, focus restoration and queued search input");
    }
}
