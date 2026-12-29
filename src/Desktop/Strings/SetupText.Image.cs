namespace Apfs.Desktop;

public static partial class SetupText
{
    public static string PathHint =>
        UiLanguage.English ?
            "Choose a location or paste the full path of a new .apfs file" :
            "选择位置或粘贴新的 .apfs 文件完整路径";
    internal static string NewImage => UiLanguage.English ? "New APFS image" : "新建 APFS 镜像";
    internal static string ExportImage => UiLanguage.English ? "Save as APFS image" : "另存为 APFS 镜像";
    internal static string CreateDescription =>
        UiLanguage.English ?
            "Create a blank volume on this PC, then mount it from Drives." :
            "在电脑上创建空白卷，然后从盘符管理挂载。";
    internal static string ExportDescription =>
        UiLanguage.English ?
            "Combine the original image and committed edits in one independent file." :
            "将原镜像和已提交的改动合成一份独立文件。";
    internal static string BlankDetails =>
        UiLanguage.English ?
            "One unencrypted, case-sensitive volume. Choose a new file on a fixed local NTFS drive. No disk will be formatted or existing file overwritten." :
            "单个未加密卷，区分大小写。仅在本机固定 NTFS 盘上新建文件。不会格式化磁盘或覆盖已有文件。";
    internal static string ExportDetails =>
        UiLanguage.English ?
            "Only standard volumes created by this app are supported. Disconnect first and keep the original image and changes file. The new volume gets new IDs, file numbers and root timestamps. Names or attributes that cannot be preserved will stop the export." :
            "仅支持本程序创建的标准新卷。先卸载工作区，保留原镜像和改动文件。新卷会重建标识、文件编号及根目录时间。无法保留的名称或属性会阻止另存。";
    public static string CreateImage => UiLanguage.English ? "Create image" : "创建镜像";
    internal static string CheckExport => UiLanguage.English ? "Verify and save" : "核对并另存";
    internal static string OriginalImage => UiLanguage.English ? "Original image     " : "原镜像     ";
    internal static string Workspace => UiLanguage.English ? "Workspace     " : "工作区     ";
    internal static string FitSize => UiLanguage.English ? "Smallest size that fits" : "自动选择最小容量";
    internal static string FitHint(bool sparse)
    {
        string fit=UiLanguage.English ?
            "The app picks the smallest size for your files and folders, up to 64 GiB. " :
            "按文件和目录自动选择能装下的最小规格，最大 64 GiB。";
        if(sparse)return fit+Smaller(null);
        return fit+(UiLanguage.English ?
            "The full size is written. Leave at least 128 MiB extra. Choose a larger size for future edits." :
            "将完整写入所选容量，另需至少 128 MiB 可用空间。想多留空间时可手选更大容量。");
    }
    internal static string SameSize => UiLanguage.English ? "Match original" : "与原镜像相同";
    internal static string BoundDigest =>
        UiLanguage.English ?
            "Using the workspace digest recorded at disconnect" :
            "已绑定本次卸载的工作区摘要";
    internal static string VerifyDigest => UiLanguage.English ? "Check saved workspace digest" : "核对上次保存的工作区摘要";
    internal static string ChangeStops =>
        UiLanguage.English ?
            "Export will stop if the workspace has changed since disconnect." :
            "若工作区与本次卸载时不同，程序会停止另存。";
    internal static string WorkspaceHashHint =>
        UiLanguage.English ?
            "Enter the workspace SHA-256. A multi-checkpoint base requires it. Leaving it blank for a single checkpoint prevents detection of an older log." :
            "请用工作区 SHA-256，勿填成品镜像摘要。底本已提交多个检查点时必填。单检查点底本可留空，无法识别旧日志。";
    internal static string DisconnectTitle(object? value0) =>
        UiLanguage.English ?
            $"Disconnect {value0}: and save a copy" :
            $"卸载 {value0}: 并另存";
    internal static string CloseFirst =>
        UiLanguage.English ?
            "Save and close files on this drive first." :
            "请先保存并关闭正在使用该盘符的文件。";
    internal static string LocalDetach => UiLanguage.English ?
        "We check space before disconnecting. If the files change, try again. Keep the starter and workspace together to edit later. " +
        "The new copy has its own identity. Canceling after disconnect leaves your edits on this PC." :
        "断开前会检查目标空间。文件有变化时请重试。请一起保留起始镜像和改动文件，方便下次编辑。" +
        "导出的副本有独立标识。即使在断开后取消另存，改动仍保留在电脑上。";
    internal static string DetachDetails =>
        UiLanguage.English ?
            "Only standard volumes created by this app are supported. The destination is checked before disconnect and workspace verification. Canceling can still leave the drive disconnected. The original and workspace stay intact. The copy gets new IDs, file numbers and root timestamps." :
            "只支持本程序创建的标准新卷。先检查目标，再卸载并核对工作区摘要。即使取消另存，盘符也可能已卸载。原镜像和工作区会保留，新卷将重建标识、文件编号和根目录时间。";
    internal static string DetachSave => UiLanguage.English ? "Disconnect and save" : "卸载并另存";
    public static string SaveSpace => UiLanguage.English ? "Use less space on this PC" : "节省电脑空间";
    internal static string Smaller(string? size) =>
        UiLanguage.English ?
            "Choose a folder without compression or encryption. Leave room for files, the directory and at least 128 MiB extra. " +
            (size==null?"A copy can take the full image size.":$"A copy can take the full {size}.") :
            "请选择未启用压缩或加密的文件夹。除文件和目录外，至少再留 128 MiB。" +
            (size==null?"复制时可能占用整个镜像的容量。":$"复制时可能占满 {size}。");
    internal static string SavedSpace =>
        UiLanguage.English ?
            "Unused space stays free here. A copy may use the full image size." :
            "已节省本机空间。复制时可能占用整个镜像的容量。";
    internal static string FullWrite(object? value0) =>
        UiLanguage.English ?
            $"The full {value0} will be written. Keep at least 128 MiB extra free." :
            $"完整写入 {value0}，目标盘还需留出至少 128 MiB。";
    internal static string Larger =>
        UiLanguage.English ?
            "You can choose a larger size. The entire selected capacity will be written, with at least 128 MiB extra free space required." :
            "空间不足时可选择更大容量。新文件会写满所选容量，另需至少 128 MiB 可用空间。";
    internal static string NameHint =>
        UiLanguage.English ?
            "Use up to 255 UTF-8 bytes. Remove control characters, slashes, colons and surrounding spaces." :
            "请检查卷名。去掉控制字符、路径分隔符、冒号和首尾空白，UTF-8 编码不超过 255 字节。";
    internal static string HashLength =>
        UiLanguage.English ?
            "Workspace SHA-256 must contain 64 hexadecimal characters." :
            "工作区 SHA-256 应为 64 位十六进制字符。";
    internal static string BlankName => UiLanguage.English ? "Blank volume.apfs" : "空白卷.apfs";
    internal static string ExportSuffix => UiLanguage.English ? " · New version.apfs" : " · 新版.apfs";
    internal static string ChooseNew =>
        UiLanguage.English ?
            "Choose a new file location. Existing files will be kept." :
            "选择新文件的位置，已有文件不会被覆盖";
    internal static string NewFile => UiLanguage.English ? "Choose a new .apfs filename." : "请选择新的 .apfs 文件名。";
    internal static string ExportFile =>
        UiLanguage.English ?
            "Choose a new filename for the exported image." :
            "请为另存的镜像选择新的文件名。";
    internal static string Preparing => UiLanguage.English ? "Preparing to verify…" : "准备核验…";
    internal static string CheckingTarget(object? value0) =>
        UiLanguage.English ?
            $"Checking the location, verifying and disconnecting {value0}: …" :
            $"检查目标位置，核实并卸载 {value0}: …";
    internal static string SaveDetached =>
        UiLanguage.English ?
            "Save disconnected workspace as an image" :
            "另存已卸载的工作区";
    internal static string Detached(object? value0) =>
        UiLanguage.English ?
            $"{value0}: disconnected. Keep the original image and workspace to save a copy later." :
            $"{value0}: 已卸载。可以保留原镜像和工作区，稍后再另存。";
    internal static string BoundAfter =>
        UiLanguage.English ?
            "Using the digest from disconnect. The original and workspace stay intact. The new volume gets new IDs, file numbers and root timestamps." :
            "已绑定卸载时的摘要。原镜像和工作区会保留，新卷将重建标识、文件编号和根目录时间。";
    internal static string Created => UiLanguage.English ? "Image created" : "镜像已创建";
    internal static string Exported => UiLanguage.English ? "Image saved" : "镜像已另存";
    internal static string ReadBack =>
        UiLanguage.English ?
            "The entire file was read back. Directory, content and allocation checks passed." :
            "整份文件已回读，目录、内容和空间分配核对通过。";
    internal static string Summary(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"Files {value0:N0}  ·  Folders {value1:N0}  ·  Free space {value2}." :
            $"{value0:N0} 个文件，{value1:N0} 个文件夹，可用空间 {value2}。";
    internal static string ChooseToEdit =>
        UiLanguage.English ?
            "Select this image, then create a workspace to mount and edit it." :
            "选择此镜像后，可新建本地工作区并挂载编辑。";
    internal static string CommitSaved(object? value0) =>
        UiLanguage.English ?
            $"Commit {value0:N0} saved. You can mount the new image. The original and workspace have been kept." :
            $"已保存第 {value0:N0} 次提交。可直接挂载新镜像，原镜像和工作区均已保留。";
    internal static string UseImage => UiLanguage.English ? "Use this image" : "选择此镜像";
    internal static string Closed => UiLanguage.English ? "Drive disconnected. " : "盘符已卸载。";
    internal static string ExportCanceled =>
        UiLanguage.English ?
            "Canceled. No image was published. Never use a .partial file as a copy." :
            "已取消。未发布新镜像，已写入的 .partial 临时文件不能用作副本。";
    internal static string ExportFailed =>
        UiLanguage.English ?
            "Drive disconnected. Save incomplete. Keep the original and workspace. " :
            "盘符已卸载，另存未完成。请保留原镜像和工作区。";
    public static string Cancel => UiLanguage.English ? "Cancel" : "取消";
    internal static string Preserving => UiLanguage.English ? "Stopping and keeping originals…" : "正在停止，保留原件…";
}
