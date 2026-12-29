using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static IEnumerable<Button> VolumeChoiceButtons(DependencyObject parent)
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child=VisualTreeHelper.GetChild(parent,i);
            if(child is Button button)yield return button;
            foreach(var deeper in VolumeChoiceButtons(child))yield return deeper;
        }
    }

    // A new process has a fresh UI with no remembered source paths. The
    // only inputs to this scenario are the worker's public drive fields.
    static async Task OtherManagerConnections()
    {
        var image=new DriveRequest{Images=[Path.Combine(Root,"scratch","elsewhere","Family.apfs")]};
        var drive=new DriveStatus
        {
            SessionId=Guid.NewGuid(),Letter='T',HostPid=576,StartedUtc=DateTimeOffset.UtcNow,
            SourceKind="image",SourceName="family.apfs",VolumeName="Family pictures",VolumeId=Guid.NewGuid(),
            ContainerId=Guid.NewGuid(),VolumeSerialNumber=503,VolumeXid=20,Checkpoint=20,Partition=1,Capacity=1L<<30
        };
        DriveStatus Another(char letter)=>drive with
        {
            Letter=letter,VolumeName="Other photos",SessionId=Guid.NewGuid(),VolumeId=Guid.NewGuid(),
            HostPid=letter+200,VolumeSerialNumber=letter
        };
        var other=Another('U');
        var active=new List<DriveStatus>{other,drive,Another('X') with{ReadOnly=false},Another('Y') with{Snapshot=14},
            Another('Z') with{NeedsAttention=true}};
        var opened=new List<string>();
        int mounts=0,confirmed=0;
        bool swapped=false;
        char[] available=['T','U'];
        var ops=new DriveHomeOperations(_=>throw new IOException("No scans"),(request,_,_,_)=>
        {
            mounts++;
            var fresh=Another(request.Letter!.Value);
            active.Add(fresh);
            return Task.FromResult(fresh);
        },(s,_)=>{confirmed++;return Task.FromResult(swapped?s with{VolumeSerialNumber=9}:s);},opened.Add);
        var win=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>(active.ToArray()),letters:()=>available)
        {
            HomeOps=ops,ShowActivated=false,ShowInTaskbar=false,Opacity=0,
            WindowStartupLocation=WindowStartupLocation.Manual,Left=-32000,Top=-32000
        };
        win.EnableBrowser(()=>{});
        win.ShowHome(true);
        Button Row(int i)=>VolumeChoiceButtons(win.VolumeRows).Single(b=>AutomationProperties.GetAutomationId(b)=="OpenVolume"+i);
        async Task Show(int count=3)
        {
            await Until(()=>win.Volumes.IsVisible && win.VolumeRows.Items.Count==count,"existing drive picker");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            win.UpdateLayout();
        }
        try
        {
            win.Show();
            await Until(()=>win.Actions.IsEnabled && win.Cards.Items.Count==active.Count,"fresh manager inventory");
            var first=win.OpenFromHome(image);
            await Show();
            var old=Row(1);
            Need(win.VolumePrompt.Text.Contains("同名镜像") && Row(0).Content as string=="打开 T:" &&
                old.Content as string=="打开 U:" && !Row(2).IsEnabled && win.Cancel.IsEnabled &&
                confirmed==0 && mounts==0 && opened.Count==0,"no implicit choice or drive even when no letter is free");
            Click(win.Cancel);
            await first;
            Need(confirmed==0 && mounts==0 && opened.Count==0 && win.Actions.IsEnabled,"cancel leaves drives alone");

            available=['T','U','V'];
            var reuse=win.OpenFromHome(image);
            await Show();
            old.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(!reuse.IsCompleted && confirmed==0 && Row(2).IsEnabled,"previous prompt cannot accept");
            await CenterSnap(win,"home-existing");
            win.Width=710;win.Height=490;
            await CenterSnap(win,"home-existing-small");
            var last=Row(2);
            var bottom=last.TransformToAncestor(win.Volumes).Transform(new Point(0,last.ActualHeight));
            Need(bottom.Y<=win.Volumes.ViewportHeight+1 && win.Volumes.ScrollableHeight<1,"both drives and the new-letter action fit the small window");
            Click(Row(1));
            await reuse;
            Need(opened.SequenceEqual([@"U:\"]) && confirmed==1 && mounts==0,"reuse rechecks only the selected session");

            var changed=win.OpenFromHome(image);
            await Show();
            active[0]=Another('U');
            Click(Row(1));
            await changed;
            Need(confirmed==1 && mounts==0 && opened.Count==1 && win.Notice.Text.Contains("发生变化"),
                "a new session at the chosen letter invalidates the prompt");
            changed=win.OpenFromHome(image);
            await Show();
            active[0]=other;
            Click(Row(2));
            await changed;
            Need(mounts==0 && opened.Count==1,"a changed inventory cancels a new drive choice too");

            active[0]=other with{Warning="Review this connection"};
            var warned=win.OpenFromHome(image);
            await Show();
            Need(((HomeVolume)win.VolumeRows.Items[1]).Summary.Contains("Review this connection"),
                "existing warning is visible before selection");
            Click(win.Cancel);
            await warned;
            active[0]=other;
            swapped=true;
            changed=win.OpenFromHome(image);
            await Show();
            Click(Row(0));
            await changed;
            Need(confirmed==2 && mounts==0 && opened.Count==1,"changed Windows identity prevents Explorer handoff");
            swapped=false;
            var fresh=win.OpenFromHome(image);
            await Show();
            var button=Row(2);
            Click(button);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await fresh;
            Need(mounts==1 && opened.SequenceEqual([@"U:\",@"V:\"]) && confirmed==3,"one explicit new letter");
            await win.OpenFromHome(image);
            Need(mounts==1 && confirmed==4 && opened.Count==3 && opened[^1]==@"V:\",
                "subsequent same-source action uses the new verified mapping");
        }
        finally{win.Close();}
        Console.WriteLine("PASS  separate manager: existing connections, explicit alternate, cancel and both identity races");
    }
}
