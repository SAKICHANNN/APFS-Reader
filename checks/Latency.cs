using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Controls;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Apfs.Desktop;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // No APFS product classes, XAML, icon, PNG or paths in this control run.
    static int PlainWpf()
    {
        var root=new StackPanel();
        var win=new Window{ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-32000,Top=-32000,Width=920,Height=680,Content=root};
        var button=new Button{Content="Details"};
        root.Children.Add(button);
        _=app.Dispatcher.BeginInvoke(async ()=>
        {
            win.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Console.WriteLine("Plain WPF - before button focus");
            button.Focus();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Console.WriteLine("Plain WPF - before read-only text boxes");
            for(int i=0;i<10;i++)root.Children.Add(new TextBox{IsReadOnly=true,Text="123 系统信息"});
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Console.WriteLine("Plain WPF - before textbox focus");
            root.Children[1].Focus();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Console.WriteLine("Plain WPF - before pixel render");
            var image=new RenderTargetBitmap(900,630,96,96,PixelFormats.Pbgra32);
            image.Render(root);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Console.WriteLine("Plain WPF - done");
            win.Close();app.Shutdown(0);
        });
        return app.Run();
    }
    static async Task Latency()
    {
        var timer=Stopwatch.StartNew();
        var beat=new DispatcherTimer(DispatcherPriority.Input){Interval=TimeSpan.FromMilliseconds(12)};
        long maximum=0,previous=0;
        void Pulse()
        {
            var now=timer.ElapsedMilliseconds;
            maximum=Math.Max(maximum,now-previous);previous=now;
        }
        beat.Tick+=(_,_)=>Pulse();beat.Start();
        var phase=new Stopwatch();
        long allocated=0;
        void Start(){maximum=0;previous=timer.ElapsedMilliseconds;allocated=GC.GetAllocatedBytesForCurrentThread();phase.Restart();}
        async Task End(string label)
        {
            double elapsed=phase.Elapsed.TotalMilliseconds;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Pulse();
            Console.WriteLine($"{label,-22} ready {elapsed,6:F1} ms   idle {phase.Elapsed.TotalMilliseconds,6:F1} ms   dispatcher {maximum,4} ms   STA {(GC.GetAllocatedBytesForCurrentThread()-allocated)/1048576.0,5:F1} MiB   rows {w.Listing.Items.Count,6}   visual {VisualRows(w.Listing)}");
        }
        try
        {
            Start();
            await w.OpenImageAsync(Path.Combine(Root,"sample","Crowded.apfs"));await w.PendingListing;
            await End("Open");
            Need(w.Listing.Items.Count==100000,"latency baseline");
            var catalog=w.Current!;
            foreach(string phrase in new[]{"","相片",".jpg","098764",""})
            {
                var ms=Stopwatch.StartNew();
                var rows=await Task.Run(()=>FileRow.List(catalog,catalog.Root,phrase,TypeFilterKind.All,"Name",ListSortDirection.Ascending,default));
                Console.WriteLine($"Model {phrase,7}  {rows.Count,6}  {ms.Elapsed.TotalMilliseconds:F1} ms");
            }
            for(int round=0;round<3;round++)
            {
                bool scroll=round>0;
                if(scroll)
                {
                    Start();w.Listing.ScrollIntoView(w.Listing.Items[^1]);await End("Last");
                    if(round==2)await Snap("latency-last");
                }
                Start();
                var calls=new List<Task>();
                double last=0;
                foreach(var query in new[]{"相片",".jpg","098764"})
                {
                    w.Search.Text=query;calls.Add(w.PendingListing);
                    double at=phase.Elapsed.TotalMilliseconds;
                    Console.WriteLine($"  Input {query,-7}  {at-last:F1} ms");last=at;
                }
                await Task.WhenAll(calls);await End("Type to one");
                Need(w.Listing.Items.Count==1 && ((FileRow)w.Listing.Items[0]).Name.Contains("098764"),"latest query wins");
                Start();w.Search.Clear();await w.PendingListing;await End("Clear to all");
                Start();w.TypeFilter.SelectedIndex=1;await w.PendingListing;await End("Images");
                Start();w.Search.Text=".dng";await w.PendingListing;await End("DNG");
                Need(w.Listing.Items.Count==25000,"raw filter");
                Start();w.Search.Text="009";await w.PendingListing;await End("Group");
                Start();w.Listing.SelectAll();await End("Select group");
                Need(w.Listing.SelectedItems.Count==w.Listing.Items.Count,"selection correct");
                Start();w.Listing.UnselectAll();await End("Deselect group");
                Start();w.TypeFilter.SelectedIndex=0;w.Search.Clear();await w.PendingListing;await End("Reset");
                Need(w.Listing.Items.Count==100000,"reset");
            }
            Start();w.Listing.SelectAll();await End("Select 100k");
            Need(w.Listing.SelectedItems.Count==100000,"100k selection");
            Start();w.Listing.UnselectAll();await End("Deselect 100k");
            Need(w.Listing.SelectedItems.Count==0,"100k reset");
        }
        finally{beat.Stop();}
        await DenseInteractionLatency();
    }
}
