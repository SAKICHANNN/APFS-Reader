using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class MainWindow
{
    // Keep verification and publication together so a simulated mount can
    // never fall through to either the system clipboard or a real drive.
    internal sealed record PathDrive(object Owner,string Prefix,Action Check)
    {
        internal PathDrive(object owner,char letter,Action check):this(owner,letter+":",check){}
        internal char? Letter=>Prefix.Length==2?Prefix[0]:null;
        internal bool UsesFolder=>Letter==null;
    }
    internal sealed record PathOutput(Func<PathDrive?> Mounted,Action<string> Write);
    internal PathOutput? PathCapture {get;set;}
    internal Task PendingPathCopy {get;private set;}=Task.CompletedTask;
    long pathRequest;
    internal PathDrive? LivePathDrive()=>Reader?.Mount is {Ready:true} m?new(m,m.Root[..^1],m.Check):null;
    PathDrive? CurrentDrive()=>PathCapture is {} capture?capture.Mounted():LivePathDrive();

    // Budget for the text and its UTF-16 clipboard copy, before allocating
    // a joined string. Deep trees can otherwise exceed the CLR string limit.
    internal static int PathTextLength(IEnumerable<FileRow> rows,bool full)=>PathTextLength(rows,full?2:0);

    internal static int PathTextLength(IEnumerable<FileRow> rows,int prefix)
    {
        if(prefix is <0 or >240)throw new IOException(BrowserText.PathLimit);
        const int limit=16*1024*1024;
        int length=0;
        foreach(var row in rows)
        {
            int add=row.Entry.Path.Length+prefix+(length==0?0:Environment.NewLine.Length);
            if(add>limit-length)throw new IOException(BrowserText.PathLimit);
            length+=add;
        }
        return length;
    }

    static string NoDrive=>BrowserText.NeedDrive;
    static string UnsafeVolumePath=>BrowserText.PathRejected;
    static string UnsafePath=>BrowserText.DrivePathRejected;
    void ListingMenuOpened(object sender,RoutedEventArgs e)=>UpdateListingMenu();
    void UpdateListingMenu()
    {
        int n=Listing.SelectedItems.Count;
        bool ready=n>0 && listingRequest==null && Reader?.Failed==false && Current!=null;
        OpenEntryMenu.IsEnabled=ready && n==1;
        LocateEntryMenu.Visibility=LocateButton.Visibility;
        LocateEntryMenu.IsEnabled=ready && LocateButton.IsEnabled;
        UpdateRevealMenu(ready);
        UpdateMediaMenu(ready);
        bool addressable=n!=1 || AddressQuery.CanCopy(((FileRow)Listing.SelectedItems[0]!).Entry.Path);
        CopyVolumeMenu.IsEnabled=ready && addressable;
        CopyVolumeMenu.ToolTip=addressable?null:UnsafeVolumePath;
        var drive=CurrentDrive();
        bool safe=n!=1 || SafeDrivePath(((FileRow)Listing.SelectedItems[0]!).Entry,drive?.Prefix.Length??2);
        CopyDriveMenu.Header=drive?.UsesFolder==true?BrowserText.FolderPath:BrowserText.DrivePath;
        CopyDriveMenu.IsEnabled=ready && drive!=null && safe;
        CopyDriveMenu.ToolTip=drive==null?NoDrive:!ready?BrowserText.NeedCurrentEntry:
            !safe?UnsafePath:drive.UsesFolder?BrowserText.FolderPathHint:BrowserText.DrivePathHint(drive.Letter);
    }

    internal static bool SafeDriveName(string name)=>name.Length is >0 and <=255 &&
        name[^1] is not ('.' or ' ') && !WindowsNames.Reserved(name) &&
        !WindowsNames.HasDisplayControl(name) && !name.Any(c=>"\"*:<>?\\/|".Contains(c));

    internal static bool SafeDrivePath(Entry entry,int prefix=2)
    {
        if(entry.Parent==null || (!entry.IsFolder && !entry.Readable) || entry.Path.Length+prefix>32500)return false;
        for(var part=entry;part.Parent!=null;part=part.Parent)
            if(part.Renamed || part.Problem!=null || part.NeedsNameReview || !SafeDriveName(part.Name))return false;
        return true;
    }

    void CopyVolumePath(object sender,RoutedEventArgs e)=>PendingPathCopy=CopyPaths(false);
    void CopyDrivePath(object sender,RoutedEventArgs e)=>PendingPathCopy=CopyPaths(true);
    internal bool TryPathKey(Key key,ModifierKeys modifiers)
    {
        bool full=modifiers==(ModifierKeys.Control|ModifierKeys.Shift);
        if(key!=Key.C || (!full && modifiers!=ModifierKeys.Control) || !Listing.IsKeyboardFocusWithin || OverlayOpen)
            return false;
        PendingPathCopy=CopyPaths(full,fromKeyboard:true);
        return true;
    }

    bool ListingAvailable=>!closed && !closing && !OverlayOpen && Listing.IsEnabled && Listing.IsVisible &&
        listingRequest==null && Reader?.Failed==false && Listing.SelectedItems.Count!=0;

    async Task CopyPaths(bool full,bool fromKeyboard=false)
    {
        long request=++pathRequest;
        if(!ListingAvailable || Current is not {} catalog)return;
        var drive=full?CurrentDrive():null;
        if(full && drive==null){Toast(NoDrive);return;}
        var capture=PathCapture;
        var listing=PendingListing;
        var rows=Selected;
        try
        {
            string text;
            int length=PathTextLength(rows,drive?.Prefix.Length??0);
            if(drive!=null)
            {
                var ct=lifetime.Token;
                text=await Task.Run(()=>
                {
                    var result=new StringBuilder(length);
                    foreach(var row in rows)
                    {
                        ct.ThrowIfCancellationRequested();
                        var entry=row.Entry;
                        if(!SafeDrivePath(entry,drive.Prefix.Length) || catalog.Find(entry.Path)!=entry)throw new IOException(UnsafePath);
                        if(result.Length!=0)result.AppendLine();
                        result.Append(drive.Prefix).Append(entry.Path);
                    }
                    catalog.Verify(true,ct);
                    drive.Check();
                    return result.ToString();
                },ct);
                if(request!=pathRequest || !ListingAvailable || Current!=catalog || PendingListing!=listing ||
                    (fromKeyboard && !Listing.IsKeyboardFocusWithin) ||
                    !ReferenceEquals(PathCapture,capture) || !Listing.SelectedItems.Cast<FileRow>().SequenceEqual(rows))return;
                if(CurrentDrive() is not {} active || !ReferenceEquals(active.Owner,drive.Owner) || active.Prefix!=drive.Prefix)
                {Toast(BrowserText.DriveChanged);return;}
            }
            else
            {
                // Check ancestors as well as leaves, before publishing any line.
                if(rows.Any(row=>!AddressQuery.CanCopy(row.Entry.Path))){Toast(UnsafeVolumePath);return;}
                text=string.Join(Environment.NewLine,rows.Select(x=>x.Entry.Path));
            }
            if(capture!=null)capture.Write(text);
            else Clipboard.SetText(text);
            Toast(drive?.UsesFolder==true?BrowserText.FolderPathsCopied(rows.Count):
                full?BrowserText.DrivePathsCopied(rows.Count):BrowserText.VolumePathsCopied);
        }
        catch(OperationCanceledException){}
        catch(System.Runtime.InteropServices.ExternalException){if(request==pathRequest)Toast(BrowserText.ClipboardBusy);}
        catch(Exception ex){if(request==pathRequest)Toast(Display.Error(ex));}
    }
}
