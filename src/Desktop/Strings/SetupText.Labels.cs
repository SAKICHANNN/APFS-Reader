namespace Apfs.Desktop;

public static partial class SetupText
{
    public static string NewWritable => UiLanguage.English ? "New writable drive" : "新建可写盘";
    public static string Experimental => UiLanguage.English ? "Experimental" : "实验功能";
    public static string WritableHint =>
        UiLanguage.English ?
            "Apps can edit regular files and folders. The final image is created only after safe disconnect and verification." :
            "应用可直接读写普通文件和文件夹。安全卸载并通过校验后，才会生成成品镜像。";
    public static string PriorImage => UiLanguage.English ? "Image saved at disconnect" : "上次卸载后保存的镜像";
    public static string PriorPath => UiLanguage.English ? "Full path of previous image" : "上一版成品的完整路径";
    public static string PickImage => UiLanguage.English ? "Choose image" : "选择成品";
    public static string PriorHint =>
        UiLanguage.English ?
            "Choose an .apfs or .img saved by this app. Load a separately saved receipt or enter the full file digest." :
            "选择本程序保存的 .apfs 或 .img，再载入独立保存的回执或填入完整文件摘要。";
    public static string LoadReceipt => UiLanguage.English ? "Load receipt" : "载入回执";
    public static string ReceiptTip =>
        UiLanguage.English ?
            "Only use an .apfsreceipt you saved in a trusted location after safely disconnecting." :
            "仅使用上次安全卸载后自行保存在可信位置的 .apfsreceipt 文件";
    public static string PriorDigest => UiLanguage.English ? "SHA-256 from last disconnect" : "上次卸载时的 SHA-256";
    public static string ImageHash => UiLanguage.English ? "Whole image SHA-256" : "完整镜像的 SHA-256";
    public static string VerifyBefore => UiLanguage.English ? "Verify before choosing where to save" : "先核对，再选择保存位置";
    public static string VerifyDescription =>
        UiLanguage.English ?
            "Verification only reads the original. You can save a separate volume afterward. Supported images can also keep the original volume ID." :
            "核对时只读取原件。通过后，可以另存为独立新卷。支持接续的镜像也能沿用原卷标识。";
    public static string Change => UiLanguage.English ? "Change" : "更换";
    public static string ChangeImage => UiLanguage.English ? "Change previous image" : "更换上次保存的镜像";
    public static string VerifiedPath => UiLanguage.English ? "Verified image path" : "已核对的成品路径";
    public static string PreserveId => UiLanguage.English ? "Resume volume and keep its ID" : "接续原卷，保留卷标识";
    public static string PriorKey => UiLanguage.English ? "Continuation key from last disconnect" : "上次卸载时的接续凭据";
    public static string SavedKey => UiLanguage.English ? "Separately saved continuation key" : "独立保存的接续凭据";
    public static string WholeDisk => UiLanguage.English ? "Disk image with partition table" : "整盘镜像，包含分区表";
    public static string WithPartition => UiLanguage.English ? "Include partition table (.img)" : "含分区表（.img）";
    public static string FinalLocation => UiLanguage.English ? "Final image location" : "成品镜像位置";
    public static string FullNewPath => UiLanguage.English ? "Full path of new APFS image" : "全新 APFS 镜像完整路径";
    public static string VolumeName => UiLanguage.English ? "Volume name" : "卷名";
    public static string NewVolumeName => UiLanguage.English ? "New volume name" : "新卷名称";
    public static string Letter => UiLanguage.English ? "Letter" : "盘符";
    public static string FreeLetter => UiLanguage.English ? "Free drive letter" : "空闲盘符";
    public static string Journal => UiLanguage.English ? "Workspace" : "工作区";
    public static string JournalPath => UiLanguage.English ? "Workspace path" : "工作区路径";
    public static string Limits =>
        UiLanguage.English ?
            "Only a separate image is created. Existing volumes and physical disks stay read-only. Images may retain deleted or replaced content. Never use .partial files." :
            "只新建独立镜像，已有卷和物理盘保持只读。镜像可能保留已删除或被替换的旧内容。请勿使用 .partial 临时文件。";
    public static string InputHint => UiLanguage.English ? "Input hint" : "输入提示";
    public static string CreateMount => UiLanguage.English ? "Create and mount" : "新建并挂载";
    public static string DeviceWorkspace => UiLanguage.English ? "Device workspace" : "设备工作区";
    public static string KeepElsewhere =>
        UiLanguage.English ?
            "The source is read-only. Save the index and changes file on another fixed NTFS drive." :
            "原盘只读。把索引和改动文件放到另一块固定 NTFS 盘上。";
    public static string ReadVolumes => UiLanguage.English ? "Read volumes" : "读取卷列表";
    public static string CurrentVolume => UiLanguage.English ? "Current volume" : "当前卷";
    public static string ChooseCurrent => UiLanguage.English ? "Choose current APFS volume" : "选择当前 APFS 卷";
    public static string Operation => UiLanguage.English ? "Action" : "操作";
    public static string PickMode => UiLanguage.English ? "Choose editing mode" : "选择编辑方式";
    public static string NewEdits => UiLanguage.English ? "New changes file" : "新建改动文件";
    public static string DeviceAction => UiLanguage.English ? "Device workspace action" : "设备工作区操作";
    public static string IndexAction => UiLanguage.English ? "Index partition" : "建立分区索引";
    public static string NewWorkspace => UiLanguage.English ? "New workspace" : "新建工作区";
    public static string CheckRecover => UiLanguage.English ? "Check and recover" : "检查与恢复";
    public static string ReplaceDigests =>
        UiLanguage.English ?
            "Use the last device receipt instead of two digests" :
            "用上次卸载的设备回执代替两项摘要";
    public static string UseReceipt =>
        UiLanguage.English ?
            "Use device receipt instead of two digests" :
            "使用设备凭证，无需填写两项校验码";
    public static string IndexFile => UiLanguage.English ? "Partition index file" : "分区索引文件";
    public static string SavedIndexHash => UiLanguage.English ? "Separately saved index SHA-256" : "独立保存的索引 SHA-256";
    public static string WorkspaceFile => UiLanguage.English ? "Workspace file" : "工作区文件";
    public static string LastWorkspaceHash =>
        UiLanguage.English ?
            "Workspace SHA-256 at last disconnect" :
            "上次卸载时的工作区 SHA-256";
    public static string PreviousReceipt => UiLanguage.English ? "Last saved device receipt" : "上次保存的设备凭证";
    public static string Paste => UiLanguage.English ? "Paste instead" : "改用粘贴";
    public static string PasteFull =>
        UiLanguage.English ?
            "Paste the full device receipt saved separately at the last safe disconnect" :
            "粘贴上次安全卸载后独立保存的整条设备回执";
    public static string NewRecoveryPath => UiLanguage.English ? "New recovery copy path" : "恢复副本的新路径";
    public static string SaveTo => UiLanguage.English ? "Save to" : "另存到";
    public static string ConfirmScope =>
        UiLanguage.English ?
            "Confirm read-only source access and the effects of this action" :
            "确认了解原盘只读与所选操作的影响";
    public static string FullDigest => UiLanguage.English ? "Full digest for this check" : "本次核对的完整摘要";
    public static string ApfsImage => UiLanguage.English ? "APFS image" : "APFS 镜像";
    public static string ApfsName => UiLanguage.English ? "New APFS volume name" : "新 APFS 卷名";
    public static string NewCapacity => UiLanguage.English ? "New image size" : "新镜像容量";
    public static string SaveAs => UiLanguage.English ? "Save to" : "保存到";
    public static string NewPath => UiLanguage.English ? "New image path" : "新建镜像的完整路径";
    public static string ImageName => UiLanguage.English ? "New image filename" : "新建镜像的文件名";
    public static string CheckLastDigest =>
        UiLanguage.English ?
            "Check workspace digest from last disconnect" :
            "核对上次卸载的工作区摘要";
    public static string FullWorkspaceHash => UiLanguage.English ? "Full workspace SHA-256" : "工作区完整 SHA-256";
    public static string CreatedPath => UiLanguage.English ? "Saved image path" : "已创建镜像的完整路径";
    public static string WholeImageDigest => UiLanguage.English ? "Whole image SHA-256" : "整份镜像的 SHA-256";
    public static string NewImageHash => UiLanguage.English ? "New image SHA-256" : "新镜像 SHA-256";
    public static string WriteProgress => UiLanguage.English ? "Write and verification progress" : "写入与校验进度";
}
