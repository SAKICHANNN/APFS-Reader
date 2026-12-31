namespace Apfs.Desktop;

public static partial class SetupText
{
    internal static string SaveDiskImage=>UiLanguage.English?"Save disk image":"另存整盘镜像";
    internal static string DiskCopyIntro=>UiLanguage.English?
        "Save the whole disk image with your edits in a new .img file. Both originals stay unchanged.":
        "将整盘镜像和改动另存为新的 .img 文件。原镜像和工作区保持不变。";
    internal static string DiskCopyPath=>UiLanguage.English?
        "Choose a new .img file or paste its full path":"选择新的 .img 文件或粘贴完整路径";
    public static string PrivateCopy=>UiLanguage.English?
        "Keep the original volume and its history":"保留原卷和历史版本";
    internal static string PrivateIntro=>UiLanguage.English?
        "Save your edits in a new copy. The original image and changes file stay untouched.":
        "将改动保存到新副本，原镜像和工作区保持不变。";
    internal static string PrivateFolder=>UiLanguage.English?
        "Choose a new name in a local NTFS folder. For large images, leave compression and encryption off.":
        "请选择本机 NTFS 文件夹中的新文件名。保存大镜像时，请勿启用文件夹压缩或加密。";
    internal static string ReviewEdits=>UiLanguage.English?"Preview recovery":"预览恢复内容";
    internal static string ReviewAgain=>UiLanguage.English?"Check again":"重新检查";
    internal static string RecoveryHint=>UiLanguage.English?
        "If the app closed before you could save a check, preview the edits. They may be out of date.":
        "如果程序中断时没能保存核对记录，可以先预览能恢复的内容。工作区可能缺少最近的改动。";
    internal static string ReviewSummary(int files,int folders,long version)=>UiLanguage.English?
        $"{files:N0} files and {folders:N0} folders  ·  Version {version:N0}":
        $"{files:N0} 个文件，{folders:N0} 个文件夹  ·  版本 {version:N0}";
    internal static string ReviewSpace(string size,string free)=>UiLanguage.English?
        $"Image size {size}. Allow {free} of free space here. Both originals stay unchanged.":
        $"镜像大小 {size}，本机需预留 {free} 可用空间。原镜像和工作区保持不变。";
    internal static string ReviewingEdits=>UiLanguage.English?
        "Checking what can be recovered…":"正在检查可以恢复的内容…";
    internal static string CannotReview=>UiLanguage.English?
        "Couldn’t verify these edits. Keep the original image and changes file. Check that they belong together and are closed.":
        "未能核对改动。请保留原镜像和工作区，检查两个文件是否配套且都已关闭。";
    internal static string ReviewChanged=>UiLanguage.English?
        "The files no longer match the preview. Keep both originals and check again.":
        "文件与预览内容不一致。请保留两份原件，重新检查。";
    internal static string PrivateSize=>UiLanguage.English?
        "4 MiB to 64 GiB. Recovery allows 256 MiB of edits, 512 MiB from 1 GiB, 1 GiB from 4 GiB and 4 GiB from 16 GiB. Above 512 MiB, use an uncompressed, unencrypted NTFS folder.":
        "支持部分 4 MiB 至 64 GiB 的镜像。可恢复 256 MiB 改动。容量达到 1 GiB、4 GiB 和 16 GiB 时，上限分别为 512 MiB、1 GiB 和 4 GiB。超过 512 MiB 的镜像请保存到未压缩、未加密的 NTFS 文件夹。";
    internal static string PrivateWarning=>UiLanguage.English?
        "This copy keeps the same volume ID and may contain deleted files. Keep it private.":
        "副本沿用原卷标识，可能包含已删除的文件。请妥善保管，避免分享。";
    internal static string PrivateProof=>UiLanguage.English?
        "Choose the check saved at disconnect, or paste the workspace SHA-256.":
        "请选择断开时保存的核对记录，也可粘贴工作区的 SHA-256。";
    internal static string PrivatePaste=>UiLanguage.English?
        "Enter the workspace check manually":"手动输入工作区校验值";
    internal static string PrivateBound=>UiLanguage.English?"Saved check loaded":"已载入上次的核对记录";
    internal static string PrivateAction=>UiLanguage.English?"Save copy":"保存副本";
    internal static string PrivateSaved=>UiLanguage.English?"Copy verified":"副本已核验";
    internal static string PrivateUnsupported=>UiLanguage.English?
        "This image or one of the edits is not supported here. Keep both originals. No copy was published.":
        "暂不支持这种镜像或其中一项改动。未生成正式副本，请保留原镜像和工作区。";
    internal static string PrivateMismatch=>UiLanguage.English?
        "The image, changes or saved check did not match. Keep the originals and select the matching set.":
        "原镜像、工作区或核对记录未通过核验。请保留原件，选择配套的文件。";
}
