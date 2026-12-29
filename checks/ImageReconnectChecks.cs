using System.IO;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Capture immutable launch plans, never call Start. Use only
    // disconnected synthetic status records and an empty inventory.
    static void ReconnectPlans(string image,string workspace,string digest)
    {
        var start=new DriveStatus
        {
            SessionId=Guid.NewGuid(),HostPid=145,StartedUtc=DateTimeOffset.UtcNow,Letter='U',
            SourceKind="image",SourceName=Path.GetFileName(image),ContainerId=Guid.NewGuid(),VolumeId=Guid.NewGuid(),
            VolumeName="Studio",VolumeSerialNumber=21,VolumeXid=1,Partition=1,Checkpoint=1,
            ReadOnly=false,WorkspaceName=Path.GetFileName(workspace),WorkspaceGeneration=1,WorkspaceBytes=12288
        };
        var end=start with{WorkspaceGeneration=2,WorkspaceBytes=20480,WorkspaceSha256=digest};
        var center=new DriveCenter(new("Test","Offline",new DriveRequest{Images=[image]}),
            list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>([]),letters:()=>[]);
        try
        {
            var plain=center.PlanConnection('U');
            Need(plain.Request.Workspace==null && plain.Expected==null,"no check for read-only");
            center.LocalChanges.IsChecked=true;
            center.SelectLog(workspace,true);
            var first=center.PlanConnection('U');
            Need(first.Expected==null && first.Request.CreateWorkspace,"create never reuses a digest");
            center.StartedImage(start,first);
            center.SelectLog(workspace,false);
            Need(center.PlanConnection('U').Expected==null,"opening status is not a receipt");
            foreach(var other in new[]{end with{VolumeId=Guid.NewGuid()},end with{HostPid=146},end with{Letter='V'},
                end with{WorkspaceGeneration=0,WorkspaceBytes=4096},end with{WorkspaceSha256=null},
                end with{Errors=1},end with{SessionId=Guid.NewGuid()},end with{RecoveredTailBytes=1}})
                Need(!center.RememberFinal(other) && center.PlanConnection('U').Expected==null,"ignore unrelated close");
            Need(center.RememberFinal(end) && !center.RememberFinal(end),"consume one clean disconnect");
            var open=center.PlanConnection('W');
            Need(open.Expected==digest && open.Request.Letter=='W' && !open.Request.CreateWorkspace &&
                open.Request.Workspace==workspace && center.LocalHint.Text.Contains("saved version"),
                "checked reconnect follows the file across letters");
            center.SelectLog(Path.ChangeExtension(workspace,"other.apfswork"),false);
            Need(center.PlanConnection('U').Expected==null && open.Expected==digest &&
                !center.LocalHint.Text.Contains("saved version"),"selection change never repurposes the check");
            center.AddImage(Path.ChangeExtension(image,"moved.apfs"));
            center.LocalChanges.IsChecked=true;
            center.SelectLog(workspace,false);
            Need(center.PlanConnection('V').Expected==digest,"image rename cannot remove the journal check");
            center.SelectLog(workspace,true);
            Need(center.PlanConnection('U').Expected==null,"explicit creation remains distinct");
            center.LocalChanges.IsChecked=false;
            Need(center.PlanConnection('U').Expected==null && !center.LocalHint.Text.Contains("saved version"),
                "reset the protected hint when leaving editable mode");
            center.AddImage(image);
            center.LocalChanges.IsChecked=true;
            center.SelectLog(workspace,false);
            var current=end with{Letter='W',SessionId=Guid.NewGuid(),WorkspaceSha256=null};
            center.StartedImage(current,open);
            Need(center.PlanConnection('U').Expected==digest,"starting alone does not erase the old check");
            string updated=new('C',64);
            Need(center.RememberFinal(current with{WorkspaceGeneration=3,WorkspaceBytes=28672,WorkspaceSha256=updated}) &&
                center.PlanConnection('U').Expected==updated && open.Expected==digest,"fresh receipt on clean detach");
        }
        finally{center.Close();}
        Console.WriteLine("PASS  checked image reconnect plans and session ownership");
    }
}
