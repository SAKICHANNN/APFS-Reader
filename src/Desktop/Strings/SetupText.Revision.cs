namespace Apfs.Desktop;

public static partial class SetupText
{
    public static string PrivateCopy=>UiLanguage.English?
        "Keep the original volume and its history":"保留原卷和历史版本";
    internal static string PrivateIntro=>UiLanguage.English?
        "Save your edits in a new copy. The original image and changes file stay untouched.":
        "将改动保存到新副本，原镜像和工作区保持不变。";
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
