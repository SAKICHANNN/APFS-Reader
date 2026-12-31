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
                drive.NativeTargetName==null?"本地可编辑":drive.NativeExistingSha256!=null?"编辑独立副本":
                drive.NativeHistoryStartXid!=null?"接续原卷":"可写新卷";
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

    static async Task<int> EditDrive(char? letter)
    {
        bool en=System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName!="zh";
        Status(en?"Checking the original and both destination names…":"正在核对原件、副本和工作区文件名…");
        var plan=NativeVolumes.PreviewCopy(opt.Get("image")!,opt.Get("to")!,opt.Get("expected"),Token);
        string target=Path.GetFileName(plan.Destination),journal=Path.GetFileName(plan.Workspace);
        string warning=en?
            "Keep both images private. They share APFS identifiers and may contain deleted files. Open one at a time.":
            "新旧镜像的卷标识相同，请勿同时挂载。可能包含已删除的文件，请妥善保管。";
        if(plan.UsesSparseStorage)warning+=en?
            $" Copying elsewhere may require {Display.Size(plan.ImageBytes)}.":
            $" 复制到别处可能需要 {Display.Size(plan.ImageBytes)} 空间。";
        if(plan.SourceDisk!=null)warning+=en?
            " The copy gets new GPT IDs. Use the whole .img SHA-256 with --expected.":
            " 副本会使用新的磁盘和分区编号。--expected 请用整份 .img 的 SHA-256。";
        if(opt.Has("preview"))
        {
            if(!opt.Json)
            {
                static void Line(string value)=>Console.WriteLine(Safe(value));
                Line(en?$"Checked {plan.VolumeName}. No files were created and no drive was started.":
                    $"已核对 {plan.VolumeName}，未创建文件，未挂载盘符。");
                Line(en?$"New copy and journal  {target} and {journal}":$"副本和工作区  {target}、{journal}");
                Line(en?$"Image size  {Display.Size(plan.ImageBytes)}    Initial copy budget  {Display.Size(plan.SeedBytes)}":
                    $"镜像大小  {Display.Size(plan.ImageBytes)}    首次复制预计占用  {Display.Size(plan.SeedBytes)}");
                Line(en?$"Free space needed on this PC  {Display.Size(plan.MinimumFreeBytes)}":
                    $"本机至少需可用  {Display.Size(plan.MinimumFreeBytes)}");
                Line(en?$"Estimated space for edits  {Display.Size(plan.EditBytes)}":$"预计可写  {Display.Size(plan.EditBytes)}");
                Line(en?$"Original SHA-256  {plan.SourceSha256}":$"原件 SHA-256  {plan.SourceSha256}");
                if(plan.SourceDisk is {} layout)
                {
                    Line(en?$"APFS partition  {Display.Size(plan.PartitionBytes)}    Sector size  {layout.SectorBytes} bytes":
                        $"APFS 分区  {Display.Size(plan.PartitionBytes)}    扇区大小  {layout.SectorBytes} 字节");
                    Line(en?$"Partition SHA-256  {plan.SourcePartitionSha256}":$"分区 SHA-256  {plan.SourcePartitionSha256}");
                }
                Line(warning);
                return 0;
            }
            Emit(plan.SourceDisk==null?
                new {type="copy-preview",source=Path.GetFileName(plan.Image),target,journal,
                    plan.VolumeName,plan.VolumeId,plan.ContainerId,plan.Checkpoint,plan.ImageBytes,plan.SeedBytes,plan.UsesSparseStorage,
                    plan.SourceSha256,expectedMatched=opt.Has("expected"),plan.MinimumFreeBytes,plan.EditBytes,warning}:
                new {type="copy-preview",diskImage=true,source=Path.GetFileName(plan.Image),target,journal,
                    plan.VolumeName,plan.VolumeId,plan.ContainerId,plan.Checkpoint,plan.ImageBytes,plan.SeedBytes,plan.UsesSparseStorage,
                    plan.SourceDisk,plan.SourcePartitionSha256,plan.PartitionBytes,plan.SourceSha256,
                    expectedMatched=opt.Has("expected"),plan.MinimumFreeBytes,plan.EditBytes,warning},"");
            return 0;
        }
        if(letter==null)throw new ArgumentException("Select a drive letter.");
        var drive=await NativeVolumes.StartCopyAsync(plan,letter.Value,Token,new DriveProgress());
        Emit(new {type="drive",drive,warning},(en?
            "Edit the private copy. Close your files and detach to finish saving. ":
            "可以编辑独立副本了。请先关闭文件，再安全卸载以完成保存。")+warning);
        DescribeDrive(drive);
        return 0;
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
        if(opt.Command=="edit-drive")return await EditDrive(letter);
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
            {
                Console.WriteLine(Safe($"已生成 {ended.NativeTargetName}。整份 .img 文件 SHA-256  {whole}"));
                Console.WriteLine(Safe($"其中的 APFS 分区 SHA-256  {ended.NativeSha256}"));
            }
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
