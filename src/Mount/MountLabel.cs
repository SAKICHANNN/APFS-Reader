using System.Globalization;
using System.Text;

namespace Apfs.Mount;

// Explorer may show several drives from the same source at once. Keep the
// access mode and the comparison identity before the untrusted volume name.
// Labels are display-only. No drive is selected or disconnected by its label.
internal static class MountLabel
{
    const int Limit=30;

    internal static string ReadOnly(string name,MountRole role,bool snapshot,bool historical,bool partial,ulong xid,bool english)
    {
        bool pair=role is MountRole.Current or MountRole.Reference;
        string side=role switch
        {
            MountRole.Single=>"",
            MountRole.EarlierLocal=>english?"Earlier · ":"早期版本",
            MountRole.Current=>english?"Current ":"当前",
            MountRole.Reference=>english?"Reference ":"对照",
            _=>throw new ArgumentException(nameof(role))
        };
        string mode=english?
            snapshot?(historical?"Old snapshot":"Snapshot"):historical?"History":partial?"Partial":pair?"RO":"Read-only":
            snapshot?(historical?"旧快照":"快照"):historical?"旧版":partial?"部分":"只读";
        string id=pair?" "+xid.ToString(CultureInfo.InvariantCulture):"";
        if((side+mode+id).Length>Limit)
        {
            side=role==MountRole.Current?"Now ":"Ref ";
            mode=snapshot?(historical?"Old S":"Snap"):historical?"Old":partial?"Part":"RO";
        }
        return Format(side+mode+id,name);
    }

    internal static string Editable(string name,bool native,bool english)=>
        Format(english?(native?"Writable":"Local edits"):(native?"写入":"本地改动"),name);

    internal static string Format(string prefix,string name)
    {
        const string separator=" · ";
        if(prefix.Length>Limit)throw new ArgumentOutOfRangeException(nameof(prefix));
        int room=Limit-prefix.Length-separator.Length;
        if(room<=0)return prefix;

        var text=new StringBuilder();
        foreach(var rune in name.EnumerateRunes())
        {
            var kind=Rune.GetUnicodeCategory(rune);
            if(kind is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ||
                kind==UnicodeCategory.Format && rune.Value is not (0x200c or 0x200d) ||
                rune.IsAscii && "\\/:*?\"<>|".Contains((char)rune.Value))
                text.Append('_');
            else text.Append(rune);
        }
        // Normalize after replacing ill-formed input. Truncate between text
        // elements so even an emoji sequence cannot be split at the boundary.
        string clean=text.ToString().Normalize().Trim();
        int take=0;
        while(take<clean.Length)
        {
            int next=take+StringInfo.GetNextTextElementLength(clean.AsSpan(take));
            if(next>room)break;
            take=next;
        }
        string suffix=clean[..take].TrimEnd(' ','.');
        if(suffix.Length==0 && room>=4)suffix="APFS";
        return suffix.Length==0?prefix:prefix+separator+suffix;
    }
}
