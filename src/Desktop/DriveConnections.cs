using System.IO;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    char FreeHomeLetter(DriveStatus[] active)=>letters().FirstOrDefault(c=>
        c is >= 'D' and <= 'Z' && !unverified.Contains(c) && !active.Any(s=>s.Letter==c));

    // A worker outlives its UI. It intentionally hides its full path and
    // hardware identity. Display names can suggest choices, never authorize
    // a connection, an automatic reveal, a workspace or a detach.
    DriveStatus[] PossibleConnections(DriveRequest request,DriveStatus[] active)
    {
        bool Suggest(DriveStatus drive)
        {
            if(!drive.ReadOnly || drive.NeedsAttention || drive.Snapshot!=null ||
                drive.NativeTargetName!=null || drive.DeviceWorkspace!=null || drive.WorkspaceName!=null ||
                drive.PublishedWorkspace || drive.Capacity<=0 || unverified.Contains(drive.Letter) ||
                !DriveController.SameConnection(drive,drive))return false;
            if(homeSessions.TryGetValue(drive.SessionId,out var item) &&
                DriveController.SameConnection(item.Expected,drive))return false;
            if(request.Demo)return drive.SourceKind=="demo";
            if(request.Device is {} disk)
                return drive.SourceKind=="device" && drive.SourceName==disk.ToString() && drive.Capacity<=disk.Size;
            return drive.SourceKind=="image" && request.Images is [var file] &&
                string.Equals(drive.SourceName,Path.GetFileName(file),StringComparison.OrdinalIgnoreCase);
        }
        return active.Where(Suggest).OrderBy(s=>s.Letter).ToArray();
    }

    async Task<int> ChooseConnection(DriveRequest request,DriveStatus[] matches,bool free,CancellationToken cancel)
    {
        var choices=matches.Select((s,i)=>
        {
            string title=Label(s.VolumeName).Trim();
            string details=DriveText.ConnectedDetails(Display.Size(s.Capacity));
            var warning=new DriveCard(s,true).Warning;
            if(!string.IsNullOrWhiteSpace(warning))details+=(UiLanguage.English?". ":"。")+warning;
            return new HomeVolume(i,$"{s.Letter}:  ·  "+(title.Length==0?DriveText.Untitled:title),details,null,DriveText.OpenShort(s.Letter));
        }).ToList();
        string? reason=!free?DriveText.NoLetterAvailable:MountRuntime.Version==null?DriveText.NoWinFsp:null;
        choices.Add(new(matches.Length,DriveText.SeparateDrive,reason??DriveText.PreserveDrives,reason,DriveText.NewLetter));
        string prompt=request.Demo?DriveText.ExistingDemo:
            request.Device!=null?DriveText.ExistingDisk:
            DriveText.ExistingImage;
        return await PresentChoices([..choices],prompt,cancel)??throw new OperationCanceledException(cancel);
    }
}
