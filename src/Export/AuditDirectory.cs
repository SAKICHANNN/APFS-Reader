using Apfs.Core;
namespace Apfs.Export;

internal sealed partial class OutputDirectory
{
    internal static OutputDirectory ForAudit(string folder,CancellationToken cancel)=>ForLocal(folder,null,cancel);

    static bool Under(string file,string folder)=>file.Equals(folder,StringComparison.Ordinal) ||
        file.StartsWith(Path.EndsInDirectorySeparator(folder)?folder:folder+"\\",StringComparison.Ordinal);

    // A journal is untrusted input. Traverse one ordinary directory at a time,
    // retain parent handles and never create anything during a verification.
    internal void Visit(string relative)
    {
        if(!readOnly)throw new InvalidOperationException();
        if(relative.Length==0 || Path.IsPathRooted(relative))throw new InvalidDataException("不允许绝对路径。");
        var parts=relative.Split('\\');
        foreach(var part in parts)CheckPart(part);
        var target=parts.Aggregate(Job,Path.Combine);
        if(!Under(target,Job))throw new InvalidDataException("路径超出本批次。");
        while(Current.Length>Job.Length && !Under(target,Current))Pop();
        if(Current!=target)
            foreach(string step in target[(Current.Length+(Path.EndsInDirectorySeparator(Current)?0:1))..].Split('\\'))
                Pin(Path.Combine(Current,step));
    }

    internal FileStream ReadFile(string name)
    {
        if(!readOnly)throw new InvalidOperationException();
        CheckPart(name);
        string path=Path.Combine(Current,name);
        if(path.Length>MaxPathChars)throw new IOException("副本路径过长。");
        var h=WindowsInput.Open(path,false,exact:compareLocal,sequential:true)!;
        try
        {
            _=WindowsInput.Stamp(h,false);
            return new FileStream(h,FileAccess.Read,65536,false);
        }
        catch{h.Dispose();throw;}
    }
}
