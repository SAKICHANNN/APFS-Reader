namespace Apfs.Desktop;

public static partial class SetupText
{
    internal static string VolumeHeading(object? value0,object? value1,object? value2,object? value3) =>
        UiLanguage.English ?
            $"{value0:HH:mm:ss}  ·  {value1}  ·  {value2}  ·  Checkpoint {value3}" :
            $"{value0:HH:mm:ss}  ·  {value1}  ·  {value2}  ·  检查点 {value3}";
    internal static string VolumeVersion(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0}  ·  Version {value1}" :
            $"{value0}  ·  版本 {value1}";
    internal static string PartitionId(object? value0) =>
        UiLanguage.English ?
            $"Partition  {value0:D}" :
            $"分区  {value0:D}";
    internal static string IncorrectList =>
        UiLanguage.English ?
            "The volume list differs from the partition or has duplicate IDs. Find disks again." :
            "收到的卷列表与分区不符或有重复标识。请重新检测。";
    internal static string PartitionIndex => UiLanguage.English ? "Partition index" : "分区索引";
    internal static string RecoveryCopy => UiLanguage.English ? "Recovery copy" : "恢复副本";
    internal static string LocalChanges => UiLanguage.English ? "Local changes" : "本地改动";
    internal static string NewFilename =>
        UiLanguage.English ?
            "Choose a new filename. Existing files will be kept." :
            "选择新文件名，已有文件不会被覆盖";
    internal static string SelectIndex => UiLanguage.English ? "Choose a verified partition index" : "选择已核对的分区索引";
    internal static string SelectWorkspace => UiLanguage.English ? "Choose an existing workspace" : "选择已有工作区";
    internal static string IndexFilter => UiLanguage.English ? "Partition index|*" : "分区索引|*";
    internal static string WorkspaceFilter => UiLanguage.English ? "Local workspace|*" : "本地工作区|*";
    internal static string NeedsLetter =>
        UiLanguage.English ?
            "Return to Drives, select a free letter and check WinFsp." :
            "请返回盘符管理，选择空闲盘符并检查 WinFsp。";
    internal static string ReselectDeviceReceipt => UiLanguage.English ?
        "Your selection changed. Choose the device receipt again." :
        "选择已变化，请重新选择设备凭证。";
    internal static string WrongReceipt =>
        UiLanguage.English ?
            "This receipt does not match the selected disk or its current version. Check the disk and choose the latest receipt you saved for it." :
            "设备凭证与所选磁盘或当前版本不符。请核对磁盘，选择上次卸载时为它保存的凭证。";
    internal static string NewIndexPath => UiLanguage.English ? "Save new index to" : "新索引的保存位置";
    internal static string VerifiedIndex => UiLanguage.English ? "Verified partition index" : "已核对的分区索引";
    public static string ChooseIndex => UiLanguage.English ? "Choose index" : "选择索引";
    internal static string NewWorkspacePath => UiLanguage.English ? "Save new workspace to" : "新工作区的保存位置";
    internal static string ExistingWorkspace => UiLanguage.English ? "Existing workspace" : "已有工作区";
    internal static string Selected => UiLanguage.English ? "Selected  ·  " : "已选择  ·  ";
    internal static string RecoveryPath =>
        UiLanguage.English ?
            "New recovery copy path (optional for preview)" :
            "恢复副本的新路径（仅检查可留空）";
    internal static string VolumeCheckpoint(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Volume  {value0:D}   ·   Checkpoint {value1}" :
            $"卷  {value0:D}   ·   检查点 {value1}";
    internal static string LoadVolumesHint =>
        UiLanguage.English ?
            "Choose Read volumes. Confirm read-only access if Windows asks." :
            "点击「读取卷列表」，在 Windows 提示时确认只读访问。";
    internal static string ManyVolumes =>
        UiLanguage.English ?
            "This partition has several current volumes. Choose one to continue." :
            "分区中有多个当前卷，请明确选择一个。";
    internal static string TwoPasses(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"Reading the {value0} partition twice will read {value1} in total. The index needs about {value2}." :
            $"分区大小 {value0}，将完整读取两遍，共读 {value1}。索引约占 {value2}。";
    internal static string LargeWarning =>
        UiLanguage.English ?
            " Large disks can take hours or longer. If the disk is unreliable, rescue important files first. An index checks the source. It cannot replace a backup." :
            "大容量盘可能需要数小时或更久。若硬盘有异常，请先抢救重要文件。索引用于复核源数据，不能代替备份。";
    internal static string EditsLocal =>
        UiLanguage.English ?
            "Only the local workspace records changes. Keep the original disk unchanged. Do not let other apps write to the source partition." :
            "只在本地工作区记录增删改。使用未改变的原盘，编辑期间请勿通过其他程序写入原分区。";
    internal static string ReceiptPrompt =>
        UiLanguage.English ?
            "Choose the original index and workspace. Select your latest saved device receipt or paste the receipt text." :
            "选择原索引和工作区，再选择上次保存的设备凭证或粘贴回执。请使用自己保管的最新凭证。";
    internal static string SeparateDigests =>
        UiLanguage.English ?
            "Use the digests saved after indexing and at the last disconnect. If the workspace digest is missing, try Check and recover." :
            "请使用建索引和上次卸载时分别保存的摘要。缺少工作区摘要时，可以先选「检查与恢复」。";
    internal static string RecoveryLimits =>
        UiLanguage.English ?
            "Preview reads the entire workspace. Only complete commits are saved. Recent edits may be missing. Keep the original and index. A digest cannot rule out an older log." :
            "预览会完整复读原工作区。另存仅保留完整提交，最后的编辑可能缺失。保留原件和索引，摘要无法证明日志未回退。";
    internal static string IndexConsent =>
        UiLanguage.English ?
            "My disk is ready for a long read. I will keep it unchanged during indexing." :
            "我已确认硬盘适合长时间读取，建索引期间不会修改原盘。";
    internal static string RecoveryConsent =>
        UiLanguage.English ?
            "I checked the preview and accept that the new workspace may omit recent edits." :
            "我已核对预览，接受可能缺少最近的编辑，另存到新的工作区。";
    internal static string LocalConsent =>
        UiLanguage.English ?
            "I will keep the disk, index and workspace and save the receipt or both digests separately after disconnecting." :
            "保留原盘、索引和工作区。我会在卸载后另行保存回执或两项摘要。";
    internal static string BuildIndex => UiLanguage.English ? "Verify and index" : "核对并建立索引";
    internal static string SaveRecovered => UiLanguage.English ? "Save recovery copy" : "另存恢复副本";
    internal static string PreviewOnly => UiLanguage.English ? "Read-only preview" : "只读预览";
    internal static string SelectExisting => UiLanguage.English ? "Mount workspace" : "挂载工作区";
    internal static string MountAt(object? value0) => UiLanguage.English ? $"Mount as {value0}:" : $"挂载到 {value0}:";
    internal static string SaveDigest =>
        UiLanguage.English ?
            "Save this digest separately. The drive manager will keep this receipt after you close this dialog." :
            "请将本次摘要另行保存。关闭本窗口后，仍可在盘符管理中查看本次回执。";
    internal static string VolumeScope =>
        UiLanguage.English ?
            "Reading the volume list does not create an index or mount a drive." :
            "读取卷列表只检查卷信息，不会自动创建索引或挂载。";
    internal static string ConfirmVersion =>
        UiLanguage.English ?
            "Check the volume name and version, then select the files." :
            "请确认卷名和版本，再选择文件。";
    internal static string MatchesVolume =>
        UiLanguage.English ?
            "The receipt matches this version. The index and workspace will be checked before mounting. Confirm your choice." :
            "回执与所选卷版本一致。挂载前还会核对索引和工作区。请确认选择。";
    internal static string ConfirmAction =>
        UiLanguage.English ?
            "Review the action and files, then select the confirmation box." :
            "请核对所选操作和文件，并勾选确认。";
    internal static string PreviewScope =>
        UiLanguage.English ?
            "Preview checks the existing file without making a copy." :
            "预览只核对现有文件，不创建副本。";
    internal static string MountedEdits =>
        UiLanguage.English ?
            "The source stays read-only. After mounting, edits are appended to the selected local workspace." :
            "原盘只读。挂载后对文件的修改将追加到所选本地工作区。";
    internal static string AccessRequest =>
        UiLanguage.English ?
            "Windows will ask for read access. Existing files will be kept." :
            "将请求 Windows 确认只读访问。已有文件不会被覆盖。";
    internal static string PickVolume => UiLanguage.English ? "Choose a current volume first." : "请先选择一个当前卷。";
    internal static string NewIndexRequired =>
        UiLanguage.English ?
            "Choose a new .apfsidx location." :
            "请选择新的 .apfsidx 文件位置。";
    internal static string ExistingIndexRequired =>
        UiLanguage.English ?
            "Choose the saved .apfsidx file." :
            "请选择保存的 .apfsidx 文件。";
    internal static string IndexHashRequired =>
        UiLanguage.English ?
            "Enter the full SHA-256 digest saved after indexing." :
            "请输入建索引时保存的完整 SHA-256。";
    internal static string WorkspaceRequired => UiLanguage.English ? "Choose an .apfswork file." : "请选择 .apfswork 文件。";
    internal static string RefreshPreview =>
        UiLanguage.English ?
            "The selection changed. Preview it again." :
            "选择已改变，请重新预览。";
    internal static string NoCommits =>
        UiLanguage.English ?
            "The workspace has only a header. There are no commits to save." :
            "工作区只有文件头，没有可另存的提交。";
    internal static string CheckFinished =>
        UiLanguage.English ?
            "Read-only check complete. To save a copy, choose a new workspace file and preview it again." :
            "已完成只读检查。如需另存，请指定新的工作区文件并重新预览。";
    internal static string DeviceReceiptRequired =>
        UiLanguage.English ?
            "Choose your last saved device receipt or paste the complete receipt." :
            "请选择上次保存的设备凭证，或粘贴完整回执。";
    internal static string LogHashRequired =>
        UiLanguage.English ?
            "Enter the workspace SHA-256 saved at the last disconnect." :
            "请输入上次卸载时保存的工作区 SHA-256。";
    public static string CopyDigest => UiLanguage.English ? "Copy digest" : "复制摘要";
    internal static string UseIndex => UiLanguage.English ? "Create workspace with this index" : "用这个索引新建工作区";
    internal static string UseRecovered => UiLanguage.English ? "Edit the recovery copy" : "用恢复副本继续编辑";
    internal static string Copied => UiLanguage.English ? "Copied" : "已复制";
    internal static string CopyAgain => UiLanguage.English ? "Copy again" : "重试复制";
    internal static string NoVolumes =>
        UiLanguage.English ?
            "This partition has no available current volumes." :
            "该分区没有可选的当前卷。";
    internal static string SavedElsewhere => UiLanguage.English ?
        "The file was saved for the previous selection. Find its receipt in the drive window. Check the volume before continuing." :
        "文件已按之前的选择保存，可在磁盘窗口查看回执。请重新核对卷再继续。";
    internal static string BadIndexReceipt =>
        UiLanguage.English ?
            "The index receipt differs from the selected volume. Do not use this result." :
            "索引回执与所选卷不符。请勿使用本次结果。";
    internal static string IndexSaved => UiLanguage.English ? "Partition index saved" : "已保存分区索引";
    internal static string IndexMatch =>
        UiLanguage.English ?
            "Both reads matched. Keep the index SHA-256 below separately. The index cannot replace a backup." :
            "两遍读取一致。请另行保管下面的索引 SHA-256。索引不能代替备份。";
    internal static string PreviewReady =>
        UiLanguage.English ?
            "Preview complete. No copy has been saved." :
            "只读预览完成，尚未另存";
    internal static string InvalidPreview => UiLanguage.English ?
        "The recovery details do not agree. Keep the original and check the workspace again." :
        "恢复信息不一致。请保留原件，重新检查工作区。";

    internal static string RecoverySummary(Reader.WorkspaceRecoveryResult r,bool saved)
    {
        bool en=UiLanguage.English;
        long tail=r.RecoveredTailBytes;
        string state=r.Generation==0?NoCommits:tail==0?
            en?"All records were saved. No bytes excluded.":"所有记录均已保存，没有排除任何字节。":
            en?$"Recent edits may be missing. The last {tail:N0} unsaved {(tail==1?"byte is":"bytes are")} excluded.":
                $"最近的编辑可能缺失。末尾 {tail:N0} 字节未保存，不计入副本。";
        string size=r.Generation==0?"":
            en?$"\nThrough save {r.Generation:N0}  ·  {r.TargetBytes:N0} of {r.SourceBytes:N0} bytes retained.":
                $"\n保留至第 {r.Generation:N0} 次保存  ·  {r.TargetBytes:N0} / {r.SourceBytes:N0} 字节";
        string owner=saved?
            en?"SHA-256 of the copy. Check the contents and keep the original, index and disk.":
                "以下为副本的 SHA-256。请核对内容，保留原件、索引和原盘。":
            en?"SHA-256 of the entire original. This cannot confirm it is the latest version.":
                "以下为原工作区完整 SHA-256。无法据此确认它是最新版本。";
        return state+size+"\n"+owner;
    }
    internal static string RecoveryChanged =>
        UiLanguage.English ?
            "The recovery range or destination changed. Preview it again." :
            "恢复范围或目标已改变，请重新预览。";
    internal static string BadRecoveryReceipt =>
        UiLanguage.English ?
            "The recovery receipt differs from the preview. Keep the original and do not use this copy." :
            "恢复回执与本次预览不符。请保留原件，不要使用本次副本。";
    internal static string SavedRecovery =>
        UiLanguage.English ?
            "Recovery copy saved. The original workspace was kept." :
            "已另存恢复副本，原工作区已保留";
    internal static string CancelOperation => UiLanguage.English ? "Cancel" : "取消操作";
    internal static string ReadingDevice => UiLanguage.English ? "Reading the local device receipt…" : "正在读取本机的设备凭证…";
    internal static string AccessHint =>
        UiLanguage.English ?
            "Confirm read access when Windows asks. Keep the device connected until the operation finishes." :
            "请在 Windows 提示时确认只读访问。操作完成前请勿断开设备。";
    internal static string ReadCanceled => UiLanguage.English ? "Device receipt read canceled." : "已取消读取设备凭证。";
    internal static string PartialCanceled =>
        UiLanguage.English ?
            "Canceled. Keep the originals and do not use .partial files." :
            "本次操作已取消。请保留原件，不要使用 .partial 文件。";
    public static string Close => UiLanguage.English ? "Close" : "关闭";
    internal static string SavedDespiteCancel =>
        UiLanguage.English ?
            "The file was already saved and verified when you canceled. Keep the receipt." :
            "取消时文件已保存，关闭检查通过。请保留本次回执。";
    internal static string Stopping =>
        UiLanguage.English ?
            "Waiting for the reader to exit. Keep the disk connected." :
            "正在停止读取，等待助手退出。请勿拔线。";
}
