using Apfs.Core;
using Apfs.Reader;
namespace Apfs.Cli;

internal static partial class Program
{
    sealed class DriveProgress:IProgress<string>,IProgress<NativeSaveStep>
    {
        public void Report(string message)=>Status(message);
        public void Report(NativeSaveStep step)
        {
            if(opt.Json)return;
            bool en=System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName!="zh";
            if(step==NativeSaveStep.CheckingFiles)
                Status(en?"Checking open files and saving changes…":"正在检查文件占用情况并保存改动…");
            if(step==NativeSaveStep.VerifyingImage)
                Status(en?"Verifying the image. Keep the drive connected.":"正在核对镜像，请保持硬盘连接…");
        }
    }

    // Resolve in the caller's directory. The background process has its own
    // working directory and still has to validate and pin each selected file.
    static string[] DriveImages()
    {
        if(opt.Get("image") is not string first)return [];
        string[] paths=[first,..opt.Segments];
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for(int i=0;i<paths.Length;i++)
        {
            string full=WindowsNames.FullLocalPath(paths[i],file:paths.Length>1);
            if(full.Length<=3 || !char.IsAsciiLetter(full[0]) || full[1]!=':' || full[2]!='\\' ||
                full[3..].Split('\\').Any(part=>part.IndexOfAny(Path.GetInvalidFileNameChars())>=0 || WindowsNames.Reserved(part)))
                throw new ArgumentException("请选择本机磁盘上的镜像或稀疏包。");
            if(!names.Add(full))throw new ArgumentException("同一个镜像段不能重复指定。");
            paths[i]=full;
        }
        return paths;
    }

    static void DescribeDrive(DriveStatus drive)
    {
        if(!opt.Json)
        {
            string mode=drive.ReadOnly?"只读":drive.DeviceWorkspace!=null?"源盘只读 · 改动保存在本机":
                drive.NativeTargetName==null?"本地可编辑":drive.NativeHistoryStartXid!=null?"接续原卷":"可写新卷";
            string streams=drive.ResourceStreams?"已启用 AFP_Resource":"仅文件正文";
            string version=drive.LocalPreviewGeneration is long step?$"早期版本 · 第 {step} 步":$"版本 {drive.VolumeXid}";
            Console.WriteLine(Safe($"{drive.Root}  {drive.VolumeName}  {version}  {mode} · {streams}  {drive.SourceName}"));
            if(!drive.ReadOnly)
                Console.WriteLine(Safe($"  工作区 {drive.WorkspaceName}    提交 {drive.WorkspaceGeneration}    "+
                    $"日志 {Display.Size(drive.WorkspaceBytes)}    应用写入 {Display.Size(drive.BytesWritten)}。"+
                    (drive.DeviceWorkspace==null?"请同时保留原镜像。":"请保留源盘和索引文件。")));
            if(drive.DeviceWorkspace is {} binding)
                Console.WriteLine($"  GPT 分区 {binding.PartitionNumber}    索引 SHA-256  {binding.IndexSha256}");
            if(drive.NativeTargetName is {} target)
                Console.WriteLine(Safe($"  目标 {target}    APFS 检查点 {drive.NativeXid}    "+
                    $"已写至第 {drive.NativeGeneration} 次提交    可写 {Display.Size(drive.NativeFreeBytes??0)}。请安全卸载以生成成品。"));
            Console.WriteLine($"  宿主 PID {drive.HostPid}  已读 {Display.Size(drive.BytesRead)}  活动读取 {drive.ActiveReads}  "+
                $"文件句柄约 {drive.OpenReadHandles}  拒读 {drive.DeniedDataRequests}  异常 {drive.Errors}");
            Console.WriteLine($"  卸载命令  apfs detach --drive {drive.Letter} --session {drive.SessionId:D}");
        }
        if(!string.IsNullOrWhiteSpace(drive.Warning))Console.Error.WriteLine(Safe($"{drive.Root}  {drive.Warning}"));
    }

    static async Task<int> DriveCommand()
    {
        if(opt.Command=="drives")
        {
            var inventory=await DriveController.InspectDrivesAsync(Token);
            Emit(new {type="drives",drives=inventory.ToArray(),issues=inventory.Issues},
                $"当前有 {inventory.Count} 个已核实的后台挂载。");
            foreach(var drive in inventory)DescribeDrive(drive);
            foreach(var issue in inventory.Issues)
                Console.Error.WriteLine(Safe($"{issue.Letter}:  {issue.Reason}"));
            return inventory.Issues.Count==0?0:3;
        }
        char? letter=opt.Get("drive") is string raw?char.ToUpperInvariant(raw[0]):null;
        if(opt.Command is "resume-drive" or "continue-drive")
        {
            Status("正在比对成品摘要和最近一次提交…");
            var prior=opt.Has("disk-image")?
                NativeVolumes.InspectPreviousDisk(opt.Get("image")!,opt.Get("expected")!,Token):
                NativeVolumes.InspectPrevious(opt.Get("image")!,opt.Get("expected")!,Token);
            var history=opt.Command=="continue-drive";
            var drive=history?
                await NativeVolumes.ContinueAsync(prior,opt.Get("to")!,letter!.Value,Token,new DriveProgress(),opt.Get("history-key")):
                await NativeVolumes.ResumeAsync(prior,opt.Get("to")!,letter!.Value,Token,new DriveProgress());
            Emit(new {type="drive",drive},history?
                "已接续原卷。新旧文件将共享卷标识，请勿同时挂载。原件保持只读。":
                "已从核对过的成品创建可编辑的新版本。原镜像保持只读。");
            DescribeDrive(drive);
            return 0;
        }
        if(opt.Command=="new-drive")
        {
            int mib=checked((int)opt.Number("size-mib")!.Value);
            string target=opt.Get("to")!,label=opt.Get("label")??"APFS";
            var drive=opt.Has("disk-image")?
                await NativeVolumes.StartDiskAsync(target,mib,label,letter!.Value,
                    checked((int)(opt.Number("sector-size")??512)),Token,new DriveProgress()):
                await NativeVolumes.StartAsync(target,mib,label,letter!.Value,Token,new DriveProgress());
            Emit(new {type="drive",drive},"已挂载实验性可写新卷。请保留底本和工作区，安全卸载后检查成品。");
            DescribeDrive(drive);
            return 0;
        }
        if(opt.Command=="detach")
        {
            var expected=await DriveController.QueryAsync(letter!.Value,Token)
                ??throw new IOException("未能核实该盘符上的后台挂载。请运行 apfs drives 查看。");
            if(expected.Letter!=letter || opt.Get("session") is string id && expected.SessionId!=Guid.Parse(id))
                throw new IOException("盘符与挂载会话不匹配，未卸载。请运行 apfs drives 重新核实。");
            if(expected.DeviceWorkspace!=null && (!opt.Has("session") || opt.Has("save-image")))
                throw new IOException("请用 --session 指定本次设备工作区的会话编号。不能将其直接另存为镜像。");
            if(expected.NativeTargetName!=null && !opt.Has("session"))
                throw new IOException("请用 --session 指定本次可写新卷的会话编号。");
            if(opt.Get("save-image") is string target)
                return await DetachAndSave(expected,target,(int?)opt.Number("size-mib"));
            // Pass the verified identity even when a human specified only a drive letter.
            var ended=await DriveController.DetachWithProgressAsync(expected,new DriveProgress(),Token);
            if(ended.DeviceWorkspace!=null)
            {
                var code=DeviceWorkspaceReceipt.Capture(ended).Encode();
                Emit(new {type="detached",drive=ended,deviceReceipt=code},$"已卸载后台盘符 {ended.Root}。");
                if(!opt.Json)Console.WriteLine($"请另行保存设备回执，重开时可用 --device-receipt {code}");
            }
            else Emit(new {type="detached",drive=ended},$"已卸载后台盘符 {ended.Root}。");
            if(!opt.Json && ended.NativeDiskSha256 is string whole)
                Console.WriteLine(Safe($"已生成 {ended.NativeTargetName}。整份 .img 文件 SHA-256  {whole}"+
                    $"\n其中的 APFS 分区 SHA-256  {ended.NativeSha256}"));
            else if(!opt.Json && ended.NativeSha256 is string digest)
                Console.WriteLine(Safe($"已生成 {ended.NativeTargetName}，检查点 {ended.NativeXid}，完整 SHA-256  {digest}"));
            if(!opt.Json && ended.NativeHistoryKey is {} historyKey)
                Console.WriteLine($"请与整卷摘要一同独立保存接续凭据  {historyKey}");
            if(!opt.Json && ended.WorkspaceSha256 is string fingerprint)
            {
                Console.WriteLine($"工作区第 {ended.WorkspaceGeneration:N0} 次提交，预期 SHA-256  {fingerprint}");
                Console.WriteLine(ended.DeviceWorkspace!=null?
                    "完整工作区回读通过。也可单独保存索引及工作区摘要，重开时分别传入 --expected-index 和 --expected-workspace。拔线前请在 Windows 安全移除设备。":
                    "另存 APFS 镜像时可用 --expected-workspace 和此摘要核对完整工作区。");
            }
            return 0;
        }
        var request=opt.DeviceReceipt is {} saved?
            saved.Reopen(SelectDevice(opt.Get("device")!),Guid.Parse(opt.Get("volume")!),letter,
                opt.Get("partition-index")!,opt.Get("workspace")!):
            new DriveRequest
        {
            Demo=opt.Has("demo"),Images=DriveImages(),
            Device=opt.Get("device") is string device?SelectDevice(device):null,
            Letter=letter,Partition=(int?)opt.Number("partition"),
            Volume=opt.Get("volume") is string volume?Guid.Parse(volume):null,
            Checkpoint=opt.Number("checkpoint"),Snapshot=opt.Number("snapshot"),
            Workspace=opt.Get("create-workspace")??opt.Get("workspace"),CreateWorkspace=opt.Has("create-workspace"),
            PartitionIndex=opt.Get("partition-index"),ExpectedIndex=opt.Get("expected-index"),
            ExpectedWorkspace=opt.Get("expected-workspace"),
            AllowPartial=opt.Accept,ResourceStreams=opt.Has("resource-streams"),CheckSpace=opt.Has("check-space")
        };
        var mounted=opt.Get("volume-name") is string name?
            await DriveController.OpenReadOnlyAsync(request,(items,cancel)=>
            {
                cancel.ThrowIfCancellationRequested();
                var normalized=name.Normalize();
                var found=items.Select((v,index)=>(v.Name,index)).Where(row=>
                    string.Equals(row.Name.Normalize(),normalized,StringComparison.OrdinalIgnoreCase)).ToArray();
                if(found.Length!=1 || found[0].Name!=name)
                    throw new ArgumentException("未找到名称完全一致且唯一的卷。请用「浏览与核对」核对卷名。");
                return Task.FromResult<int?>(found[0].index);
            },Token,new DriveProgress()):
            await DriveController.StartAsync(request,Token,new DriveProgress());
        Emit(new {type="drive",drive=mounted},mounted.ReadOnly?"已在后台挂载，可以关闭命令窗口。":
            mounted.DeviceWorkspace!=null?"实验性设备工作区已挂载。原盘只读，编辑只存入本机 .apfswork 文件。":
            "本地工作区已挂载。编辑仅保存在 .apfswork 文件，原始 APFS 镜像保持只读。");
        DescribeDrive(mounted);
        return 0;
    }
}
