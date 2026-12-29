using System.IO;
using System.Windows;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Never provision a profile, enumerate physical drives or connect WinFsp.
    static async Task ComputerCheckWindow(string path,DriveStatus end)
    {
        string header=new('A',64);
        var started=end with{WorkspaceGeneration=0,WorkspaceBytes=4096,WorkspaceSha256=null};
        var plan=new LocalDrivePlan(path,null,header,true);
        foreach(bool fail in new[]{false,true})
        {
            var inventory=new List<DriveStatus>();
            bool stale=true;
            string? choice=null;
            int reads=0,writes=0,reveals=0,picks=0;
            var center=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>(inventory.ToArray()),letters:()=>['U'])
            {
                SelectCheckFolder=()=>{picks++;return choice;},
                CheckOps=new((file,_)=>
                {
                    Interlocked.Increment(ref reads);
                    if(file!=path)throw new IOException();
                    return ImageWorkspaceReceipt.Capture(stale?end:started with{WorkspaceSha256=header});
                },(file,expected,first,last)=>
                {
                    if(file!=path || expected!=header || first!=started || last!=end)throw new InvalidDataException();
                    Interlocked.Increment(ref writes);
                    if(fail)throw new IOException();
                }),
                LocalOps=new((_,_,_)=>throw new InvalidOperationException(),
                    (request,digest,_,_)=>
                    {
                        if(request.Workspace!=path || !request.LocalDrive || digest!=header)throw new IOException();
                        inventory.Add(started);
                        return Task.FromResult(started);
                    },(_,_,_,_,_,_)=>throw new InvalidOperationException()),
                HomeOps=new(_=>throw new InvalidOperationException(),(_,_,_,_)=>throw new InvalidOperationException(),
                    (current,_)=>Task.FromResult(current),_=>reveals++),
                ShowActivated=false,ShowInTaskbar=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
                Left=-32000,Top=-32000
            };
            center.ShowHome(true);
            try
            {
                center.Show();
                await Until(()=>center.Actions.IsEnabled && center.HomeEdit.IsVisible,"computer check home ready");
                Need(reads==0 && writes==0,"no implicit profile access at startup");
                await center.StartLocal(plan);
                Need(reads==1 && inventory.Count==0 && reveals==0 && center.Notice.Text.Contains(LocalDriveText.CannotKeep),
                    "stale profile stops before connecting");
                stale=false;
                if(fail)
                {
                    await center.StartLocal(plan with{Remember=false});
                    Need(reads==1 && inventory.Count==1 && reveals==1 && writes==0 &&
                        center.Notice.Text.Contains(LocalDriveText.Finish),"an unchecked option never reads the profile");
                }
                await center.StartLocal(plan);
                Need(reads==2 && inventory.Single()==started && reveals==(fail?2:1) && writes==0,
                    "explicit save on a new or reused connection");
                Need(center.Notice.Text.Contains(LocalDriveText.AutoFinish),"disconnect in the session that opted in");
                center.Close();
                Need(center.ReviewingReceipts && center.ExitSave.Visibility==Visibility.Collapsed &&
                    center.ExitHint.Text==LocalDriveText.ActiveHint && writes==0,"warn before closing with a pending check");
                Click(center.ExitBack);
                Need(!center.ReviewingReceipts && writes==0,"return without detaching or saving");
                if(fail)
                {
                    string previous=new('E',64);
                    center.RememberImageLog(end with{SessionId=Guid.NewGuid(),WorkspaceName="Earlier.apfswork",
                        SourceName="Earlier.starter.apfs",WorkspaceSha256=previous});
                    center.Close();
                    // Switching away from the empty review can reattach
                    // the ScrollViewer template on the next layout pass.
                    await Until(()=>center.ExitSave.IsVisible && center.ExitSave.ActualHeight>0,
                        "completed check action becomes visible");
                    Need(center.ReviewingReceipts && center.ExitSave.IsVisible && center.PendingNames.Length==1 &&
                        center.ExitHint.Text.Contains(LocalDriveText.ActiveHint) &&
                        center.ExitSave.Content.Equals(LocalDriveText.SaveCompleted),"mixed pending and completed checks");
                    var output=Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!,"completed-checks"));
                    Click(center.ExitSave);
                    Need(picks==1 && center.ReviewingReceipts && output.GetFiles().Length==0,"folder choice cancelled");
                    choice=output.FullName;
                    Click(center.ExitSave);
                    await Until(()=>picks==2 && !center.ReviewingReceipts,"finish saving the completed check");
                    Need(center.IsVisible && !center.ReviewingReceipts && writes==0 &&
                        ImageWorkspaceReceipt.Load(output.GetFiles().Single().FullName).WorkspaceSha256==previous &&
                        center.Notice.Text.Contains(LocalDriveText.AutoFinish),
                        "save completed checks without closing a window that is still waiting");
                }
                Need(await center.EndImageSession(end with{VolumeId=Guid.NewGuid()})==(false,false) &&
                    writes==0,"foreign disconnect cannot write a check");
                inventory.Clear();
                Need(await center.EndImageSession(end)==(true,!fail) && writes==1 &&
                    center.LocalCheck(path)==end.WorkspaceSha256,"save is conditional on a tracked clean disconnect");
                center.RememberImageLog(end);
                Need(center.HomeSaved.IsVisible && center.HomeExport.IsVisible &&
                    center.HomeExport.Content.Equals(fail?DriveText.SaveCheck:DriveText.SaveCopy) &&
                    center.HomeSavedHint.Text==(fail?DriveText.CheckOffer:LocalDriveText.StoredHere),
                    "a manual copy stays available after success or failure");
                Need(await center.EndImageSession(end)==(false,null) && writes==1,"capture consumed exactly once");
                var another=started with{SessionId=Guid.NewGuid()};
                center.StartedImage(another,new(LocalDrives.Connection(path),header));
                Need(await center.EndImageSession(end with{SessionId=another.SessionId})==(true,null) && writes==1,
                    "an unrelated session does not inherit consent");
                center.Close();
                Need(center.ReviewingReceipts==fail,"only an unsuccessful save still needs review");
            }
            finally
            {
                if(center.IsVisible && !center.ReviewingReceipts)center.Close();
                if(center.ReviewingReceipts)Click(center.ExitWithout);
            }
        }
        Console.WriteLine("PASS  local check opt-in, conflict before connection, ownership and manual fallback");
    }
}
