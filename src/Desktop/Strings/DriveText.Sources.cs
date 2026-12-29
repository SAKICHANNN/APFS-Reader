using Apfs.Device;
using Apfs.Reader;

namespace Apfs.Desktop;

public static partial class DriveText
{
    internal static string? Restriction(ReadOnlyVolume volume)
    {
        if(!UiLanguage.English)return volume.Problem;
        return volume.Restriction switch
        {
            VolumeRestriction.None=>null,
            VolumeRestriction.Encrypted=>"This volume is encrypted. APFS Reader cannot open it.",
            VolumeRestriction.Sealed=>"This protected system volume cannot be opened.",
            _=>"This volume is not supported."
        };
    }

    internal static string DiskName(Target target)=>UiLanguage.English?
        $"Disk {target.DiskNumber} · Partition {target.PartitionNumber} · {target.Model}":target.ToString();

    // Older background readers send a display label, separate from the
    // session identity. Only localize a known prefix. Never edit the model,
    // a user filename or any field used to identify a connection.
    internal static string Source(DriveStatus status)
    {
        string text=status.SourceName;
        if(!UiLanguage.English)return text;
        if(status.SourceKind=="demo")return DemoTitle;
        if(status.SourceKind!="device")return text;
        if(text.Split(" · ",3) is [var disk,var part,var model] &&
            disk.StartsWith("磁盘 ",StringComparison.Ordinal) && part.StartsWith("分区 ",StringComparison.Ordinal) &&
            disk.Length>3 && part.Length>3 && disk[3..].All(char.IsAsciiDigit) && part[3..].All(char.IsAsciiDigit))
            return $"Disk {disk[3..]} · Partition {part[3..]} · {model}";
        return text;
    }
}
