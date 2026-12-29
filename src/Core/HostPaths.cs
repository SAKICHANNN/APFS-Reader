namespace Apfs.Core;

public static partial class WindowsNames
{
    // Direction overrides, line breaks and control codes can make different
    // paths look the same. Do not classify all Unicode format characters as
    // dangerous; for example, joiners are used in ordinary text and emoji.
    public static bool HasDisplayControl(ReadOnlySpan<char> value)
    {
        foreach(char c in value)
            if(char.IsControl(c) || c is '\u061c' or '\u200e' or '\u200f' or
                >= '\u2028' and <= '\u202e' or >= '\u2066' and <= '\u2069' or '\ufeff')
                return true;
        return false;
    }

    // This applies to paths on the Windows host only. Never normalize an APFS
    // original path with System.IO.Path. Preserve '.' and '..' navigation, but
    // reject a different spelling even when a subsequent '..' would hide it.
    public static void RequireLocalSpelling(string path,bool file=false)
    {
        ArgumentNullException.ThrowIfNull(path);
        if(!OperatingSystem.IsWindows())return;
        var rest=path.AsSpan();
        if(rest.Length>=2 && char.IsAsciiLetter(rest[0]) && rest[1]==':')
            rest=rest[2..];
        while(true)
        {
            int split=rest.IndexOfAny('\\','/');
            var name=split<0?rest:rest[..split];
            if(name.IsEmpty || name is "." or "..")
            {
                if(split<0 && file)
                    throw new ArgumentException("请选择本地文件，路径末尾需要文件名。");
            }
            else if(name[^1] is '.' or ' ')
                throw new ArgumentException("本地路径中的名称不能以英文句点或空格结尾。请核对 Windows 中实际保存的名称。");
            if(split<0)return;
            rest=rest[(split+1)..];
        }
    }

    // Lexical check only. The caller must still check the resulting local path
    // and pin the components and final handle using the relevant read/write policy.
    public static string FullLocalPath(string path,bool file=false)
    {
        RequireLocalSpelling(path,file);
        return Path.GetFullPath(path);
    }
}
