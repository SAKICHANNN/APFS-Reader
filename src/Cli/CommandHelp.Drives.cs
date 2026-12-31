using Apfs.Reader;

namespace Apfs.Cli;

internal static partial class CommandHelp
{
    static Topic[] DriveTopics(bool english)
    {
        string join=english?", ":"、";
        string NativeSizes=string.Join(join,NativeVolumes.SizesMiB);
        string DiskSizes=string.Join(join,NativeVolumes.DiskSizesMiB);
        string Sizes=string.Join(join,NativeImages.SizesMiB);
        return
        [
            new("mount",
                """
                apfs mount --image FILE [--drive R] [--resource-streams]
                apfs mount --demo --drive R --from-checkpoint 16 --reference-drive S --allow-partial [--resource-streams]
                """,
                english?"""
                Keep a foreground read-only drive while the command is running. Press Enter
                or Ctrl+C to unmount. --reference-drive adds the comparison view chosen as
                for diff. Both letters are removed together. --resource-streams affects both.
                Use --allow-partial for historical or restricted views. --check-space is
                available in single-drive mode only.
                """:
                """
                mount 只在该进程存活时保持挂载。按 Enter 或 Ctrl+C 卸载。
                双盘模式用 --reference-drive 指定对照盘符，对照版本选法与 diff 相同，两个只读盘成组卸载。
                --resource-streams 对两个盘符同时生效。仅显示可读普通文件的独立可读分支，压缩文件只提供正文。
                复制工具或目标文件系统可能不保留命名流。需要单独保存并核对资源分支时，请使用 apfs copy。
                历史或受限版本需要 --allow-partial。--check-space 仅适用于单盘挂载。
                """),
            new("attach",
                """
                apfs attach (--demo | --image FILE [--segment FILE ...] | --device UUID) [--drive R] [--json]
                            [--partition N] [--volume UUID] [--checkpoint XID] [--snapshot XID]
                            [--allow-partial] [--resource-streams] [--check-space]
                apfs attach (--image FILE | --device UUID) --volume-name NAME [--drive R] [--json]
                apfs attach (--demo | --image FILE) (--create-workspace NEW.apfswork | --workspace EXISTING.apfswork)
                            [--drive T] [--partition N] [--volume UUID] [--json]
                apfs attach --device UUID --volume UUID --partition-index FILE.apfsidx --expected-index SHA256
                            (--create-workspace NEW.apfswork | --workspace PREV.apfswork --expected-workspace SHA256)
                            [--drive T] [--json] [--quiet]
                apfs attach --device UUID --volume UUID --partition-index FILE.apfsidx
                            --workspace PREV.apfswork --device-receipt CODE [--drive T] [--json] [--quiet]
                """,
                english?"""
                Start a background drive for the current Windows sign-in. It stays available
                after the terminal closes. Default access is read-only. --volume-name selects
                one exact name in a current read-only image or device, without other options.
                Use a new absolute path on fixed local NTFS with --create-workspace. Use
                --workspace to reopen saved edits. Keep the unchanged base and all receipts.
                The demo and supported flat image workspaces reread the base on open.

                Experimental device editing requires a verified index-device result and a
                separate fixed NTFS disk for both the index and workspace. Never modify the
                source with another driver. Reopening checks accessed ranges. It does not repeat the
                initial whole-partition verification. Only local workspace storage is writable.
                Keep the source, index, workspace and independent digests. Detach with
                --session. On reopen, use the latest --device-receipt instead of both digests,
                or specify --expected-index and --expected-workspace. Protect command history.
                A receipt alone cannot prove provenance or exclude an older valid version.
                """:
                """
                attach 在当前 Windows 登录会话中启动独立挂载，默认只读。成功后可以关闭命令窗口。
                --create-workspace 在本机固定 NTFS 盘上新建改动文件。请给出完整路径，已有文件不会被覆盖。
                --workspace 打开之前保存的改动文件。示例或单个平面镜像的当前卷每次都会重读完整原镜像。
                设备工作区为实验功能。需先用 index-device 生成索引，提供当时独立保存的 --expected-index 摘要。
                索引及日志须位于与源盘独立的本机固定 NTFS 盘上。使用未更改的当前卷，不能同时从别处写入来源。
                设备仅按访问位置复核，不会再次双读整个分区。编辑只存入工作区，Windows 盘符显示本地可用空间。
                保留源盘、索引、改动文件和独立摘要。卸载设备工作区必须指定 --session，重开需要本次卸载的工作区摘要。
                继续编辑时可用上次卸载的 --device-receipt 一次提供两项摘要。请单独保存最新回执，注意命令行历史。
                回执无法证明来源或排除回退。仍须选择原分区与卷，重开时核对索引及日志，不能与手填摘要混用。
                """),
            new("drives",
                "apfs drives [--json]",
                english?"""
                List verified background drives for this installation and sign-in. Note the
                session ID and confirm copies are complete before disconnecting a drive.
                """:
                "drives 列出本程序可核实的后台挂载。卸载前请先关闭正在使用该盘的文件，并确认复制已完成。"),
            new("detach",
                """
                apfs detach --drive R [--session UUID] [--json]
                apfs detach --drive R --session UUID --save-image NEW.apfs [--size-mib N] [--json]
                """,
                english?"""
                Close files and finish copies first. Detach only a background drive managed
                by this app. Use --session with the original session UUID to guard against
                reused letters. It is required for device workspaces and --save-image.
                --save-image checks the destination before detaching and verifying final
                changes. Only eligible standard images are supported. The drive may already
                be detached if saving fails. Keep the source and workspace to retry save-image.
                Use Windows Safely Remove Hardware before unplugging a physical disk.
                """:
                """
                --save-image 会先检查目标，再卸载指定会话并核对最终改动。仅适用于本程序创建的标准新卷。
                另存失败时盘符可能已卸载，请保留原镜像和工作区。可使用 save-image 单独重试。
                detach 只卸载本程序的后台盘符。脚本请传入 attach 返回的 --session UUID，避免盘符复用时卸载其他会话。
                卸载盘符后，请按 Windows 提示安全移除外接设备。
                """),
            new("index-device",
                "apfs index-device --device UUID --volume UUID --to NEW.apfsidx [--expected-partition SHA256] [--json] [--quiet]",
                english?"""
                Read the entire partition twice. This may take a long time. --expected-partition
                checks the complete partition SHA-256. Choose a new absolute .apfsidx path
                on a different fixed NTFS disk. Keep its digest separately. An index cannot
                replace a backup.
                """:
                """
                index-device 只读核对整个物理分区两遍，可能耗时较长。--expected-partition 核对整个分区的 SHA-256。
                请在另一块固定 NTFS 磁盘上指定新 .apfsidx 的绝对路径，另行保管索引摘要。索引不能代替备份。
                """),
            new("recover-device",
                """
                apfs recover-device --device UUID --volume UUID --partition-index FILE.apfsidx --expected-index SHA256
                                    --workspace PREV.apfswork (--preview [--to NEW.apfswork] |
                                    --to NEW.apfswork --expected-workspace SHA256) [--json] [--quiet]
                """,
                english?"""
                Preview a device workspace without mounting it. The original digest includes
                any uncommitted tail. Supply that digest with --expected-workspace and a
                new --to path to save complete commits. Retain the original and verify the
                copy before reopening it. A previous valid version can still pass checks.
                """:
                """
                recover-device --preview 只读预览设备工作区。原工作区完整摘要包含未提交尾部，无法排除旧版本回退。
                另存时用 --expected-workspace 提供此次预览的原件摘要，用 --to 指定新工作区。仅保留完整提交。
                保留原件，复核后再用副本及副本摘要重开。预览、另存均不挂载，不修改原件。
                """),
            new("workspace-check",
                "apfs workspace-check (--demo | --image FILE) --workspace EXISTING.apfswork [--workspace-digest] [--json]",
                english?"""
                After unmounting, verify the current commit and referenced blocks and
                estimate compacted size. --workspace-digest reads the entire journal for
                its SHA-256. Compare with a separately stored receipt to check the version.
                """:
                """
                卸载工作区后，workspace-check 核对当前提交和所有有效数据块，估算另存大小。
                加 --workspace-digest 会读取完整日志并报告当前 SHA-256，不能证明日志未回退。优先使用独立保存的卸载回执。
                """),
            new("workspace-compact",
                "apfs workspace-compact (--demo | --image FILE) --workspace EXISTING.apfswork --to NEW.apfswork [--json]",
                english?"""
                Save the current workspace state to a new change file and verify its data
                blocks. Keep the original workspace. The new file still requires its base.
                """:
                "workspace-compact 将当前版本另存到全新的改动文件，并逐块核验。原文件保留，新文件仍需要原镜像。"),
            new("workspace-recover",
                """
                apfs workspace-recover (--demo | --image FILE) --workspace EXISTING.apfswork --to NEW.apfswork
                                       [--preview | --expected-workspace SHA256] [--json]
                """,
                english?"""
                For an offline workspace with a recognizable uncommitted tail, use --preview
                to read it back without creating files. Use --expected-workspace to check the
                entire original including the tail. A recovered copy preserves committed
                history and may lack the most recent edits. Keep the original.
                """:
                """
                workspace-recover 仅处理末尾有可识别未提交记录的离线工作区。--preview 完整读回检查并列出可恢复的部分，
                不创建文件。执行时可用 --expected-workspace 核对含尾部的原件 SHA-256。副本保留历史，可能缺少最后的编辑。
                """),
            new("create-image",
                "apfs create-image --to NEW.apfs --size-mib N [--label NAME] [--sparse] [--json] [--quiet]",
                english?$"""
                Create a blank single-volume image at a new absolute local .apfs path.
                The default label is APFS. Supported sizes in MiB are {Sizes}.
                --sparse saves space on NTFS. Use an uncompressed, unencrypted folder.
                All bytes are checked. A copy can expand to the full size.
                """:
                $"""
                在本机新建空白 APFS 单卷镜像，必须使用新的 .apfs 绝对路径，默认卷标为 APFS。
                --size-mib 可选 {Sizes}，单位为 MiB。
                --sparse 可在未压缩、未加密的 NTFS 文件夹里节省空间。仍会校验完整镜像。
                复制到其他位置时可能占用全部容量。
                """),
            new("new-drive",
                """
                apfs new-drive --to NEW.apfs --size-mib N --drive T [--label NAME] [--json] [--quiet]
                apfs new-drive --disk-image --to NEW.img --size-mib N --drive T [--sector-size 512|4096] [--label NAME]
                """,
                english?$"""
                Create an experimental writable drive using a new path on fixed local NTFS.
                For .apfs volumes the supported sizes in MiB are {NativeSizes}.
                With --disk-image, use a new .img file. Partition sizes in MiB are {DiskSizes}.
                The full disk adds 2 MiB of overhead. The default sector size is 512 bytes.
                The image writer checks APFS checkpoints on flush. Close files and use detach
                to finish the image. Keep the .base.apfs file and the .apfswork journal.
                Only regular files and folders are supported. Use copies for testing. Physical
                disks remain read-only. Rotation can retain deleted data in earlier versions.
                Entries use 4 KiB each. File allocations round up to 4 KiB boundaries.
                The drive reports the remaining payload budget.
                """:
                $"""
                new-drive --disk-image 将一个新分区保存在新的本机 .img 文件中。分区容量可选 {DiskSizes} MiB。
                    默认 512 字节扇区。完整文件比分区多 2 MiB。不会打开物理盘进行写入。
                new-drive 新建实验性可写盘符，支持 {NativeSizes} MiB 的本地新镜像。请选择固定 NTFS 上的新路径。
                应用刷新时回读 APFS 检查点，关闭文件后使用 detach 安全卸载才生成指定镜像。请保留同目录下的
                .base.apfs 底本和 .apfswork 日志。仅支持普通文件和文件夹，测试请用副本，不能直接写入物理盘。
                六个轮换区域保留最近版本，可能含已删除的内容。每项需 4 KiB，各文件按 4 KiB 进位，盘符显示净预算。
                """),
            new("edit-drive",
                """
                apfs edit-drive --image SOURCE.apfs --to NEW.apfs --preview [--expected SHA256] [--json] [--quiet]
                apfs edit-drive --image SOURCE.apfs --to NEW.apfs --drive T [--expected SHA256] [--json] [--quiet]
                apfs edit-drive --image SOURCE.img --to NEW.img --preview [--expected SHA256] [--json] [--quiet]
                apfs edit-drive --image SOURCE.img --to NEW.img --drive T [--expected SHA256] [--json] [--quiet]
                """,
                english?"""
                Edit a private copy of a flat .apfs file (4 MiB to 64 GiB) or a supported GPT .img
                with one APFS partition. Both names must use the same extension. A disk copy gets
                new GPT IDs. Use the SHA-256 of the entire .img file with --expected.
                For .apfs above 512 MiB or .img partitions from 192 MiB, use an uncompressed,
                unencrypted NTFS folder. Copying elsewhere may use the entire image size.
                Use absolute paths and a new destination on fixed local NTFS. The original stays read-only.
                Start with --preview to check the source, both names and free space without creating files
                or assigning a letter. Use --expected to match a saved SHA-256 of the entire original.
                For editing, replace --preview with --drive T. Close files and use the printed detach
                command to finish saving. Keep the original with NEW.apfs.apfswork or NEW.img.apfswork.
                This experimental mode keeps the APFS identifiers and can retain deleted files.
                Keep both images private and open only one at a time. Some entries may remain read-only.
                """:"""
                为单卷 .apfs 文件（4 MiB 至 64 GiB）或支持的单分区 GPT 镜像 .img 创建可编辑副本。
                两个文件名须用相同后缀。原件只读。副本会使用新的磁盘和分区编号。--expected 请用整份 .img 的 SHA-256。
                .apfs 超过 512 MiB 或 .img 分区达到 192 MiB 时，请选未压缩、未加密的 NTFS 文件夹。
                复制到别处可能占用全部容量。
                请用绝对路径，在本机固定 NTFS 磁盘上选择新文件名。先用 --preview 核对原件、两个文件名和
                可用空间。此时不创建文件，也不分配盘符。可用 --expected 比对已保存的完整原件 SHA-256。
                将 --preview 换成 --drive T 即可编辑。关闭文件后按提示执行 detach，安全卸载才会生成成品。
                请保留原件和 NEW.apfs.apfswork 或 NEW.img.apfswork。实验性副本沿用卷标识，可能保留已删除的文件。
                请勿同时挂载两份镜像，妥善保管新旧文件。部分项目仍为只读。
                """),
            new("resume-drive",
                """
                apfs resume-drive --image PREVIOUS.apfs --expected SHA256 --to NEW.apfs --drive T [--json] [--quiet]
                apfs resume-drive --disk-image --image PREVIOUS.img --expected DISK_SHA256 --to NEW.img --drive T
                """,
                english?"""
                Check a previously saved image using its independently recorded SHA-256.
                Import the latest committed files into a new volume of the same capacity and
                label. Older checkpoint history stays in the original. Keep that image.
                For --disk-image, supply the whole-disk digest. The new disk keeps the
                sector size and partition capacity.
                """:
                """
                resume-drive 用上次卸载时另行保存的完整镜像 SHA-256 核对本程序的成品，再向新卷导入最新版本。
                保留旧镜像，沿用容量和卷标。只接收已提交改动的受支持卷，旧的检查点历史不迁入新卷。
                resume-drive --disk-image 需要上次卸载后独立保存的整盘 SHA-256。新整盘沿用扇区大小和分区容量。
                """),
            new("continue-drive",
                "apfs continue-drive --image PREVIOUS.apfs --expected SHA256 [--history-key KEY] --to NEW.apfs --drive T [--json] [--quiet]",
                english?$"""
                Continue a volume created by this app in a new file after checking the
                independently stored SHA-256. Supported sizes in MiB are {NativeSizes}.
                From checkpoint 8 onward, provide the 208-character --history-key from
                the previous successful detach. Omit the key at checkpoints 2 through 7.
                Old and new images share volume IDs. Never mount them at the same time.
                Retain the original and the new workspace. Use detach to finish saving.
                """:
                $"""
                continue-drive 以独立保存的 SHA-256 复核来源，在新文件接续本程序生成的 {NativeSizes} MiB 卷。
                检查点从 8 起还需 --history-key，使用上次成功卸载后单独保存的 208 字符接续凭据。检查点 2 至 7 不使用凭据。
                新旧文件共享卷标识，请勿同时挂载。请保留原件和新工作区，安全卸载后再使用新文件。
                """),
            new("save-image",
                """
                apfs save-image --image SOURCE.apfs --workspace EXISTING.apfswork --to NEW.apfs
                                [--size-mib N | --fit] [--expected-workspace SHA256] [--sparse] [--json] [--quiet]
                apfs save-image --image SOURCE.apfs --workspace EXISTING.apfswork --to PRIVATE.apfs
                                --preserve-volume --expected-workspace SHA256 [--json] [--quiet]
                apfs save-image --image SOURCE.apfs --workspace EXISTING.apfswork
                                --preserve-volume --preview [--json] [--quiet]
                apfs save-image --image SOURCE.apfs --workspace EXISTING.apfswork --to REVIEW.apfs
                                --preserve-volume --review-id ID [--json] [--quiet]
                apfs save-image --image SOURCE.img --workspace EXISTING.apfswork --to PRIVATE.img
                                --preserve-volume --expected-workspace SHA256 [--json] [--quiet]
                """,
                english?"""
                After unmounting, export the latest committed files and folders of a
                supported app-created volume to a new absolute .apfs path. By default the
                new image keeps the original capacity. --fit chooses the smallest supported
                size for all files, directories and required free space. Use --size-mib
                instead to leave more room for later edits. --expected-workspace verifies
                the entire change file. Multi-commit native bases require this digest.
                Only the latest view transfers. New volume and container IDs, file IDs and
                root timestamps are generated. Windows archive flags are omitted.
                --sparse saves space on NTFS. Use an uncompressed, unencrypted folder.
                All bytes are checked. A copy can expand to the full size.
                Use --preserve-volume for supported .apfs images from 4 MiB to 64 GiB
                or a single APFS partition in a supported GPT .img. Use the same file
                extension for both paths. Supply the saved check from disconnect.
                If an interruption left no check, use --preview without --to. To save the
                reviewed copy, replace --preview with --review-id ID and an absolute --to path.
                The journal may be older than your last edits. Keep both originals.
                Never use --review-id to ignore a mismatch with a saved check.
                Both recovery steps also work with .img files. The preview checks the
                planned APFS bytes. Each disk copy gets new GPT IDs. Use uncompressed,
                unencrypted NTFS for .apfs over 512 MiB and .img partitions from 192 MiB.
                Larger copies use sparse storage and can expand to the full file size.
                Recovery allows up to 256 MiB of changes on images below 1 GiB.
                The limit rises to 512 MiB at 1 GiB, 1 GiB at 4 GiB and 4 GiB at 16 GiB.
                File data is counted in 4 KiB pages.
                The full-size copy keeps both APFS IDs and can contain deleted files.
                Do not share it as a clean export. Leave out --fit, --size-mib and --sparse.
                Keep the original image and workspace. No physical disk is modified.
                """:
                """
                默认方式仅支持本程序创建的标准卷。请先卸载工作区，再将最新已提交的普通文件和文件夹另存为独立镜像。
                默认沿用原镜像容量。--fit 自动选能装下文件、目录和预留空间的最小规格。若想多留空间，请改用 --size-mib。
                --expected-workspace 核对整个 .apfswork 文件的 SHA-256。
                若底本是多次提交的可写卷成品，须提供工作区摘要。只复制当前版本，另存为独立新卷，无需接续凭据。
                新镜像会重新生成容器和卷 UUID、文件编号及根目录时间，Windows 归档标记不保留。
                --sparse 可在未压缩、未加密的 NTFS 文件夹里节省空间。仍会校验完整镜像。
                复制到其他位置时可能占用全部容量。
                --preserve-volume 适用于部分 4 MiB 至 64 GiB 的 .apfs 镜像及单一 APFS 分区的 GPT .img 镜像。
                源文件和副本的扩展名应一致。请提供卸载时留存的工作区校验值。
                若意外中断前未能保存校验值，请先用 --preview 预览，不指定 --to。核对后将 --preview
                换成 --review-id ID 和新的 --to 路径。无法确认是否为最新版本，请保留两份原件。
                如果已有校验值但比对不符，请停止操作。
                .img 同样支持这两步恢复。预览核对计划保存的 APFS 分区，每份副本都采用新的 GPT 编号。
                .apfs 超过 512 MiB 或 .img 的分区达到 192 MiB 时，请选未压缩、未加密的 NTFS 文件夹。
                这些副本会自动节省空间，复制到别处可能占用全部容量。
                镜像不足 1 GiB 时，重建最多改动 256 MiB。容量达到 1 GiB、4 GiB 和 16 GiB 时，
                上限分别为 512 MiB、1 GiB 和 4 GiB。文件数据按 4 KiB 页计算。
                新副本保留原容量、容器和卷标识，可能含有已删除的数据，请妥善保管。
                此模式不能与 --fit、--size-mib 或 --sparse 同用。
                请使用本机绝对路径。只新建文件，不覆盖已有文件。保留源镜像和改动文件，不写入物理盘。
                """),
        ];
    }
}
