using Microsoft.Win32.SafeHandles;
namespace Apfs.Core;

/// Pins all ordinary directory components in traversal order. Ownership of
/// child file handles goes to the caller, which disposes them before the path.
internal sealed class InputPath:IDisposable
{
    readonly List<SafeFileHandle> chain=[];
    internal string Folder {get;}
    internal SafeFileHandle Handle=>chain.Count!=0?chain[^1]:throw new ObjectDisposedException(nameof(InputPath));

    internal InputPath(string folder,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        Folder=Path.TrimEndingDirectorySeparator(WindowsNames.FullLocalPath(folder));
        if(Folder.Length is <3 or >WindowsInput.MaxPath || !char.IsAsciiLetter(Folder[0]) ||
            Folder[1]!=':' || Folder[2]!='\\' || Folder.AsSpan(2).Contains(':'))
            throw new IOException("只支持本机磁盘上的普通文件夹。");
        string current=Folder[..3];
        if(new DriveInfo(current).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram))
            throw new IOException("只支持本机镜像，不打开网络或未知设备。");
        try
        {
            chain.Add(WindowsInput.Open(current,true)!);
            foreach(string name in Folder[3..].Split('\\',StringSplitOptions.RemoveEmptyEntries))
            {
                cancel.ThrowIfCancellationRequested();
                if(chain.Count>1024)throw new IOException("目录层级过深，无法安全固定读取位置。");
                WindowsInput.CheckPart(name);
                current=Path.Combine(current,name);
                chain.Add(WindowsInput.Open(current,true)!);
            }
        }
        catch{Dispose();throw;}
    }

    internal SafeFileHandle? OpenFile(string name,bool exact=false,bool probe=false,bool allowAbsent=false)
    {
        ObjectDisposedException.ThrowIf(chain.Count==0,this);
        WindowsInput.CheckPart(name);
        return WindowsInput.Open(Path.Combine(Folder,name),false,exact,probe,allowAbsent);
    }
    public void Dispose()
    {
        for(int i=chain.Count-1;i>=0;i--)chain[i].Dispose();
        chain.Clear();
    }
}
