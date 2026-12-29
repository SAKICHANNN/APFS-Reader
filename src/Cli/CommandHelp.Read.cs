namespace Apfs.Cli;

internal static partial class CommandHelp
{
    static Topic[] ReadTopics(bool english)=>
        [
            new("check",
                "apfs check [--json]",
                english?"""
                Check the demo, read helper, decoders and dependencies. This does not scan
                for physical disks, request elevation or assign a drive letter.
                """:
                "check 不提权、不挂载，仅检查随附的示例、读取助手、解码器和本机依赖。"),
            new("tree",
                "apfs tree --image FILE [--path PATH] [--recursive] [--find TEXT] [--json]",
                english?"""
                List a directory. Use --recursive for its descendants and --find to filter.
                Try apfs tree --demo --json to see display and original names.
                """:
                """
                列出目录。--recursive 包含子目录，--find 按名称筛选。
                可先运行 apfs tree --demo --json 查看显示路径和原始名称。
                """),
            new("stat",
                "apfs stat --image FILE [--path PATH] [--limit N] [--json]",
                english?"""
                Show four APFS timestamps, Unix attributes and the visible paths of one
                object. The default limit is 250. A hard link can give one file many names.
                """:
                "stat 查看四种原始时间、Unix 属性及同一文件对象的可见路径。默认最多列 250 条。"),
            new("hash",
                "apfs hash --image FILE --path PATH [--attribute NAME] [--expected SHA256] [--json]",
                english?"""
                Read the selected file twice and compare the SHA-256 values. Supply
                --expected for a trusted digest, or --attribute to read an extended attribute.
                """:
                """
                读取所选文件两遍并比对 SHA-256。--expected 可指定可信摘要，
                --attribute 可改为读取指定的 Mac 扩展属性。
                """),
            new("tags",
                "apfs tags --image FILE --path PATH [--allow-partial] [--json]",
                english?"""
                Read one entry's Finder tags twice. The recorded colors may differ from
                Finder. Reading tags does not verify the file's contents. Historical or
                incomplete views require --allow-partial.
                """:
                """
                tags 只查看一个文件或文件夹自身的 Finder 标签。历史或受限目录读取标签需 --allow-partial。
                仅比对两遍标签原文，不读文件正文。色码来自属性记录，可能与 Finder 当前显示不同。
                """),
            new("list",
                "apfs list [--json]",
                english?"""
                Inspect the Windows inventory. For unavailable APFS partitions the result
                only gives the position and reason. They cannot be selected with --device.
                """:
                "list 仅查 Windows 设备清单，未开放的 APFS 分区只列编号和原因，不提供 --device 参数。"),
            new("inspect",
                "apfs inspect --image FILE [--snapshots] [--json]",
                english?"""
                Show available partitions, checkpoints, volumes and shared free space.
                Add --snapshots to include snapshot information. Review warnings first.
                """:
                """
                查看分区、检查点、可用卷和容器共享空间。--snapshots 同时列出快照。
                请先查看警告，确认要打开的卷和版本。
                """),
            new("space",
                "apfs space --image FILE [--within-budget] [--json]",
                english?"""
                Compare allocation bitmaps with known metadata references and file extents.
                Use --within-budget only when offered for a large volume. The limit is
                512 MiB of allocation metadata plus source stability checks. Results apply
                only to this view. --check-space stops the requested action on an incomplete review.
                """:
                """
                inspect 列出可用空间和核对预算。space 按选定卷对照容器位图、已知索引引用和文件区段。
                --within-budget 仅用于提示可限额核对的大卷，按实际所需位图计算。最多额外读取 512 MiB 管理数据。
                核对仅适用于本次视图，另有来源稳定性检查。核对没有完成时，--check-space 会阻止后续动作。
                """),
            new("image-check",
                """
                apfs image-check --image FILE [--expected SHA256] [--logical SHA256] [--json]
                apfs image-check --image FIRST.dmg --segment SECOND.dmgpart [--segment NEXT.dmgpart ...]
                """,
                english?"""
                Read stored files, segments or bundle members. Use --expected to compare
                their stored digest. Supply all DMG segments in order, up to 64 in total.
                Use --logical for the reconstructed sector stream, including zero-filled
                regions. A bundle alone cannot distinguish a missing band from an empty one.
                Compare against a trusted digest of the original image.
                """:
                """
                分段 DMG 请以 --image 指定第一段，之后按段号依次用 --segment 指定所有其余段。合计至多 64 段。
                image-check 读取全部选定文件或稀疏包成员，再按需还原并遍历每个逻辑扇区。
                --expected 比对单文件、按段号拼接的全部原文件或稀疏包成员摘要。--logical 比对含填零的逻辑扇区。
                仅凭稀疏包目录无法区分空白和此前丢失的分片。请用可信的原始镜像 SHA-256 核对 --logical。
                """),
            new("index",
                "apfs index --image FILE --to DIR [--json]",
                english?"""
                Save an offline .apfsindex catalog in a separate directory. It contains
                private names and metadata, without file contents. Keep the source.
                """:
                "index 另存整个已打开的目录清单。包含文件名，不包含文件正文。只在独立位置保存。"),
            new("browse",
                "apfs browse --index FILE [--expected SHA256] [--path PATH] [--recursive] [--find TEXT] [--kind images] [--limit N]",
                english?"""
                Search a saved catalog without the disk. --find includes descendants.
                --kind accepts all, images, videos, audio, documents, files, folders, issues,
                aliases, gaps and conflicts. Media filters use extensions only. The default
                limit is 250. Use --limit 0 for totals only. --expected checks the catalog.
                """:
                """
                browse 离线浏览 .apfsindex，不接入原盘。--find 会在所选目录和子目录中搜索。
                --kind 可选 all / images / videos / audio / documents / files / folders / issues / aliases / gaps / conflicts。
                --limit 默认列出前 250 条，0 只看摘要。条数限制不影响总数。图片和视频仅按后缀识别。
                """),
            new("diff",
                """
                apfs diff --image FILE (--from-checkpoint N | --from-snapshot N | --from-volume) [--rows all] [--find TEXT] [--report DIR]
                apfs diff --image FILE --from-checkpoint N --hash-pair PATH [--allow-partial]
                """,
                english?"""
                Compare metadata in two views of a volume. Use --from-checkpoint with
                --from-snapshot if necessary, or --from-volume for the current checkpoint's
                base volume. The default is a summary. --rows accepts all, attention,
                reference, current, fields or issues. --find checks both paths and names.
                --report saves the whole result, including private paths.
                --hash-pair matches the current file by original name, then reads the data
                twice on each side. It excludes extended attributes. Use --allow-partial for
                historical or incomplete views. A missing name alone cannot prove deletion.
                """:
                """
                diff 比较同卷目录字段。--from-checkpoint 可与 --from-snapshot 合用，未指定检查点时沿用当前检查点。
                --from-volume 从快照对照本检查点的普通卷。--rows 可选 all、attention、reference、current、fields、issues。
                默认仅汇总。--find 检索两个版本的显示路径或原名。--report 始终保存全部路径，请保护隐私。
                --hash-pair 指定当前版的一个文件路径，按原名匹配对照版，对两侧正文各读两遍，不含扩展属性。
                读取历史或受限目录须加 --allow-partial。仅一侧列出不能证明删除。两次复读不能证明历史数据未变。
                """),
            new("copy",
                "apfs copy --image FILE --path PATH [--path PATH ...] --to DIR [--attributes] [--against BATCH [--expected SHA256]]",
                english?"""
                Copy selected paths into a new batch. Read the source twice and read back
                the destination. Preserve independent resource forks as separate files.
                --attributes adds other extended attributes, which may include private data.
                Repeat --path for multiple items. With --against, save only unmatched items.
                Keep the previous batches and store their receipt digests separately.
                """:
                """
                将所选项目复制到新批次。读取来源两遍，再回读目标。可重复使用 --path。
                自动保留独立资源分支，映射见核对记录。--attributes 另存其他扩展属性，可能包含私人信息。
                使用 --against 时只补拷未匹配项。保留全部旧批次和单独保存的摘要。
                """),
            new("compare",
                "apfs compare --image FILE --path PATH [--path PATH ...] --against BATCH [--expected SHA256] [--attributes]",
                english?"""
                Compare a selection with earlier batches of the same volume version and
                snapshot. Repeat --path or specify up to 16 batches with --against.
                Place --expected immediately after its batch. The first matching copy wins.
                Later duplicates are not reread. Keep every previous batch.
                """:
                """
                compare 仅核对旧批次与本次选择。copy --against 只把未匹配的项目另存到新批次。
                --against 要求同一卷版本和快照，可按优先次序重复至多 16 次。
                旧记录摘要可选，写在对应的 --against 后。例如 --against A --expected HASH_A --against B。
                每项采用首个与来源一致的副本。其后的重复项不复读。请保留所有旧批次。
                """),
            new("audit",
                "apfs audit --folder DIR [--expected SHA256]",
                english?"""
                Recheck an exported batch without the original disk. Supply the record's
                independently stored SHA-256 with --expected to detect a changed record.
                """:
                "audit 只读复核已导出的批次。--expected 可传入当时单独保存的核对记录摘要。"),
            new("coverage",
                "apfs coverage --against DIR [--expected SHA256] ... [--baseline N] [--read [--repeat] [--all-copies]] [--rows all] [--report DIR] [--json]",
                english?"""
                Review the union of paths from 1 to 16 batches offline. Use --baseline N
                for just the paths in batch N, starting at 1. Put --expected after its batch.
                By default only records are read. --read stops at the first matching copy.
                --all-copies checks every eligible candidate. --repeat reads the data twice.
                --rows accepts issues, all or summary. --report creates a detailed report
                outside the batches. It includes private paths and digests.
                Exit 3 means incomplete verification or warnings. Exit 4 means a conflict,
                a difference or a stopped check.
                """:
                """
                coverage 离线检查 1 到 16 批记录中列出的路径，不连接原盘。--expected 写在对应的 --against 后。
                默认取并集。--baseline N 仅检查第 N 批列出的路径，从 1 开始，仍按指定顺序选用副本。
                默认只读记录。--read 核对到首份合格副本，--all-copies 检查所有无冲突的合格候选，--repeat 每份正文读两遍。
                --rows 可选 issues（默认）、all、summary。--report 在全部批次之外新建逐项报告，包含路径和摘要。
                退出码 3 表示尚未全面核对或仍有警告，4 表示记录冲突、副本差异或核对停止。
                """),
            new("verify",
                "apfs verify --image FILE --path DIR --manifest LIST [--expected SHA256] [--preview | --repeat] [--report DIR]",
                english?"""
                Check file data against SHA256SUMS or a supported migration manifest using
                original APFS paths. --expected verifies the manifest itself. --preview
                checks paths and known sizes without reading file data. --repeat reads twice.
                Use --allow-partial before reading a historical or incomplete view. Keep
                the optional JSON Lines report private.
                """:
                """
                verify 从所选目录按 APFS 原始路径核对 SHA256SUMS 或迁移 JSON 中列出的文件正文。
                --expected 指清单本身的 SHA-256。--preview 只检查路径和已知大小，不读取文件内容。
                默认读取一遍，--repeat 复读一遍。历史或部分目录实际核对需要 --allow-partial。
                --report 在独立的本地位置新建含路径与摘要的 JSONL 报告。请注意保护隐私。
                """),
            new("verify-local",
                """
                apfs verify-local --image FILE --path PATH --local FILE_OR_DIR [--read [--repeat]] [--rows all] [--report DIR]
                apfs verify-local --image FILE --path PATH --local FILE_OR_DIR --read --save missing|different|both --to DIR [--attributes]
                """,
                english?"""
                Compare a file or directory with a local counterpart by Windows display name.
                The default is a preview. --read checks file data. --repeat reads both sides
                twice. Historical or partial reads require --allow-partial. Extra local files,
                resource forks and attributes are outside the comparison.
                --rows accepts issues, all, different or summary. --report saves all results.
                Use --save with --to to export missing or different files in a separate batch,
                including independent resource forks. --attributes adds extended attributes.
                An export preserves the original comparison result and exit code.
                """:
                """
                verify-local 核对已有的普通副本。文件需指定对应文件，目录需指定对应目录，按 Windows 显示名逐层匹配。
                默认只预检。--read 对照两端正文，--repeat 两边各读两遍。历史或受限目录读正文需 --allow-partial。
                --rows 可选 issues（默认）、all、different、summary。--report 始终保存本次完整范围。
                不检查本地多余文件，不核对资源分支和扩展属性。正文相符不能证明过去的原件完整。
                --save 将缺少、大小或正文不同的 APFS 文件另存到本地副本之外的新批次。保留原核对结果和退出码。
                只另存符合条件的普通文件。资源分支会一并保存，可用 --attributes 加上其他扩展属性。
                """),
            new("candidates",
                """
                apfs candidates --image FILE --path DIR --manifest LIST [--items 2,5-8] [--preview] [--report DIR]
                apfs candidates --image FILE --path DIR --manifest LIST --read --expected SHA256 --allow-partial [--items 2,5-8] [--to DIR]
                """,
                english?"""
                Preview unresolved manifest entries by one-based row number. Reading requires
                --read, a trusted manifest SHA-256 and --allow-partial. Only file data that
                matches on both reads can be saved with --to. This does not restore paths.
                Exit 3 still indicates a gap in the directory.
                """:
                """
                candidates 对照迁移 JSON 里的未定位项，默认只预检。--items 用清单原编号，起始为 1。
                --read 需可信清单指纹和 --allow-partial。读取两次，只有都与清单相符才能另存。
                --to 另存到独立批次。只确认文件正文，不还原原始路径。返回码 3 仍表示目录有缺口。
                """),
        ];
}
