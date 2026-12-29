using Apfs.Core;
using Microsoft.Win32.SafeHandles;
namespace Apfs.Export;

internal sealed partial class OutputDirectory
{
    readonly bool compareLocal;
    static LocalStamp Stamp(SafeFileHandle handle,bool directory)=>WindowsInput.Stamp(handle,directory);

    internal static OutputDirectory ForLocal(string folder,int? sourceDisk,CancellationToken cancel)
        =>new(folder,true,cancel,sourceDisk,true);

    internal FileKey LocalRoot
    {
        get
        {
            if(!compareLocal || Current!=Job)throw new InvalidOperationException();
            return Stamp(chain[^1].handle,true).Key;
        }
    }
    // Textual prefix checks cannot detect a folder renamed since preview.
    // Compare identity on every pinned destination ancestor before creating anything.
    internal void ExcludeFolder(FileKey excluded)
    {
        if(readOnly || Job.Length!=0)throw new InvalidOperationException();
        foreach(var (_,handle) in chain)
        {
            if(WindowsInput.Identity(handle)==(excluded.Volume,excluded.Low,excluded.High))
                throw new IOException("目标位于本地副本中。请选择其他位置。");
        }
    }
    internal void LocalFolder(string subpath)
    {
        if(!compareLocal)throw new InvalidOperationException();
        if(subpath.Length>0)Visit(subpath);
        else while(Current.Length>Job.Length)Pop();
    }

    internal SafeFileHandle? CheckLocal(string name,out LocalStamp info)
    {
        if(!compareLocal)throw new InvalidOperationException();
        CheckPart(name);
        var h=WindowsInput.Open(Path.Combine(Current,name),false,exact:true,probe:true,allowAbsent:true);
        if(h==null){info=default;return null;}
        try{info=Stamp(h,false);return h;}
        catch{h.Dispose();throw;}
    }
    internal LocalStamp FolderStamp=>compareLocal?Stamp(chain[^1].handle,true):throw new InvalidOperationException();
    internal static LocalStamp CheckProof(SafeFileHandle proof)=>Stamp(proof,false);
    internal static LocalStamp CheckStream(FileStream file)=>Stamp(file.SafeFileHandle,false);
}
