using Apfs.Reader;

namespace Apfs.Desktop;

public static class LocalDriveText
{
    static bool En=>UiLanguage.English;
    internal static string Resume=>En?"Open a local drive":"打开本地盘";
    internal static string Intro(bool resume)=>resume?
        (En?"Browse or edit your files in File Explorer. Changes stay on this PC.":
            "在资源管理器中查看或编辑文件，改动保存在这台电脑上。"):
        (En?"Use a drive letter in Windows apps. Save a separate APFS image when you want to share it.":
            "像普通盘符一样在 Windows 中编辑。需要分享时，可另存为独立的 APFS 镜像。");
    internal static string DropHelp=>En?
        "Drop a local .apfswork file or its matching .starter.apfs. Use Open image for other formats.":
        "请拖入本机的 .apfswork 文件或配套的 .starter.apfs。其他格式请使用“打开镜像”。";
    internal static string PickTitle(bool resume)=>resume?
        (En?"Choose the workspace":"选择改动文件"):(En?"Save a new local drive":"保存新的本地盘");
    internal static string Pick(bool resume)=>resume?(En?"Choose file":"选择文件"):SetupText.PickLocation;
    internal static string Destination(bool resume)=>resume?(En?"Workspace":"改动文件"):(En?"Save on this PC":"本机保存位置");
    internal static string PathHint(bool resume)=>resume?
        (En?"Choose the .apfswork file. Keep the matching starter beside it.":"请选择 .apfswork 文件。配套的起始镜像需保留在同一文件夹。"):
        (En?"Choose a new name on a local NTFS drive. Two files will be created.":
            "在本机 NTFS 磁盘选择一个新名称。程序会创建两个文件。");
    internal static string Filter=>En?"Local drive (*.apfswork)|*.apfswork":"本地盘 (*.apfswork)|*.apfswork";
    internal static string HomeFilter=>DriveText.ImageTypes+"|"+PairFilter+"|"+DriveText.AllTypes;
    internal static string PairFilter=>En?
        "Local drive (*.apfswork, *.starter.apfs)|*.apfswork;*.starter.apfs":
        "本地盘 (*.apfswork, *.starter.apfs)|*.apfswork;*.starter.apfs";
    internal static string StarterTitle=>En?"Looking for your files?":"要查看之前保存的文件吗？";
    internal static string StarterIntro=>En?
        "This looks like a starter image. A local drive keeps your files in its workspace. The starter alone will look empty.":
        "你选的可能是起始镜像。本地盘的文件保存在配套的改动文件里，单独打开起始镜像会看到空盘。";
    internal static string StarterHint=>En?
        "Check the matching workspace name. Keep both files in the same folder.":
        "请核对配套的改动文件名称。两个文件需要保留在同一个文件夹里。";
    internal static string OnlyImage=>En?"Open just the starter (read-only)":"只读打开起始镜像（不含改动）";
    internal static string WorkspaceIntro=>En?
        "For a local drive, keep the matching starter beside this file. For edits to another image or disk, use Advanced.":
        "本地盘需要同一文件夹下的配套起始镜像。其他镜像或硬盘的改动文件请从高级工具打开。";
    internal static string RecordFilter=>En?"Workspace check (*.apfscheck)|*.apfscheck":"核对记录 (*.apfscheck)|*.apfscheck";
    public static string CheckTitle=>En?"Last saved check":"上次保存的核对记录";
    public static string ChooseCheck=>En?"Choose check":"选择记录";
    public static string TryComputer=>En?"Use check on this PC":"使用本机记录";
    public static string KeepHere=>En?"Save my check on this PC when I disconnect here":
        "在本窗口断开本机盘时，自动保存核对记录";
    internal static string FromComputer=>En?
        "Using this PC’s check. The drive files will be verified before opening.":
        "已选择本机记录，打开前会核对两个文件。";
    internal static string MissingHere=>En?
        "No check on this PC for this path. Choose your saved check.":
        "本机没有这个路径的核对记录。请选择另存的记录。";
    internal static string ComputerProblem=>En?
        "Couldn’t verify the records on this PC. Choose the last check you saved separately.":
        "无法核实本机记录。请选择上次单独保存的核对记录。";
    internal static string CannotKeep=>En?
        "This PC’s check is unavailable or different. Keep a separate check and untick the optional save to continue.":
        "本机记录不可用或与所选记录不同。请保留单独的核对记录，取消自动保存后再继续。";
    internal static string AutoFinish=>En?
        "Disconnect this drive in this window to save your check on this PC.":
        "请在本窗口断开盘符，以便自动保存本机记录。";
    internal static string ActiveTitle=>En?"Your next check is still pending":"还有核对记录等待断开后保存";
    internal static string ActiveHint=>En?
        "Closing this window leaves connected drives running and stops automatic saving. Choose Back and disconnect here to save your next check.":
        "关闭窗口会保留已连接的盘符，但会取消本次自动保存。请选择返回，并在这里断开盘符来保存新记录。";
    internal static string CloseAnyway=>En?"Close without the next check":"放弃本次自动保存并关闭";
    internal static string SaveCompleted=>En?"Save available checks…":"保存已有记录…";
    internal static string SavedHere=>En?"Check saved on this PC.":"核对记录已保存在本机。";
    internal static string StoredHere=>En?
        "Check saved on this PC. Keep a separate copy for another PC or if you move the files.":
        "记录已存到本机。换电脑或移动文件前，请另存一份记录。";
    internal static string ManualCheck=>En?
        "Drive disconnected. This PC couldn’t save the check. Choose Save check before closing.":
        "盘符已断开，但本机未能保存记录。请在关闭前选择“保存核对记录”。";
    internal static string CheckHint=>En?
        "Use this PC’s check or choose a saved file. Without a check, a preview or copy could show an older version.":
        "请选择本机记录或单独保存的核对文件。没有记录时，预览和副本里的内容可能是旧版本。";
    public static string ViewOnly=>En?"Preview files read-only":"只读预览文件";
    internal static string CheckingPreview=>En?"Checking both files before opening a read-only preview…":
        "正在核对两个文件并准备只读预览…";
    internal static string PreviewChecked=>En?"Read-only preview · Check matched":"只读预览 · 记录相符";
    internal static string PreviewInspect=>En?"Read-only preview · No check":"只读预览 · 未提供记录";
    internal static string PreviewRisk=>En?"No saved check. You may be viewing an earlier version.":
        "没有提供核对记录，看到的内容可能来自较早的版本。";
    internal static string PreviewBusy=>En?"Close the current drive before opening this version.":
        "请先断开当前盘符，再打开这个版本。";
    internal static string PreviewFailed=>En?
        "Couldn’t open the preview. Check the file pair and the saved check. Disconnect any drive using these files first.":
        "未能打开预览。请核对两个配套文件和所选记录，并先断开正在使用这些文件的盘符。";
    internal static string Known=>En?"Using the latest check from this window.":"将使用本窗口最近一次保存的核对记录。";
    internal static string CheckSelected(string name)=>En?$"Selected {name}. The files will be checked before opening.":
        $"已选择 {name}，打开前会核对文件。";
    internal static string Open=>En?"Verify and edit":"核对并编辑";
    internal static string Alternative(bool resume)=>resume?
        (En?"Resume a saved APFS image…":"继续编辑已有的 APFS 镜像…"):
        (En?"Create a fixed-size APFS image instead…":"改用固定容量的 APFS 镜像…");
    public static string Pair=>En?"Keep these files together":"这两个文件需一起保留";
    public static string ClearEstimate=>En?"Clear estimate":"清除估算";
    public static string MeasureHint=>En?
        "Check names and sizes only. Open the drive before copying files yourself.":
        "只检查文件名和大小。打开磁盘后，请自行复制文件。";
    internal static string BatchWarning(LocalCopyEstimate? pick,LocalDriveSpace? space)
    {
        if(pick is {FitsDrive:true} && space is {HostFreeBytes:>=0} && space.HostFreeBytes<pick.MinimumHostBytes)
        {
            string gap=DriveSpace.Format(pick.MinimumHostBytes-space.HostFreeBytes,true);
            return En?$"At least {gap} more needed. Change location or clear the estimate.":
                $"至少还差 {gap}。请更换保存位置或清除估算。";
        }
        return En?"Choose other files or clear the estimate to start empty.":
            "请重选文件，或清除估算后创建空盘。";
    }

    internal static string Batch(LocalCopyEstimate pick,LocalDriveSpace? space)
    {
        switch(pick.Limit)
        {
            case LocalCopyLimit.Name:
                return En?"One or more names cannot be used on this drive. Check the spelling or choose other files.":
                    "有文件名无法在新盘上使用。请检查文件名或重选文件。";
            case LocalCopyLimit.Duplicate:
                return En?"Two names match in Windows. Choose files with different names for the same folder.":
                    "Windows 会把其中两个文件名视为同名。放入同一文件夹时，请选择名称不同的文件。";
            case LocalCopyLimit.Items:return SetupText.TooMany(LocalDrives.MaxEntries);
            case LocalCopyLimit.Capacity:
                string maximum=DriveSpace.Format(LocalDrives.CapacityBytes);
                return En?$"This selection exceeds the {maximum} drive limit. Choose fewer or smaller files.":
                    $"所选文件超出 {maximum} 的本机盘上限。请减少文件数量或选择更小的文件。";
            case LocalCopyLimit.Metadata:
                return En?"There are too many long names for this much data. Choose fewer files or shorten their names.":
                    "所选文件较多，目录没有足够空间保存这些长文件名。请减少文件数量或缩短文件名。";
            case LocalCopyLimit.None:break;
            default:return SetupText.SizeReadError;
        }
        string size=DriveSpace.Format(pick.DriveBytes,true);
        string need=DriveSpace.Format(pick.MinimumHostBytes,true);
        string files=pick.FileCount==1?"1 file":$"{pick.FileCount:N0} files";
        if(space!=null && !pick.HasRoom(space))
            return En?$"Not enough room for {files}. Choose a location with at least {need} free, or clear the estimate.":
                $"此处放不下这 {pick.FileCount:N0} 个文件。请选择至少有 {need} 可用空间的位置，或清除估算。";
        return En?$"{files}  ·  {size} on the new drive. Leave at least {need} free on this PC. Allow extra space for edits. No files copied.":
            $"已选 {pick.FileCount:N0} 个文件，新盘需 {size}，电脑至少需 {need} 可用空间。请为编辑留出余量。未复制文件。";
    }

    public static string CheckSpace=>En?"Check space":"检查空间";
    internal static string Available(LocalDriveSpace space)
    {
        string free=DriveSpace.Format(space.HostFreeBytes);
        if(!space.CanCreate)
        {
            string need=DriveSpace.Format(LocalDrives.MinimumFreeBytes,required:true);
            return En?$"Only {free} free here. Choose a location with at least {need} free.":
                $"此处仅剩 {free}。请选择至少有 {need} 可用空间的位置。";
        }
        string room=DriveSpace.Format(space.InitialFreeBytes);
        return En?$"About {room} available on the new drive. This location has {free} free.":
            $"新盘预计可用 {room}。保存位置剩余 {free}。";
    }
    public static string Limit=>En?
        $"Up to {DriveSpace.Format(LocalDrives.CapacityBytes)} for {LocalDrives.MaxEntries:N0} files and folders. Available space depends on this PC and earlier edits.":
        $"文件和文件夹合计最多 {LocalDrives.MaxEntries:N0} 项，容量上限 {DriveSpace.Format(LocalDrives.CapacityBytes)}。可用空间取决于电脑余量和历次改动。";
    public static string Confirm=>En?"I’ll keep both drive files and a copy of the latest check.":
        "我会保留两个配套文件和最新的核对记录。";
    internal static string PathProblem=>En?"Choose an absolute local path ending in .apfswork.":"请选择以 .apfswork 结尾的本机完整路径。";
    internal static string Creating=>En?"Creating and checking both files…":"正在创建并核对两个文件…";
    internal static string Opening=>En?"Checking the workspace before opening it in File Explorer…":"正在核对改动文件，完成后会在资源管理器中打开…";
    internal static string Finish=>En?
        "Close files before disconnecting, then save the new check to resume later.":
        "用完后请关闭文件并断开盘符，保存新的核对记录以便下次继续。";
    internal static string CopyChecked=>En?"Save a checked copy…":"另存已核对副本…";
    internal static string CopyReview=>En?"Save a copy…":"另存副本…";
    internal static string CheckedTitle=>En?"Save a copy of this drive":"另存本地盘副本";
    internal static string ReviewTitle=>En?"Save a copy for review":"另存副本以供检查";
    internal static string CheckedInfo=>En?
        "The workspace has to match the saved check. Keep both original files.":
        "工作区必须与上次的核对记录一致。请保留原来的两个文件。";
    internal static string ReviewInfo=>En?
        "Without a saved check, an older version can look complete. Compare this copy with a trusted backup.":
        "没有核对记录时，旧版本也可能看起来完整。请用可信的备份对照检查副本。";
    internal static string CopySpace=>En?
        "Use a local NTFS folder without compression or encryption. Leave at least 128 MB free after saving. Moving the image may require its full size.":
        "请选择未启用压缩或加密的本机 NTFS 文件夹。保存后至少要留出 128 MB。移到其他位置时可能需要整个镜像的空间。";
    internal static string CopySafety=>En?
        "Disconnect the drive first. Save to a new file on NTFS. The app chooses a size automatically. The two original files stay unchanged.":
        "请先断开盘符，再在本机 NTFS 盘上选择新文件名。程序自动选择容量，保留原来的两个文件。";
    public static string ReviewConsent=>En?
        "I understand this copy may be out of date. I’ll keep the original files.":
        "我了解这份副本可能不是最新版本，会保留原始文件。";
    internal static string SaveReview=>En?"Save for review":"另存供检查";
    internal static string ReviewSaved=>En?"Copy ready for review":"供检查的副本已保存";
    internal static string CheckedSaved=>En?"The workspace matched the saved check. The new image was read back.":
        "工作区与保存的核对记录一致。新镜像已读回核对。";
    internal static string FreshnessUnknown=>En?"The copy was read back. The latest version cannot be confirmed.":
        "副本已读回核对。无法确认是否为最新版本。";
    internal static string ReadCopy=>En?"Open read-only":"只读打开";
    internal static string SavedCopy(string name)=>En?$"Saved a separate image. {name}":$"已另存独立镜像。{name}";
    internal static string LocalSaveIssue=>En?
        "Couldn’t verify and save this copy. Check the file pair, the saved check if used, free space and the new filename. Keep both originals.":
        "未能完成核对和另存。请检查配套文件、所选核对记录、剩余空间和新文件名。请保留两个原始文件。";
    internal static string CopyError(Exception error)
    {
        string detail=Apfs.Reader.Display.Error(error);
        if(error is System.IO.InvalidDataException && detail.Contains("工作区完整日志 SHA-256 与预期不符"))
            return En?"The workspace doesn’t match your saved check. Keep both files and check which version you selected.":
                "工作区与所选记录不符。请保留两个原始文件，确认选择了正确的版本。";
        if(error is System.IO.FileNotFoundException or System.IO.DirectoryNotFoundException)
            return En?"A file or folder is missing. Check both file names and the destination.":
                "找不到文件或文件夹。请核对配套文件名和保存位置。";
        if(error is UnauthorizedAccessException)
            return En?"Windows denied access. Choose a folder you can write to.":detail;
        if(error is System.IO.IOException && (error.HResult&0xffff) is 32 or 33)
            return En?"A file is in use. Close it and disconnect the drive before saving.":
                "文件正在使用。请关闭文件并断开盘符，再另存副本。";
        if(!En)return detail;
        if(detail.Contains("空间不足"))return "There isn’t enough space. Leave at least 128 MB free after saving.";
        if(detail.Contains("未提交尾部"))return "A write was interrupted. Keep both originals and recover a separate copy first.";
        return detail.Any(c=>c is >= '\u3400' and <= '\u9fff')?LocalSaveIssue:detail;
    }
    internal static string ImageStep(string step)=>!En?step switch
    {
        "Checking the original APFS image and saved edits" or "Checking the original GPT disk and saved edits"=>
            "正在核对原镜像和改动",
        "Checking original disk bytes"=>"正在核对整盘内容",
        "Applying the saved edits to the APFS partition"=>"正在合并 APFS 分区的改动",
        "Checking planned disk bytes"=>"正在核对计划保存的整盘内容",
        "Checking the complete GPT image"=>"正在核对完整磁盘镜像",
        "Rechecking the complete GPT image"=>"正在复核磁盘镜像，即将完成",
        "Checking original image bytes"=>"正在核对原镜像内容",
        "Applying the saved edits to a private copy"=>"正在合并保存的改动",
        "Checking planned copy bytes"=>"正在核对副本内容",
        "Writing the edited copy"=>"正在写入副本",
        "Checking the new APFS volume"=>"正在核验副本中的文件和空间",
        "Rechecking both originals"=>"正在复核原镜像和工作区",
        _=>step
    }:step switch
    {
        "准备空白 APFS 卷"=>"Preparing a new APFS volume",
        "独占打开已卸载的工作区"=>"Opening the disconnected workspace",
        "核对完整工作区日志 SHA-256"=>"Checking the workspace",
        "重放已提交的工作区，核对目录和来源格式"=>"Checking saved changes and folders",
        "再次核对输入镜像及工作区"=>"Rechecking both originals",
        "写入新镜像"=>"Writing the new image",
        "解析写出的 APFS 目录并核对文件内容"=>"Reading back folders and files",
        _=>step.Any(c=>c is >= '\u3400' and <= '\u9fff')?"Checking the image":step
    };
    internal static string Checking=>En?"Checking the location…":"正在核对保存位置…";
    internal static string Reading=>En?"Reading the saved check…":"正在读取核对记录…";
    internal static string Problem=>En?"Choose a different location or name. Both files need unused names and room to grow.":
        "请另选位置或文件名。两个文件都需要未占用的名称和足够的空间。";
    internal static string CheckProblem=>En?"Couldn’t read the saved check. Choose the original .apfscheck file.":
        "无法读取核对记录，请重新选择上次保存的 .apfscheck 文件。";
}
