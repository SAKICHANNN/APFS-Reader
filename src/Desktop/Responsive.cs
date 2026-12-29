using System.Windows;
using System.Windows.Controls;

namespace Apfs.Desktop;

public partial class MainWindow
{
    readonly record struct LayoutBand(bool Narrow,bool Slim,bool Compact,bool Short);
    LayoutBand? layoutBand;
    void UpdateVolumeSummary()
    {
        if(Reader is not {Catalog:{} catalog} session)return;
        var stats=catalog.Stats;
        string full=BrowserText.VolumeSummary(stats.VisibleFiles,stats.Folders,catalog.Volume.Xid);
        VolumeSummary.Text=layoutBand?.Narrow==true?
            BrowserText.CompactSummary(catalog.Volume.Xid,stats.VisibleFiles):full;
        VolumeSummary.ToolTip=full+"\n"+session.Location;
    }

    void DeviceSpacing(Button button)
    {
        if(layoutBand is {Short:true})
        {
            button.Padding=new(8,3,8,3);
            button.MinHeight=40;
        }
        else
        {
            button.ClearValue(Control.PaddingProperty);
            button.ClearValue(MinHeightProperty);
        }
    }
    void WindowResized(object sender,SizeChangedEventArgs e)
    {
        if(!initialized)return;
        var band=new LayoutBand(e.NewSize.Width<1060,e.NewSize.Width<900,e.NewSize.Height<710,e.NewSize.Height<570);
        if(layoutBand!=band)
        {
            layoutBand=band;
            var (narrow,slim,compact,low)=band;
            RailColumn.Width=new GridLength(slim?168:narrow?194:224);
            Brand.Margin=low?new(9,0,0,6):compact?new(9,0,0,13):new(11,0,0,28);
            BrandImage.Width=BrandImage.Height=compact||slim?30:36;
            BrandTitle.FontSize=slim?15:narrow?17:19;
            SideRail.Padding=low?new(10,10,10,8):compact?new(13,17,13,11):new(14,26,14,17);
            SideBreak.Margin=low?new(10,5,10,4):compact?new(10,10,10,8):new(10,19,10,17);
            ActiveLabel.Margin=low?new(12,6,0,3):compact?new(12,12,0,5):new(12,23,0,8);
            RuntimeBadge.Visibility=SideFooterBreak.Visibility=VisibleIf(!low);
            SideFooterBreak.Margin=low?new(10,4,10,6):compact?new(10,8,10,10):new(10,14,10,18);
            foreach(Button device in Devices.Children)DeviceSpacing(device);
            foreach(var b in new[]{HomeButton,DrivesButton,OpenImageButton,AuditButton,HelpButton,CloseSource,CurrentButton})
            {
                b.Padding=low?new(10,5,10,5):compact?new(12,7,12,7):new(13,11,13,11);
                b.MinHeight=low?32:compact?36:42;
            }
            HomeContent.Margin=low?new(19,13,19,9):narrow?new(23,24,23,22):new(40,36,40,30);
            DeviceCard.MinHeight=low?172:compact?196:245;
            DeviceCard.Margin=new(0,low?10:compact?16:26,0,0);
            DeviceContent.Margin=low?new(18,10,16,10):compact?new(22,17,18,17):new(31,27,24,27);
            // Reserve a full line for the physical drive safety text at the
            // minimum window width, even while a vertical scrollbar is visible.
            DeviceContent.ColumnDefinitions[1].Width=new(slim?.47:.66,GridUnitType.Star);
            DeviceArtwork.MaxHeight=low?146:compact?162:205;
            DeviceName.FontSize=low?21:slim?24:27;
            DeviceName.Margin=new(0,low?5:12,0,0);
            DeviceSpecs.Margin=new(0,low?3:7,0,0);
            OpenDevice.Margin=new(0,low?11:21,10,0);
            DeviceInfo.Margin=new(0,low?11:21,0,0);
            DeviceNote.Margin=new(0,low?5:11,0,0);
            OtherChoices.Margin=low?new(0,8,0,4):new(0,26,0,10);
            FootNotice.Margin=new(1,low?8:26,0,0);
            foreach(var tile in new[]{ImageTile,DemoButton})
            {
                tile.Padding=low?new(9,8,9,8):new(21,18,21,18);
                tile.MinHeight=low?72:105;
            }
            BrowserPage.Margin=low?new(16,11,16,9):narrow?new(18,20,18,15):new(28,28,28,19);
            VolumeName.FontSize=low||slim?20:25;
            VolumeSummary.Margin=new(0,low?3:6,0,0);
            Alert.Margin=new(0,low?8:17,0,0);
            Alert.Padding=low?new(10,4,10,4):new(14,9,14,9);
            LocationTools.Margin=low?new(0,10,0,7):new(0,23,0,15);
            ListTools.Margin=new(0,0,0,low?6:13);
            // Reserve room for a keyboard-accessible filter even with long
            // names and nonzero result counts. Icon-only actions retain names.
            DiffButton.Content=slim || (narrow && UiLanguage.English)?null:BrowserText.CompareVersions;
            TypeFilter.Width=UiLanguage.English?146:120;
            VolumeInfoButton.Content=slim && UiLanguage.English?"Info":BrowserText.VolumeInfo;
            VersionButton.Content=slim?null:BrowserText.Volumes;
            FolderButton.Content=narrow?VolumeText.AsFolderShort:VolumeText.AsFolder;
            UpdateLocalButton();
            ListingTitle.MaxWidth=slim?76:narrow?105:228;
            Listing.RowHeight=low?35:42;
            Listing.ColumnHeaderHeight=low?31:38;
            SelectionBar.Margin=new(0,low?8:15,0,0);
            UpdateVolumeSummary();
            UpdateExplorerCaption();
            Card.Margin=low?new(22,17,22,17):new(40);
        }
        ReflowColumns();
    }
}
