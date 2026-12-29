namespace Apfs.Desktop;

internal static class DriveSpace
{
    internal static string Format(long bytes,bool required=false)
    {
        // Match binary Windows capacity units. Round available space down,
        // and the local free space requirement up, never the reverse.
        long scale=bytes>=1L<<30?1L<<30:bytes>=1L<<20?1L<<20:1024;
        string unit=scale==(1L<<30)?"GB":scale==(1L<<20)?"MB":"KB";
        decimal value=100m*bytes/scale;
        return $"{(required?decimal.Ceiling(value):decimal.Floor(value))/100m:0.##} {unit}";
    }
}
