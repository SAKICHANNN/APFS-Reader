using System.IO;
using System.Windows;
using Microsoft.Win32;
using Apfs.Reader;

namespace Apfs.Desktop;

internal static class FileSizeSelection
{
    internal static string[]? Pick(Window owner)
    {
        var picker=new OpenFileDialog
        {
            AddToRecent=false,DereferenceLinks=false,CheckFileExists=true,Multiselect=true,
            Filter=SetupText.AnyFile,Title=SetupText.PickSizes
        };
        return picker.ShowDialog(owner)==true?picker.FileNames:null;
    }

    internal static bool Unavailable(Exception error)=>error is IOException or UnauthorizedAccessException or
        System.Runtime.InteropServices.COMException or ArgumentException or InvalidOperationException or
        System.ComponentModel.Win32Exception or System.Security.SecurityException or NotSupportedException;

    internal static LocalCopyEstimate Measure(string[] paths,Func<string,long> measure,CancellationToken cancel)
    {
        var files=new (string Name,long Bytes)[paths.Length];
        for(int i=0;i<paths.Length;i++)
        {
            cancel.ThrowIfCancellationRequested();
            files[i]=(Path.GetFileName(paths[i]),measure(paths[i]));
        }
        cancel.ThrowIfCancellationRequested();
        return LocalDrives.EstimateCopy(files);
    }

    internal static long Length(string path)
    {
        // Only ask for the selected items' metadata. No recursive walk,
        // file stream, recent-item list or copy to the future drive.
        var info=new FileInfo(path);
        if(!info.Exists || (info.Attributes&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
            throw new IOException();
        return info.Length;
    }
}
