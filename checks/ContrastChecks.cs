using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Apfs.Desktop;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // WCAG 2.2 relative luminance and contrast, for these solid sRGB brush pairs only.
    static double ContrastRatio(Brush foreground,Brush background)
    {
        static double Channel(byte value)
        {
            double v=value/255d;
            return v<=.04045?v/12.92:Math.Pow((v+.055)/1.055,2.4);
        }
        static double Luminance(Brush brush)
        {
            if(brush is not SolidColorBrush {Opacity:1,Color.A:255} solid)
                throw new InvalidOperationException("Expected solid opaque brush");
            var c=solid.Color;
            return .2126*Channel(c.R)+.7152*Channel(c.G)+.0722*Channel(c.B);
        }
        double a=Luminance(foreground),b=Luminance(background);
        return (Math.Max(a,b)+.05)/(Math.Min(a,b)+.05);
    }
    static IEnumerable<T> Rendered<T>(DependencyObject root) where T:DependencyObject
    {
        if(root is T match)yield return match;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            foreach(var child in Rendered<T>(VisualTreeHelper.GetChild(root,i)))yield return child;
    }
    static async Task ContrastChecks()
    {
        w.ShowDevices([]);
        await w.OpenImageAsync(Path.Combine(Root,"sample","Metadata.apfs"));await w.PendingListing;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        w.UpdateLayout();
        var grid=w.Listing;
        double minimum=21;
        void Measure(string label,Brush foreground,Brush background)
        {
            double ratio=ContrastRatio(foreground,background);
            minimum=Math.Min(minimum,ratio);
            Console.WriteLine($"{label,-30} {foreground} / {background} {ratio:F3}");
        }
        static DataGridRow Row(FileRow file)=>(DataGridRow)w.Listing.ItemContainerGenerator.ContainerFromItem(file);
        static DataGridCell Cell(FileRow file,int column)=>Rendered<DataGridCell>(Row(file)).Single(x=>x.Column==w.Listing.Columns[column]);
        static TextBlock Label(FileRow file,int column)=>Rendered<TextBlock>(Cell(file,column)).Single(t=>t.Text==(column switch
        {
            0=>file.Name,2=>file.Size,3=>file.Date,4=>file.State,_=>throw new ArgumentOutOfRangeException(nameof(column))
        }));
        static void CheckOutline(DataGridCell? active)
        {
            var visible=Rendered<Border>(w.Listing).Where(b=>b.Name=="CellOutline" && b.IsVisible &&
                b.BorderBrush is SolidColorBrush {Color.A:>0}).ToList();
            if(active==null){Need(visible.Count==0,"no focus outline outside grid");return;}
            var edge=visible.Single();
            Need(edge.TemplatedParent==active && active.IsKeyboardFocusWithin && edge.BorderThickness==new Thickness(2),
                "only keyboard-focused cell outlined");
            var row=(DataGridRow)w.Listing.ItemContainerGenerator.ContainerFromItem(active.DataContext);
            var ratio=ContrastRatio(edge.BorderBrush,row.Background);
            Need(ratio>=3,"focus edge contrast");
            Console.WriteLine($"focus edge {edge.BorderBrush} / {row.Background} {ratio:F3}");
        }
        var summary=w.LayoutRoot.Background;
        Measure("result count",w.ListingCount.Foreground,summary);
        Measure("summary",w.VolumeSummary.Foreground,summary);
        Measure("selection note",w.SelectionNote.Foreground,summary);
        var field=(Border)VisualTreeHelper.GetParent(VisualTreeHelper.GetParent(w.Watermark));
        Measure("search hint",w.Watermark.Foreground,field.Background);
        var files=grid.Items.Cast<FileRow>().Where(r=>!r.Entry.IsFolder).ToList();
        var normal=files.First(r=>!r.Entry.LinkCountDiffers && r.Entry.VisibleNames==1 && !r.Entry.Renamed);
        var alias=files.First(r=>r.Entry.VisibleNames>1);
        var warning=files.First(r=>r.Entry.LinkCountDiffers);
        foreach(bool selected in new[]{false,true})
        {
            if(selected)grid.SelectAll();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            string state=selected?"selected":"normal";
            foreach(var (name,item) in new[]{("regular",normal),("alias",alias),("warning",warning)})
            {
                Need(Row(item).IsSelected==selected,"actual row selection");
                Measure($"{state} {name} status",Label(item,4).Foreground,Row(item).Background);
            }
            foreach(int col in new[]{0,2,3})
                Measure($"{state} {grid.Columns[col].Header}",Label(normal,col).Foreground,Row(normal).Background);
        }
        grid.UnselectAll();grid.SelectedItem=alias;
        grid.CurrentCell=new DataGridCellInfo(alias,grid.Columns[0]);
        var focused=Cell(alias,0);
        Need(focused.Focus() && focused.IsKeyboardFocused && Keyboard.FocusedElement==focused,"WPF keyboard focus on name");
        CheckOutline(focused);
        await Snap("contrast-after-focus");
        await Smallest("contrast-after-focus",w.Listing,w.SelectionNote,w.Search);
        var status=Cell(alias,4);
        Need(status.Focus() && status.IsKeyboardFocused,"WPF keyboard focus on status");
        CheckOutline(status);
        await Snap("contrast-after-state");
        Need(w.Search.Focus() && !grid.IsKeyboardFocusWithin && Row(alias).IsSelected,"focus leaves grid, selection stays");
        CheckOutline(null);
        await Snap("contrast-after-blur");
        Console.WriteLine($"minimum measured text ratio {minimum:F3}");
        Need(minimum>=4.5,"minimum measured text contrast");

        await w.OpenImageAsync(Path.Combine(Root,"sample","CrowdedVersions.apfs"));await w.PendingListing;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var first=(FileRow)grid.Items[0];
        var last=(FileRow)grid.Items[grid.Items.Count-1];
        grid.SelectedItem=first;
        var start=Cell(first,0);
        Need(start.Focus(),"focus first virtualized row");
        CheckOutline(start);
        Need(w.Search.Focus(),"move off virtualized row");
        grid.ScrollIntoView(last);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);grid.UpdateLayout();
        Need(grid.ItemContainerGenerator.ContainerFromItem(first)==null && Row(last)!=null &&
            grid.SelectedItem==first && VisualRows(grid)<160,"first row retired, selection retained");
        CheckOutline(null);
        var end=Cell(last,0);
        Need(end.Focus(),"focus last row");
        CheckOutline(end);
        Need(w.Search.Focus(),"leave last row");
        grid.ScrollIntoView(first);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);grid.UpdateLayout();
        CheckOutline(null);
        Need(Row(first).IsSelected,"selection survives recycling without stale outline");
        Click(w.CloseSource);await Until(()=>w.Reader==null,"close contrast sample");
        Console.WriteLine("PASS  sampled WPF contrast, keyboard focus, blur and virtualized row reuse");
    }
}
