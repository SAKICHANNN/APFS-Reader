using System.Windows;
using Apfs.Device;
namespace Apfs.Desktop;

public partial class MainWindow
{
    internal static string PhysicalDriveNotice(Target device)=>
        (device.WindowsDriveLetter is char letter?
            VolumeText.OldLetter(letter):VolumeText.UnknownLetter)+
        VolumeText.DirectRead;

    // The dialog is a snapshot of one inventory. It holds no live Target
    // and cannot be used to hand a partition to the privileged helper.
    async void ExplainExclusions(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen || closed || closing || refreshing || exclusions.Count==0)return;
        var rows=exclusions;
        var sections=new List<UIElement>
        {
            Body(VolumeText.Skipped),
            Body(VolumeText.NoFormat)
        };
        foreach(var group in rows.GroupBy(x=>x.Reason))
        {
            var entries=group.Take(16).Select(x=>x.Location).ToArray();
            int count=group.Count();
            sections.Add(Caption(group.First().Description+(count>1?VolumeText.SkippedCount(count):"")));
            sections.Add(Body(string.Join("    /    ",entries)+(count>entries.Length?
                VolumeText.MoreSkipped(count-entries.Length):"")));
        }
        await Ask(VolumeText.SkippedTitle,"\uE946",sections);
    }
}
