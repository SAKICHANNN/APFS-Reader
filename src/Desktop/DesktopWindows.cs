using System.Windows;
using Apfs.Reader;

namespace Apfs.Desktop;

// Neither top-level window owns the other. Closing the manager must not
// bypass the browser's mount/transfer close guards, and a browser visit must
// not discard the manager's receipts or unfinished workspace selection.
internal sealed class DesktopWindows(Application app,Func<DriveCenter> manager,Func<MainWindow> browser)
{
    DriveCenter? center;
    MainWindow? viewer;
    // The browser can outlive the manager. Remember only associations verified
    // by this application instance. No source list is written to disk.
    readonly HomeSessionState sessions=new();

    internal static bool Handles(string[] args)=>args is [] or ["--drives"] or ["--browse"] ||
        DriveCenter.LocalFileChoice(args)!=null;

    internal void Start(string[] args)
    {
        if(!Handles(args))throw new ArgumentException(nameof(args));
        if(DriveCenter.LocalFileChoice(args) is {} chosen)OpenManager(null,null,false,true,chosen);
        else if(args.Length==0 || args[0]=="--drives")OpenManager(null,null,false,args.Length==0);
        else OpenBrowser();
    }

    static void Present(Window window)
    {
        if(!window.IsVisible)window.Show();
        if(window.WindowState==WindowState.Minimized)window.WindowState=WindowState.Normal;
        if(window.ShowActivated)window.Activate();
    }

    internal void OpenBrowser()
    {
        if(viewer==null)
        {
            var next=browser();
            next.OpenOfflineHome();
            next.ManagedDrives=OpenManager;
            next.Closed+=(_,_)=>
            {
                next.ManagedDrives=null;
                viewer=null;
                if(center!=null)app.MainWindow=center;
            };
            viewer=next;
            if(center==null)app.MainWindow=next;
        }
        Present(viewer);
    }

    async Task<bool> PreviewSample()
    {
        // Reuse an empty offline browser or the existing sample. Do not
        // replace an open source, interrupt a dialog or enqueue a retry.
        if(viewer is {AcceptsSample:false})return false;
        OpenBrowser();
        if(viewer is not {AcceptsSample:true} target)return false;
        if(target.Reader==null)await target.OpenImageAsync(Session.DemoPath);
        return true;
    }

    internal void OpenManager(DriveChoice? choice,char? prefer,bool resources)=>OpenManager(choice,prefer,resources,false);

    void OpenManager(DriveChoice? choice,char? prefer,bool resources,bool home,string? chosen=null)
    {
        if(center==null)
        {
            var next=manager();
            next.EnableBrowser(OpenBrowser,sessions,PreviewSample);
            next.ShowHome(home);
            if(chosen!=null)next.StartingLocalFile=chosen;
            next.Closed+=(_,_)=>
            {
                center=null;
                if(viewer!=null)app.MainWindow=viewer;
            };
            center=next;
            if(viewer==null)app.MainWindow=next;
        }
        // Select before the Loaded inventory check. A busy window is only
        // raised. A handoff is never queued and never connects anything.
        if(choice!=null && !center.TrySelectFromBrowser(choice,prefer,resources))
            viewer?.DriveSelectionDeferred();
        Present(center);
    }
}

public partial class MainWindow
{
    internal Action<DriveChoice?,char?,bool>? ManagedDrives {get;set;}
    internal bool AcceptsSample=>IsVisible && IsEnabled && !closed && !closing && !refreshing && !changingSource &&
        !OverlayOpen && !Offline.IsVisible && !WatchingDevices && selectedDevice==null &&
        (Reader==null?inventoryDeferred && HomePage.IsVisible:
            Reader is {Device:null,Mount:null} && Reader.Location==Session.DemoPath && BrowserPage.IsVisible);
    internal void DriveSelectionDeferred()=>
        Toast(DriveText.ManagerBusy);
}

public partial class DriveCenter
{
    Action? browse;
    Func<Task<bool>>? previewDemo;
    bool previewingDemo;
    DriveChoice? previousChoice;
    char? unavailableLetter;

    internal void EnableBrowser(Action open,HomeSessionState? state=null,Func<Task<bool>>? preview=null)
    {
        if(state!=null)
        {
            if(IsLoaded || homeSessions.Count!=0 || browse!=null)
                throw new InvalidOperationException("Drive associations must be bound before the window opens.");
            homeState=state;
        }
        browse=open;
        previewDemo=preview;
        PreviewSample.Visibility=preview==null?Visibility.Collapsed:Visibility.Visible;
        ExploreFiles.Visibility=ChangeView.Visibility=Visibility.Visible;
    }

    async void PreviewSampleClick(object sender,RoutedEventArgs e)=>await TryPreviewSample();

    internal async Task TryPreviewSample()
    {
        if(!Everyday || !IsEnabled || running!=null || closing || previewingDemo || previewDemo==null)return;
        previewingDemo=true;
        PreviewSample.IsEnabled=false;
        try
        {
            if(!await previewDemo() && !closing)Say(DriveText.PreviewBusy,true);
        }
        catch(Exception error){if(!closing)Say(Display.Error(error),true);}
        finally
        {
            previewingDemo=false;
            if(!closing)PreviewSample.IsEnabled=true;
        }
    }

    void OpenBrowserClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing)return;
        try{browse?.Invoke();}
        catch(Exception error){Say(Display.Error(error),true);}
    }

    internal bool TrySelectFromBrowser(DriveChoice item,char? letter,bool resources)
    {
        if(closing || running!=null || !IsEnabled || pendingRecovery!=null || LocalChanges.IsChecked==true ||
            logPath!=null || RecoveryPane.Visibility==Visibility.Visible)return false;
        // SelectionChanged resets consent, even when returning to a record
        // equal to the previous item. Keep only one browser-supplied choice.
        if(previousChoice!=null)
            for(int i=0;i<choices.Count;i++)
                if(ReferenceEquals(choices[i],previousChoice)){choices.RemoveAt(i);break;}
        ShowHome(false);
        previousChoice=item;
        choices.Insert(0,item);
        Sources.SelectedIndex=0;
        AllowRisk.IsChecked=false;
        Streams.IsChecked=resources;
        if(letter.HasValue)unavailableLetter=letter;
        RefreshLetters(letter??SelectedLetter());
        UpdateAction();
        Scroll.ScrollToTop();
        return true;
    }
}
