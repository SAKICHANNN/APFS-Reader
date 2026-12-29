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
        Used.Text=VolumeText.Used+Display.Size(used);
        Free.Text=VolumeText.SharedFree+Display.Size(free);
        Percent.Text=part is >0.999 and <1?VolumeText.AlmostFull:part is >0 and <0.001?VolumeText.AlmostEmpty:VolumeText.UsedLabel(part);
        Meter.ToolTip=VolumeText.SpaceBytes(catalog.Capacity,used,free);
        AutomationProperties.SetName(Meter,(string)Meter.ToolTip);
    }
}
