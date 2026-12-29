namespace Apfs.Desktop;

public static partial class SetupText
{
    internal static string SpaceUnknown =>
        UiLanguage.English ?
            "Could not confirm free space. No new volume was created." :
            "无法确认新卷可用空间，已停止新建。";
    internal static string PartitionCapacity => UiLanguage.English ? "Partition size" : "分区容量";
    public static string ImageCapacity => UiLanguage.English ? "Image size" : "镜像容量";
    internal static string DiskDestination =>
        UiLanguage.English ?
            "Use a new .img on a fixed NTFS drive. Allow 2 MiB for the partition table." :
            "选择本机固定 NTFS 盘上的新 .img 文件。分区表和对齐空间另占 2 MiB。";
    public static string ImageDestination =>
        UiLanguage.English ?
            "Choose a new .apfs file on a fixed local NTFS drive, or paste a full path. Existing files are kept." :
            "选择本机固定 NTFS 盘上的新 .apfs 文件，或粘贴完整路径。已有文件不会被覆盖。";
    internal static string BaseSuffix =>
        UiLanguage.English ?
            "Shorten the filename or path to allow for the .base.apfs suffix." :
            "底本需要追加 .base.apfs 后缀。请缩短文件名或保存路径。";
    internal static string SelectSize => UiLanguage.English ? "Choose the image size." : "选择镜像容量。";
    public static string CapacityDetails => UiLanguage.English ? "How space is calculated" : "容量计算明细";
    internal static string FileLimit(string size,string needed) =>
        UiLanguage.English ?
            $"One file can use up to {size}. Keep at least {needed} free on this PC." :
            $"单个文件最大约 {size}。电脑至少需要 {needed} 可用空间。";
    internal static string RemainingSpace(string size,string needed) =>
        UiLanguage.English ?
            $"About {size} left for edits. Keep at least {needed} free on this PC." :
            $"编辑还可用约 {size}。电脑至少需要 {needed} 可用空间。";
    internal static string SpaceAfter(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"About {value1} free after {value0} ({value2} × 4,096 bytes)." :
            $"{value0}后约剩 {value1}（{value2} × 4096 字节）。";
    internal static string Continuation => UiLanguage.English ? "continuation" : "接续";
    internal static string Import => UiLanguage.English ? "import" : "导入";
    internal static string Usable(object? value0,object? value1) =>
        UiLanguage.English ?
            $"About {value0} available for files ({value1} × 4,096 bytes)." :
            $"文件可用约 {value0}（{value1} × 4096 字节）。";
    internal static string EntryCost =>
        UiLanguage.English ?
            " Each file or folder also uses 4 KiB." :
            "每个文件或文件夹另占 4 KiB。";
    internal static string Required(object? value0) =>
        UiLanguage.English ?
            $"\nAt least {value0} MiB of free space is required on this PC. " :
            $"\n本机至少需 {value0} MiB 可用空间。";
    internal static string FinalOnly => UiLanguage.English ? "Sparse output image. " : "成品";
    internal static string BaseAndFinal => UiLanguage.English ? "Sparse base and output images. " : "底本和成品";
    internal static string Sparse =>
        UiLanguage.English ?
            "Choose a folder without compression or encryption." :
            "采用稀疏存储，请选择未压缩、未加密目录。";
    internal static string SparseBase =>
        UiLanguage.English ?
            "The blank base uses sparse storage. Choose a folder without compression or encryption." :
            "空白底本采用稀疏存储，请选择未压缩、未加密目录。";
    internal static string Growth =>
        UiLanguage.English ?
            "Further edits will increase workspace size." :
            "后续修改会增加工作区占用。";
    internal static string ChoosePartition =>
        UiLanguage.English ?
            "Choose a supported partition size." :
            "请重新选择支持的分区容量。";
    internal static string CapacityChanged =>
        UiLanguage.English ?
            "The size and volume name must match the verified version. Select the saved image again." :
            "容量和卷名必须与已核对的版本一致。请重新选择成品。";
    internal static string OriginalPath =>
        UiLanguage.English ?
            "Choose a new filename. Keep the original image at its current path." :
            "请选择新文件名，原镜像及其路径需要保留。";
    internal static string DestinationPath => UiLanguage.English ? "Full destination path" : "目标完整路径";
    internal static string ShortName =>
        UiLanguage.English ?
            "Enter a short name without slashes, colons or leading or trailing spaces." :
            "请填写简短的磁盘名称，不要包含斜杠、冒号或首尾空格。";
    internal static string VolumeNameRule =>
        UiLanguage.English ?
            "Use up to 255 UTF-8 bytes. Avoid surrounding spaces, control characters, slashes, backslashes and colons." :
            "卷名不能含首尾空白、控制字符、斜杠、反斜杠或冒号，UTF-8 编码最多 255 字节。";
    internal static string NoLetter =>
        UiLanguage.English ?
            "No free letters. Reopen the list after freeing a letter." :
            "没有空闲盘符。释放盘符后请重新展开列表。";
    internal static string SelectLetter => UiLanguage.English ? "Choose another free drive letter." : "请重新选择空闲盘符。";
    internal static string DiskFilter => UiLanguage.English ? "Disk images|*.img" : "整盘镜像文件|*.img";
    internal static string ImageFilter => UiLanguage.English ? "APFS images|*.apfs" : "APFS 镜像文件|*.apfs";
    internal static string RevisionDisk => UiLanguage.English ? "New version.img" : "新版本.img";
    internal static string LocalDisk => UiLanguage.English ? "Local drive.img" : "本机盘.img";
    internal static string RevisionImage => UiLanguage.English ? "New version.apfs" : "新版本.apfs";
    internal static string MyFiles => UiLanguage.English ? "My files.apfs" : "我的文件.apfs";
    internal static string WritableImage => UiLanguage.English ? "Writable drive.apfs" : "可写盘.apfs";
    internal static string SaveDrive => UiLanguage.English ? "Choose a location for the drive file" : "选择磁盘文件的保存位置";
    internal static string SaveFinal =>
        UiLanguage.English ?
            "Choose where to save the image after disconnecting" :
            "选择安全卸载后生成的成品位置";
    internal static string CheckingPath =>
        UiLanguage.English ?
            "Checking the folder, free space and drive letter…" :
            "正在检查保存位置、可用空间和盘符…";
    internal static string CheckingPair =>
        UiLanguage.English ?
            "Checking the image, workspace location and drive letter…" :
            "正在核对新镜像和工作区的保存位置与盘符…";
    internal static string CheckingThree =>
        UiLanguage.English ?
            "Checking the folder, three filenames and drive letter…" :
            "正在核对所选位置、三个文件名和盘符…";
    internal static string LetterBusy(object? value0) =>
        UiLanguage.English ?
            $"{value0}: is in use. Choose another free letter." :
            $"盘符 {value0}: 已被占用。请重新选择空闲盘符。";
    internal static string Changed => UiLanguage.English ? "The settings changed. Check them again." : "参数已更改，请重新确认。";
    internal static string FixedTitle => UiLanguage.English ? "New fixed-size image" : "新建固定容量镜像";
    internal static string FixedGuide => UiLanguage.English ?
        "Choose space for your files. The image needs more room on this PC for earlier versions." :
        "选择存放文件的容量。电脑还需要额外空间来保留早期版本。";
    public static string GrowingDrive => UiLanguage.English ? "Use a growing local drive…" : "改用按需增长的本机盘…";
    public static string GrowingHint => UiLanguage.English ?
        "Keep a small starter file with a workspace that grows as you save. Export an APFS image later." :
        "保留小型起始文件和随写入增长的改动文件。之后可另存 APFS 镜像。";
    internal static string GrowingBudget(string need) => UiLanguage.English ?
        $" A growing drive would need at least {need} free on this PC." :
        $" 改用按需增长的本机盘，电脑至少需要 {need} 可用空间。";
    internal static string FixedNames => UiLanguage.English ?
        "Some names won’t work together in a fixed image. Choose other files or use a growing drive." :
        "部分文件名无法同时用于这个固定镜像。请重选文件或改用按需增长的本机盘。";
    internal static string GrowingCount => UiLanguage.English ?
        " For more files, try a growing drive." : " 更多文件可试用按需增长的本机盘。";
    internal static string NewLocal => UiLanguage.English ? "New local drive" : "新建本机盘";
    internal static string LocalHint =>
        UiLanguage.English ?
            "Save files in Windows apps. All edits stay on this PC." :
            "像用普通硬盘一样保存文件。所有改动都留在这台电脑上。";
    internal static string SaveLocation => UiLanguage.English ? "Save to" : "保存位置";
    internal static string NewDestination =>
        UiLanguage.English ?
            "Choose a new file on this PC. Existing files will be kept." :
            "选择电脑上的新文件。不会覆盖已有文件。";
    internal static string DriveName => UiLanguage.English ? "Drive name" : "磁盘名称";
    internal static string MyFilesLabel => UiLanguage.English ? "My files" : "我的文件";
    internal static string ShownAs => UiLanguage.English ? "Drive letter" : "显示为";
    internal static string UsableSpace => UiLanguage.English ? "Space for files" : "文件可用空间";
    internal static string LetterHint =>
        UiLanguage.English ?
            "A free letter is selected. You can change it here." :
            "已自动选择空闲盘符，也可自行更改";
    internal static string PreviousDrive => UiLanguage.English ? "Last saved image" : "上次保存的磁盘文件";
    internal static string PreviousHint =>
        UiLanguage.English ?
            "Choose an image saved by this app. This window can verify a version it just saved." :
            "选择用本程序保存的磁盘文件。上次保存在这个窗口中的版本可直接核对。";
    public static string SelectFile => UiLanguage.English ? "Choose file" : "选择文件";
    internal static string EditReceipt => UiLanguage.English ? "Edit receipt" : "编辑凭证";
    public static string ChooseReceipt => UiLanguage.English ? "Choose receipt" : "选择凭证";
    internal static string ReceiptGuide =>
        UiLanguage.English ?
            "Select the .apfsreceipt file you saved last time." :
            "选择自己上次另存的 .apfsreceipt 文件。";
    internal static string NoReceipt => UiLanguage.English ? "View files without a receipt" : "没有凭证也能查看文件";
    internal static string NoReceiptHint =>
        UiLanguage.English ?
            "Use Open image on the home screen to browse and copy files. Only use a receipt you saved yourself." :
            "返回首页点「打开镜像」，即可查看和复制文件。请只使用上次亲自保存的凭证。";
    internal static string KeepBoth => UiLanguage.English ? "Keep both companion files" : "请保留这两个辅助文件";
    internal static string FinishGuide =>
        UiLanguage.English ?
            "Close files and choose Disconnect and save. Keep the two companion files in the same folder. The image can still contain deleted data." :
            "编辑完请关闭文件，点「卸载并保存」。请保留同目录的两个辅助文件。磁盘文件里可能仍有删除前的内容。";
    internal static string KeepOriginal =>
        UiLanguage.English ?
            "I will keep the original and avoid storing my only copy here." :
            "我会保留原件，不在这里存放唯一副本。";
    internal static string CreateOpen => UiLanguage.English ? "Create and open" : "创建并打开";
    internal static string TotalSpace => UiLanguage.English ? "Total file space" : "总文件空间";
    internal static string SaveVersion => UiLanguage.English ? "Save a new version" : "另存新版本";
    internal static string CurrentOnly =>
        UiLanguage.English ?
            "Only current files and folders are copied. The previous version and its history stay in the original file." :
            "仅复制当前文件和文件夹。旧版和它的历史记录留在原文件中。";
    internal static string OpenVersion => UiLanguage.English ? "Open new version" : "打开新版本";
    internal static string ModeChanged =>
        UiLanguage.English ?
            "The editing mode changed. Select the image again." :
            "所选编辑方式已改变，请重新选择磁盘文件。";
    internal static string HidePaths => UiLanguage.English ? "Hide file paths" : "收起辅助文件路径";
    public static string ShowPaths => UiLanguage.English ? "Show file paths" : "查看辅助文件路径";
    internal static string SelectSpace => UiLanguage.English ? "Choose how much space you need." : "请选择需要的文件空间。";
    internal static string SpaceLeft(object? value0) =>
        UiLanguage.English ?
            $"About {value0} is available for files. " :
            $"还可放约 {value0} 的文件。";
    internal static string StorageBudget(object? value0) =>
        UiLanguage.English ?
            $"This PC needs at least {value0} free. More files and frequent edits will need more space." :
            $"电脑至少需要 {value0} 可用空间。文件越多、修改越频繁，占用越大。";
    internal static string NewBudget(string required) =>
        UiLanguage.English ?
            $"This PC needs at least {required} free. The size shown is for one file. Allow extra space for more files and edits." :
            $"电脑至少需要 {required} 可用空间。所选容量按单个文件估算，多个文件和后续编辑需要额外空间。";
    public static string SuggestSize => UiLanguage.English ? "Estimate from files…" : "按文件估算容量…";
    public static string SizeHelp =>
        UiLanguage.English ? "Choose files to check their sizes. Nothing will be copied." :
            "选择要估算的文件。只查看文件大小，不会复制。";
    internal static string PickSizes =>
        UiLanguage.English ? "Choose files to estimate space only" : "选择文件，仅估算所需空间";
    internal static string AnyFile => UiLanguage.English ? "All files|*.*" : "所有文件|*.*";
    internal static string Measuring => UiLanguage.English ? "Checking file sizes…" : "正在查看文件大小…";
    internal static string SizeReadError =>
        UiLanguage.English ? "Could not check every file size. Choose accessible files on this PC." :
            "无法获取所有文件的大小。请选择本机上可以访问的文件。";
    internal static string Suggested(int count) =>
        UiLanguage.English ?
            $"Size suggested for {(count==1?"one file":$"{count} files")}. Open the drive, then copy the files in Explorer." :
            $"已按 {count} 个文件的大小选好容量。打开磁盘后，可在资源管理器中复制文件。";
    internal static string TooMany(int max) =>
        UiLanguage.English ? $"Choose up to {max:N0} files. Each folder also counts toward this limit." :
            $"最多可选 {max:N0} 个文件。文件夹也会占用名额。";
    internal static string TooLarge(string max) =>
        UiLanguage.English ? $"These files exceed the largest fixed-size image (about {max})." :
            $"这些文件超过了固定镜像的最大可用容量（约 {max}）。";
    internal static string LargeImageHint =>
        UiLanguage.English ?
            " This size is experimental. Use copies and allow extra time for verification." :
            " 此容量为试验功能，请使用副本，并为校验预留时间。";
    internal static string FolderHint =>
        UiLanguage.English ?
            " Choose a folder without compression or encryption." :
            " 请选择未压缩、未加密的文件夹。";
}
