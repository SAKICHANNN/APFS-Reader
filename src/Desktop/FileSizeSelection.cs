using System.IO;
using System.Windows;
using Microsoft.Win32;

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
