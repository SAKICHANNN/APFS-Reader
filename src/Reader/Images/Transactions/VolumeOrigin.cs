using Apfs.Mount;
using Apfs.Core;
using System.Text;

namespace Apfs.Reader.Transactions;

// A recipe for exactly one canonical XID 1 image. This is never permission
// to adopt an existing image based only on the fields in its superblocks.
internal sealed record VolumeOrigin(int MiB,Guid Container,Guid Volume,string Label,ulong Created)
{
    // A normal constructor, Fixture or a record copy changing MiB must not
    // silently admit a larger working set. Bind opt-in to one exact size.
    int LargeMiB {get;init;}
    internal static VolumeOrigin ForLarge(int mib,Guid container,Guid volume,string label,ulong created)
    {
        if(mib is not (64 or 128))throw new InvalidDataException("APFS cycle: unsupported large profile.");
        return Checked(new VolumeOrigin(mib,container,volume,label,created){LargeMiB=mib});
    }

    internal static VolumeOrigin Fixture(int mib)=>new(mib,
        new("486AE0B0-B2D4-48AA-8AF0-D0EE84286D7B"),new("51FDA764-883D-4E07-8D48-C58482CC29F1"),
        "Windows 交换卷",1770000000123457700);

    // NativeImages.Create label rules, with room for the two nanoseconds
    // used by the cycle writer's last-modifier and unmount records.
    internal static VolumeOrigin Checked(VolumeOrigin origin)
    {
        if(origin==null || (origin.LargeMiB==0 ? origin.MiB is not (4 or 16) : origin.MiB!=origin.LargeMiB) ||
            origin.Container==Guid.Empty ||
            origin.Volume==Guid.Empty || origin.Container==origin.Volume ||
            origin.Created is 0 or >long.MaxValue-2)
            throw new InvalidDataException("APFS cycle: invalid blank volume identity or creation time.");
        string label=origin.Label;
        try
        {
            if(string.IsNullOrWhiteSpace(label) || label.Length>255 || char.IsWhiteSpace(label[0]) ||
                char.IsWhiteSpace(label[^1]) || WindowsNames.HasDisplayControl(label) ||
                label.AsSpan().ContainsAny('/','\\',':') || new UTF8Encoding(false,true).GetByteCount(label)>255)
                throw new InvalidDataException("APFS cycle: invalid volume label.");
        }
        catch(EncoderFallbackException e){throw new InvalidDataException("APFS cycle: invalid label encoding.",e);}
        return origin;
    }
}
