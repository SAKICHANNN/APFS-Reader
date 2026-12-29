using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    internal string? StartingLocalFile {private get;set;}
    internal Func<LocalDriveDialog,bool?>? ChooseLocalFile {get;init;}

    // Only inspect the spelling here. Never resolve a shortcut, probe a
    // companion, search next to the workspace for a check or connect a drive.
    internal static string? LocalFileChoice(string[] paths)
    {
        try
        {
            if(paths is [string single])
            {
                if(MatchingWorkspace(single)!=null)return single;
                if(single.EndsWith(".apfswork",StringComparison.OrdinalIgnoreCase))
                {
                    _=LocalDrives.StarterPath(single);
                    return single;
                }
            }
            if(paths is [string left,string right])
            {
                if(MatchingWorkspace(left)==right)return right;
                if(MatchingWorkspace(right)==left)return left;
            }
        }
        catch(Exception e) when(e is ArgumentException or IOException or InvalidDataException or NotSupportedException){}
        return null;
    }

    bool ReadyForLocalFile=>Everyday && IsLoaded && IsVisible && IsEnabled && !closing && running==null &&
        pendingRecovery==null && !ReviewingReceipts && ManagerSurface.IsEnabled && Actions.IsEnabled;

    internal async Task OfferLocalFiles(string[] paths)
    {
        if(!ReadyForLocalFile)return;
        if(LocalFileChoice(paths) is not {} selected){Say(LocalDriveText.DropHelp,true);return;}
        try{await OpenHomeImage(selected,ChooseLocalFile);}
        catch(Exception error){Say(Display.Error(error),true);}
    }

    internal static string[]? DroppedLocalFiles(IDataObject data,DragDropEffects allowed)
    {
        if((allowed&DragDropEffects.Copy)==0)return null;
        try
        {
            if(data.GetData(DataFormats.FileDrop,false) is string[] {Length:1 or 2} files &&
                LocalFileChoice(files)!=null)return [..files];
        }
        catch(Exception e) when(e is ExternalException or InvalidOperationException or IOException or ArgumentException){}
        return null;
    }

    void LocalDragOver(object sender,DragEventArgs e)
    {
        if(!Everyday)return;
        e.Handled=true;
        e.Effects=ReadyForLocalFile && DroppedLocalFiles(e.Data,e.AllowedEffects)!=null?
            DragDropEffects.Copy:DragDropEffects.None;
    }

    async void LocalFileDrop(object sender,DragEventArgs e)
    {
        if(!Everyday)return;
        e.Handled=true;
        e.Effects=DragDropEffects.None;
        if(!ReadyForLocalFile)return;
        if(DroppedLocalFiles(e.Data,e.AllowedEffects) is not {} files){Say(LocalDriveText.DropHelp,true);return;}
        // Never ask the shell to move or remove any of the source files.
        e.Effects=DragDropEffects.Copy;
        // Return to Explorer before showing a modal window. Recheck all
        // manager guards after the drop and do not retain the data object.
        await System.Windows.Threading.Dispatcher.Yield();
        await OfferLocalFiles(files);
    }
}
