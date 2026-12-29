using Apfs.Export;
using static Apfs.Export.DirectoryIndex;
namespace Apfs.Desktop;

// Label escapes a format character as e.g. "\u200D". In a virtual
// path that backslash would also be a directory separator. Mark the entire
// display string with characters excluded by the index's Windows name rules.
// This is display-only text, never an address syntax to decode.
internal static class IndexPathText
{
    const string Marker="<已转义> ",LiteralSlash="<原名含反斜杠> ";
    internal const string Blocked="路径含有需转义的字符，无法复制为定位路径。请在列表中查看详情。";
    internal static string Display(string value)
    {
        string label=Label(value);
        return label==value?value:Marker+label;
    }
    internal static string Original(string path)=>path.Contains('\\')?LiteralSlash+Display(path):Display(path);
    internal static bool DisplayOnly(string value)=>value.Contains(Marker,StringComparison.Ordinal) ||
        value.Contains(LiteralSlash,StringComparison.Ordinal) || Label(value)!=value;
    internal static IndexRow? Resolve(DirectoryIndex index,string path)
    {
        if(path.Length is 0 or >32000 || DisplayOnly(path))return null;
        // Find tolerates repeated delimiters at the outer edges. An address
        // must not fold an empty component into a different valid spelling.
        for(int i=1;i<path.Length;i++)
            if(path[i] is '/' or '\\' && path[i-1] is '/' or '\\')return null;
        return index.Find(path); // No host path normalization. Rejects "." and "..".
    }
    internal static string? ForCopy(DirectoryIndex index,IndexRow row)
    {
        string path=row.VirtualPath;
        return ReferenceEquals(Resolve(index,path),row)?path:null;
    }
}
