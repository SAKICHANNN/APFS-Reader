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
            string details=$"已打开  ·  只读  ·  {Display.Size(s.Capacity)}";
            var warning=new DriveCard(s,true).Warning;
            if(!string.IsNullOrWhiteSpace(warning))details+="。"+warning;
            return new HomeVolume(i,$"{s.Letter}:  ·  "+(title.Length==0?"未命名":title),details,null,$"打开 {s.Letter}:");
        }).ToList();
        string? reason=!free?"当前没有可用的空闲盘符。":MountRuntime.Version==null?"未检测到 WinFsp。":null;
        choices.Add(new(matches.Length,"另外打开",reason??"使用新的只读盘符，保留上面的连接。",reason,"分配新盘符"));
        string prompt=request.Demo?"示例盘已经打开。选择已有盘符可以直接查看文件。":
            request.Device!=null?"有名称相同的硬盘。请先核对盘符和卷名，再选择已有连接或另外打开。":
            "已有同名镜像。名称相同的文件可能来自不同文件夹。请选择已有盘符，或另外打开刚选的文件。";
        return await PresentChoices([..choices],prompt,cancel)??throw new OperationCanceledException(cancel);
    }
}
