using System.Buffers;
using System.Text;

namespace Apfs.Reader.Images;

// Keep on-disk spelling independent of the normalized representation.
// UAX #15 guarantees NFD stability for the assigned repertoire. Restrict
// input before invoking the runtime and use the pinned full default fold
// mappings instead of the machine's locale or current case tables.
internal static class Unicode9Name
{
    static readonly bool HasNfd="\u00C5\uAC01".Normalize(NormalizationForm.FormD)=="A\u030A\u1100\u1161\u11A8";

    internal static bool Assigned(int scalar)
    {
        // The table alternates inclusive starts and exclusive ends.
        int at=Unicode9Data.Assigned.BinarySearch(scalar);
        return at>=0?(at&1)==0:(~at&1)!=0;
    }

    internal static string CompareForm(string name,bool insensitive)
    {
        if(!HasNfd)throw new NotSupportedException("Unicode normalization is unavailable.");
        var remaining=name.AsSpan();
        while(!remaining.IsEmpty)
        {
            if(Rune.DecodeFromUtf16(remaining,out var rune,out int length)!=OperationStatus.Done ||
                !Assigned(rune.Value))
                throw new InvalidDataException("The name requires a character outside Unicode 9.0.");
            remaining=remaining[length..];
        }
        string decomposed=name.Normalize(NormalizationForm.FormD);
        if(!insensitive)return decomposed;
        var result=new StringBuilder(decomposed.Length);
        foreach(var rune in decomposed.EnumerateRunes())AppendFolded(result,rune);
        return result.ToString().Normalize(NormalizationForm.FormD);
    }

    internal static void AppendFolded(StringBuilder output,Rune rune)
    {
        int index=Unicode9Data.Keys.BinarySearch(rune.Value);
        if(index<0){output.Append(rune);return;}
        int start=Unicode9Data.Offsets[index],end=Unicode9Data.Offsets[index+1];
        foreach(int cp in Unicode9Data.Values[start..end])output.Append(new Rune(cp));
    }
}
