using System.Globalization;
namespace Apfs.Core;

/// Keep both the original word and a signed Unix-nanosecond interpretation.
/// A zero word is left unspecified, as elsewhere in this reader. Windows
/// FILETIME can only address 100 ns, so retain the remainder for inspection.
public readonly record struct InodeTime(ulong Word)
{
    public long SignedNs=>unchecked((long)Word);
    public DateTime? Utc
    {
        get
        {
            if(Word==0)return null;
            var (ticks,tail)=Math.DivRem(SignedNs,100L);
            // Round down, including times just before the Unix epoch.
            return DateTime.UnixEpoch.AddTicks(tail<0?ticks-1:ticks);
        }
    }
    public string RawHex=>Word.ToString("X16",CultureInfo.InvariantCulture);
    public string? IsoUtc
    {
        get
        {
            if(Utc is not DateTime instant)return null;
            long part=SignedNs%1_000_000_000;
            if(part<0)part+=1_000_000_000;
            return instant.ToString("yyyy-MM-dd'T'HH:mm:ss",CultureInfo.InvariantCulture)+"."+
                part.ToString("D9",CultureInfo.InvariantCulture)+"Z";
        }
    }
}

/// Fixed fields of a validated j_inode_val. This is observation only.
/// In particular the owner, group and mode do not set any Windows ACL.
public sealed record InodeInfo(InodeTime Created,InodeTime Modified,InodeTime Changed,InodeTime Accessed,
    uint Owner,uint Group,ushort Mode,uint BsdFlags,uint WriteGeneration,int ReferenceCount)
{
    internal static InodeInfo Parse(ReadOnlySpan<byte> record)
    {
        Bytes.Need(record.Length>=92,"文件记录的固定字段缺失。");
        return new(new(record.U64(16)),new(record.U64(24)),new(record.U64(32)),new(record.U64(40)),
            record.U32(72),record.U32(76),record.U16(80),record.U32(68),record.U32(64),
            unchecked((int)record.U32(56)));
    }
    // Darwin UF_HIDDEN belongs to bsd_flags, not inode internal_flags.
    internal const uint HiddenFlag=0x00008000;
    public bool IsHidden=>(BsdFlags&HiddenFlag)!=0;
    public string Permissions=>Convert.ToString(Mode&0xfff,8).PadLeft(4,'0');
    public string ModeOctal=>Convert.ToString(Mode,8).PadLeft(6,'0');
    bool Directory=>(Mode&0xf000)==0x4000;
    public int? LinkCount=>!Directory && ReferenceCount>=0?ReferenceCount:null;
    public int? ChildCount=>Directory && ReferenceCount>=0?ReferenceCount:null;
}
