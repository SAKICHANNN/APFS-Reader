namespace Apfs.Desktop;

public static partial class SetupText
{
    internal static string SeparateRequired =>
        UiLanguage.English ?
            "This size or version requires a separate new volume." :
            "此容量或版本只能另存为独立新卷。";
    internal static string KeepHistory =>
        UiLanguage.English ?
            "Keep file IDs and recent checkpoints. Both images share a volume ID. Never mount both at once." :
            "保留文件编号和近期检查点。新旧镜像共享卷标识，请勿同时挂载。";
    internal static string NewByDefault =>
        UiLanguage.English ?
            "The default is a separate volume with only the latest regular files and folders." :
            "默认创建独立新卷，只带入最新版本的普通文件和文件夹。";
    internal static string FromReceipt =>
        UiLanguage.English ?
            "The key came from the selected receipt. Image history will be checked before mounting." :
            "已填入所选回执中的凭据。挂载前还会核对镜像中的历史记录。";
    internal static string FromWindow =>
        UiLanguage.English ?
            "The key came from the last disconnect in this window." :
            "已填入本窗口卸载这一版时保存的凭据。";
    internal static string KeyMatch =>
        UiLanguage.English ?
            "The key and digest match. Image history will be checked before mounting." :
            "凭据和摘要相符。挂载前还会核对镜像中的历史记录。";
    internal static string PasteKey =>
        UiLanguage.English ?
            "Paste the 208 characters from the previous receipt. Without a key, clear this option to create a separate volume." :
            "粘贴上次卸载回执中的 208 个字符。没有凭据时可取消勾选，另存为独立新卷。";
    internal static string Original => UiLanguage.English ? "Original" : "原件";
    public static string Base => UiLanguage.English ? "Base" : "底本";
    internal static string KeepWorkspace =>
        UiLanguage.English ?
            "Keep the original and this workspace" :
            "请保留原件和这次的工作区";
    public static string KeepAfter => UiLanguage.English ? "Keep both files after disconnecting" : "卸载后仍保留以下两个文件";
    internal static string ConsentHistory =>
        UiLanguage.English ?
            "I will keep the original, disconnect safely and never mount both versions at once." :
            "我会保留原件、安全卸载，并避免同时挂载新旧镜像。";
    public static string ConsentExperiment =>
        UiLanguage.English ?
            "I understand the experimental limits and will keep the original and disconnect safely." :
            "我了解实验限制，会保留原件并安全卸载。";
    internal static string SourcePath => UiLanguage.English ? "Source image path" : "来源镜像路径";
    public static string BasePath => UiLanguage.English ? "Base image path" : "底本路径";
    internal static string ContinueVolume => UiLanguage.English ? "Continue volume" : "接续原卷";
    internal static string NextLocation => UiLanguage.English ? "Choose new version location" : "选择新版本位置";
    internal static string ContinueMount => UiLanguage.English ? "Continue and mount" : "接续并挂载";
    internal static string MountVersion => UiLanguage.English ? "Mount new version" : "挂载新版本";
    internal static string SourceReadOnly =>
        UiLanguage.English ?
            "The original stays read-only. Disconnect safely to save edits to a separate APFS image." :
            "原件保持只读。安全卸载后，改动将保存到另一份 APFS 镜像。";
    internal static string ReusedSettings =>
        UiLanguage.English ?
            "The volume keeps its name and size. Disconnect safely to finish an independent image." :
            "卷名和容量沿用上一版。新盘安全卸载后生成独立镜像。";
    internal static string UnsupportedHistory =>
        UiLanguage.English ?
            "This version cannot retain its history." :
            "该版本不支持接续。";
    internal static string ProvideKey =>
        UiLanguage.English ?
            "Enter the continuation key saved when you last disconnected." :
            "请提供上次卸载时另存的接续凭据。";
    internal static string WrongKey =>
        UiLanguage.English ?
            "The continuation key does not match the verified image." :
            "接续凭据与已核对的镜像不匹配。";
    internal static string ResumeLocal => UiLanguage.English ? "Resume local drive" : "继续编辑本机盘";
    internal static string ResumeImage => UiLanguage.English ? "Resume an APFS image" : "继续编辑 APFS 镜像";
    public static string Continue => UiLanguage.English ? "Resume" : "继续编辑";
    internal static string ResumeHint =>
        UiLanguage.English ?
            "The original stays read-only. Edits go to a separate file." :
            "原镜像保持只读。修改将保存到另一个文件。";
    internal static string CheckFile => UiLanguage.English ? "Verify file" : "核对文件";
    internal static string CheckImage => UiLanguage.English ? "Verify image" : "核对镜像";
    internal static string VerifyFirst =>
        UiLanguage.English ?
            "Verify the original, then choose where to save the new version. The original will stay unchanged." :
            "先核对原文件，再选择新版本的保存位置。原文件不会改变。";
    internal static string LoadedCheckpoint(object? value0) =>
        UiLanguage.English ?
            $"Receipt loaded for checkpoint {value0}. Confirm you trust its source before checking the image." :
            $"已载入检查点 {value0} 的回执。请确认回执来源可信，再核对镜像。";
    internal static string StoredDigest =>
        UiLanguage.English ?
            "This window supplied the digest recorded at disconnect." :
            "已填入本窗口卸载该镜像时记录的摘要。";
    internal static string DigestHint =>
        UiLanguage.English ?
            "Paste the 64 hex characters saved at disconnect. Never substitute a digest just calculated from the file you are checking." :
            "粘贴上次卸载时另存的 64 位十六进制摘要。请勿用刚从待核对文件计算出的值。";
    internal static string VerifyLoaded =>
        UiLanguage.English ?
            "Receipt loaded. Choose Verify file to compare the image with the saved version." :
            "已载入凭证。点「核对文件」检查内容是否与上次保存时一致。";
    internal static string SavedHere =>
        UiLanguage.English ?
            "This window has the last receipt and can verify the file." :
            "这个窗口保留了上次的记录，可以直接核对。";
    internal static string ChooseLast =>
        UiLanguage.English ?
            "Choose the .apfsreceipt you saved separately. It helps confirm that the image is unchanged." :
            "选择上次另存的 .apfsreceipt 文件。它能帮助确认磁盘文件没有改变。";
    internal static string DigestLength =>
        UiLanguage.English ?
            "Enter the full SHA-256 digest, using 64 hexadecimal characters." :
            "请输入完整的 SHA-256，共 64 位十六进制字符。";
    internal static string OpenPrevious => UiLanguage.English ? "Choose the last saved drive file" : "选择上次保存的磁盘文件";
    internal static string OpenFinal => UiLanguage.English ? "Choose the image saved at disconnect" : "选择安全卸载后生成的镜像";
    internal static string FinishedFilter =>
        UiLanguage.English ?
            "Finished APFS images|*.apfs;*.img" :
            "APFS 成品镜像|*.apfs;*.img";
    internal static string PickEditReceipt =>
        UiLanguage.English ?
            "Choose the edit receipt you saved last time" :
            "选择上次自己保存的编辑凭证";
    internal static string PickTrusted =>
        UiLanguage.English ?
            "Choose a trusted image receipt you saved separately" :
            "选择先前独立保存且来源可信的镜像回执";
    internal static string ReceiptFilter =>
        UiLanguage.English ?
            "APFS image receipts|*.apfsreceipt" :
            "APFS 镜像回执|*.apfsreceipt";
    internal static string ReloadReceipt =>
        UiLanguage.English ?
            "The selection changed. Load the receipt again." :
            "选择已变化，请重新载入回执。";
    internal static string ReadingEdit => UiLanguage.English ? "Reading edit receipt…" : "正在读取编辑凭证…";
    internal static string ReadingReceipt => UiLanguage.English ? "Reading receipt…" : "正在读取回执…";
    internal static string SelectionChanged =>
        UiLanguage.English ?
            "The image or digest changed. Load the receipt again." :
            "所选镜像或摘要已变化，请重新载入回执。";
    internal static string WrongType =>
        UiLanguage.English ?
            "The receipt is for a different image type. Choose the matching version." :
            "凭证对应的磁盘文件类型不同。请重新选择对应版本的凭证。";
    internal static string ReceiptMismatch =>
        UiLanguage.English ?
            "The receipt differs from the record in this window. Check the selected version." :
            "回执与本窗口的卸载记录不符。请核对所选版本。";
    internal static string ImageChanged =>
        UiLanguage.English ?
            "The image selection changed. Load the receipt again." :
            "镜像选择已变化，请重新载入回执。";
    internal static string ReselectReceipt => UiLanguage.English ? "Choose the edit receipt again." : "请重新选择编辑凭证。";
    internal static string ReadingImage =>
        UiLanguage.English ?
            "Reading the full image and checking the latest version and file contents…" :
            "正在读取整个镜像，核对最新版本和文件内容…";
    internal static string FinalChanged =>
        UiLanguage.English ?
            "The selected file changed. Verify it again." :
            "所选成品已变化，请重新核对。";
    internal static string IdentityMismatch =>
        UiLanguage.English ?
            "The image ID, capacity or checkpoint differs from the receipt. Choose the matching image and receipt." :
            "镜像标识、容量或检查点与回执不符。请重新选择镜像和回执。";
    internal static string Verified => UiLanguage.English ? "Verified" : "已核对";
    internal static string VerifiedCheckpoint(object? value0) =>
        UiLanguage.English ?
            $"Verified checkpoint {value0:N0}" :
            $"已核对第 {value0:N0} 个检查点";
    internal static string FileCount(object? value0) =>
        UiLanguage.English ?
            $"   ·   Files {value0:N0}    ·   " :
            $"   ·   {value0:N0} 个文件，";
    internal static string FolderCount(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Folders {value0:N0}   ·   {value1}" :
            $"{value0:N0} 个文件夹   ·   {value1}";
    internal static string NewVersionPath => UiLanguage.English ? "New version location" : "新版本的保存位置";
    internal static string NewDiskName =>
        UiLanguage.English ?
            "Choose a new .img filename. The previous version will remain unchanged." :
            "请选择一个新的 .img 文件名。上一版保持不变。";
    internal static string NewImageName =>
        UiLanguage.English ?
            "Choose a new .apfs filename. The previous version will remain unchanged." :
            "请选择一个新的 .apfs 文件名。上一版保持不变。";
}
