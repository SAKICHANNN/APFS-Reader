using Apfs.Core;
using Apfs.Reader;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Apfs.Desktop;

public partial class VolumePanel:UserControl
{
    internal ScrollViewer? Scroll=>Pages.Template?.FindName("Viewport",Pages) as ScrollViewer;
    public VolumePanel(){InitializeComponent();}
    void PageChanged(object sender,SelectionChangedEventArgs e)
    {
        if(sender==e.OriginalSource && IsLoaded)Scroll?.ScrollToTop();
    }
    internal void Usage(Catalog catalog)
    {
        Capacity.Text=Display.Size(catalog.Capacity);
        if(catalog.Space?.FreeBytes is not long free || catalog.SpaceReview?.Consistent==false)
        {
            Meter.Visibility=Visibility.Collapsed;
            return;
        }
        long used=catalog.Capacity-free;
        double part=(double)used/catalog.Capacity;
        UsedFraction.Width=new(part,GridUnitType.Star);
        FreeFraction.Width=new(1-part,GridUnitType.Star);
        UsedSlice.CornerRadius=free==0?new CornerRadius(5):new CornerRadius(5,0,0,5);
        Used.Text="已用  "+Display.Size(used);
        Free.Text="共享空闲  "+Display.Size(free);
        Percent.Text=part is >0.999 and <1?"已用 >99.9%":part is >0 and <0.001?"已用 <0.1%":$"已用 {part:P1}";
        Meter.ToolTip=$"容器总计 {catalog.Capacity:N0} 字节，已用 {used:N0} 字节，空闲 {free:N0} 字节。";
        AutomationProperties.SetName(Meter,(string)Meter.ToolTip);
    }
}
