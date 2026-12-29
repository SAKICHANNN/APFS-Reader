using Apfs.Core;
using Apfs.Reader;
using System.Windows;
using System.Windows.Input;

namespace Apfs.Desktop;

public partial class MainWindow
{
    // In tests the native selection call is replaced at construction, even
    // if the observer is removed while a request is being prepared.
    internal sealed record RevealOutput(Func<string,int> Select,Action? Prepared=null);
    internal RevealOutput? RevealCapture {get;set;}
    internal Task PendingReveal {get;private set;}=Task.CompletedTask;
    CancellationTokenSource? revealRequest;

    void SetupReveal()
    {
        Deactivated+=(_,_)=>CancelReveal();
        Veil.IsVisibleChanged+=(_,_)=>{if(Veil.IsVisible)CancelReveal();};
        Listing.IsVisibleChanged+=(_,_)=>{if(!Listing.IsVisible)CancelReveal();};
        Listing.IsEnabledChanged+=(_,_)=>{if(!Listing.IsEnabled)CancelReveal();};
    }

    void CancelReveal(bool user=false)
    {
        if(revealRequest==null)return;
        revealRequest.Cancel();
        if(user)Toast(BrowserText.RevealCanceled);
    }
    static string SingleReveal=>BrowserText.SingleReveal;
    static string MountReveal=>BrowserText.MountReveal;
    static string ReviewReveal=>BrowserText.ReviewReveal;
    static bool CanReveal(string prefix,Entry entry)=>SafeDrivePath(entry,prefix.Length) &&
        ExplorerSelection.WithinMount(prefix,prefix+entry.Path);

    void UpdateRevealMenu(bool ready)
    {
        bool one=ready && Listing.SelectedItems.Count==1;
        var drive=PathCapture==null?LivePathDrive():null;
        bool safe=one && drive!=null && CanReveal(drive.Prefix,((FileRow)Listing.SelectedItems[0]!).Entry);
        RevealMenu.IsEnabled=safe && revealRequest==null;
        RevealMenu.ToolTip=!one?SingleReveal:drive==null?MountReveal:!safe?ReviewReveal:
            revealRequest!=null?BrowserText.Revealing:BrowserText.RevealHint(drive.Letter);
    }

    void RevealSelected(object sender,RoutedEventArgs e)
    {
        if(revealRequest==null)PendingReveal=Reveal();
    }
    internal bool TryRevealKey(Key key,ModifierKeys modifiers,bool repeat=false)
    {
        if(key!=Key.Enter || modifiers!=ModifierKeys.Control || !Listing.IsKeyboardFocusWithin || OverlayOpen)
            return false;
        if(!repeat && revealRequest==null)PendingReveal=Reveal(fromKeyboard:true);
        return true;
    }

    async Task Reveal(bool fromKeyboard=false)
    {
        if(revealRequest!=null || !ListingAvailable || PathCapture!=null || Current is not {} catalog)return;
        if(Listing.SelectedItems.Count!=1 || Listing.SelectedItem is not FileRow row){Toast(SingleReveal);return;}
        var session=Reader!;
        if(session.Mount is not {Ready:true} group){Toast(MountReveal);return;}
        var drive=group.Current;
        var entry=row.Entry;
        string prefix=drive.Root[..^1];
        if(!CanReveal(prefix,entry)){Toast(ReviewReveal);return;}
        if(ExplorerSelection.Busy){Toast(BrowserText.RevealBusy);return;}
        string full=prefix+entry.Path;
        var listing=PendingListing;
        var capture=RevealCapture;
        using var request=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var ct=request.Token;
        revealRequest=request;
        bool Active()=>revealRequest==request && !ct.IsCancellationRequested && !catalog.Faulted &&
            ListingAvailable && PendingListing==listing && Listing.SelectedItems.Count==1 &&
            ReferenceEquals(Listing.SelectedItem,row) && Current==catalog && session==Reader &&
            group==session.Mount && group.Ready && drive==group.Current && drive.Root[..^1]==prefix &&
            ReferenceEquals(capture,RevealCapture) && PathCapture==null &&
            (capture!=null || IsActive) && (!fromKeyboard || Listing.IsKeyboardFocusWithin);
        Task<IDisposable> Pin()=>Task.Run(()=>
        {
            catalog.Verify(true,ct);
            ct.ThrowIfCancellationRequested();
            group.Check();
            return drive.PinSelection(entry,ct);
        },ct);
        string phase=BrowserText.RevealCheck;
        var delay=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(450)};
        delay.Tick+=(_,_)=>{delay.Stop();if(Active())Toast(phase);};
        delay.Start();
        try
        {
            // Do not hold a mount lock while entering the Shell. Re-open
            // and check identity after parsing, which can pump messages.
            using(await Pin()){if(!Active())return;}
            phase=BrowserText.RevealPrepare;
            using var item=capture==null?
                await ExplorerSelection.PrepareAsync(drive,full,ct):
                await ExplorerSelection.PrepareForCheckAsync(prefix[0],full,ct,capture.Select,capture.Prepared,drive);
            if(!Active())return;
            using var last=await Pin();
            if(!Active())return;
            phase=BrowserText.RevealWait;
            // Never capture a WPF control in the final background check.
            await item.SelectAsync(ct,()=>group.Ready && !catalog.Faulted && !session.Failed &&
                session.Mount==group).WaitAsync(ct);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(Active())Toast(Display.Error(ex));}
        finally
        {
            delay.Stop();
            if(revealRequest==request)revealRequest=null;
            if(!closed && !closing && Listing.ContextMenu?.IsOpen==true)UpdateListingMenu();
        }
    }
}
