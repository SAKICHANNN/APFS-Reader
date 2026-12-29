using System.Globalization;
using System.Text;
using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
namespace Apfs.Cli;

internal sealed class Options
{
    static string Help=>$"""
    APFS Reader    Windows x64
    只读访问 APFS 设备与镜像。支持的来源可用独立的本地工作区保存编辑。

    apfs list [--json]
    apfs check [--json]
    apfs inspect --image FILE [--snapshots] [--json]
    apfs image-check --image FILE [--expected SHA256] [--logical SHA256] [--json]
    apfs image-check --image FIRST.dmg --segment SECOND.dmgpart [--segment NEXT.dmgpart ...]
    apfs create-image --to NEW.apfs --size-mib N [--label NAME] [--json] [--quiet]
    apfs new-drive --to NEW.apfs --size-mib N --drive T [--label NAME] [--json] [--quiet]
    apfs new-drive --disk-image --to NEW.img --size-mib N --drive T [--sector-size 512|4096] [--label NAME]
    apfs continue-drive --image PREVIOUS.apfs --expected SHA256 [--history-key KEY] --to NEW.apfs --drive T [--json] [--quiet]
    apfs resume-drive --image PREVIOUS.apfs --expected SHA256 --to NEW.apfs --drive T [--json] [--quiet]
    apfs resume-drive --disk-image --image PREVIOUS.img --expected DISK_SHA256 --to NEW.img --drive T
    apfs save-image --image SOURCE.apfs --workspace EXISTING.apfswork --to NEW.apfs
                    [--size-mib N] [--expected-workspace SHA256] [--json] [--quiet]
    apfs space --image FILE [--within-budget] [--json]
    apfs tree --image FILE [--path PATH] [--recursive] [--find TEXT]
    apfs stat --image FILE [--path PATH] [--limit N] [--json]
    apfs tags --image FILE --path PATH [--allow-partial] [--json]
    apfs index --image FILE --to DIR [--json]
    apfs index-device --device UUID --volume UUID --to NEW.apfsidx [--expected-partition SHA256] [--json] [--quiet]
    apfs browse --index FILE [--expected SHA256] [--path PATH] [--recursive] [--find TEXT] [--kind images] [--limit N]
    apfs diff --image FILE (--from-checkpoint N | --from-snapshot N | --from-volume) [--rows all] [--find TEXT] [--report DIR]
    apfs diff --image FILE --from-checkpoint N --hash-pair PATH [--allow-partial]
    apfs hash --image FILE --path PATH [--attribute NAME] [--expected SHA256]
    apfs verify --image FILE --path DIR --manifest LIST [--expected SHA256] [--preview | --repeat] [--report DIR]
    apfs verify-local --image FILE --path PATH --local FILE_OR_DIR [--read [--repeat]] [--rows all] [--report DIR]
    apfs verify-local --image FILE --path PATH --local FILE_OR_DIR --read --save missing|different|both --to DIR [--attributes]
    apfs candidates --image FILE --path DIR --manifest LIST [--items 2,5-8] [--preview] [--report DIR]
    apfs candidates --image FILE --path DIR --manifest LIST --read --expected SHA256 --allow-partial [--items 2,5-8] [--to DIR]
    apfs copy --image FILE --path PATH --to DIR [--attributes] [--against BATCH [--expected SHA256]]
    apfs compare --image FILE --path PATH --against BATCH [--expected SHA256] [--attributes]
    apfs audit --folder DIR [--expected SHA256]
    apfs coverage --against DIR [--expected SHA256] ... [--baseline N] [--read [--repeat] [--all-copies]] [--rows all] [--report DIR] [--json]
    apfs mount --image FILE [--drive R] [--resource-streams]
    apfs mount --demo --drive R --from-checkpoint 16 --reference-drive S --allow-partial [--resource-streams]
    apfs attach (--demo | --image FILE [--segment FILE ...] | --device UUID) [--drive R] [--json]
    apfs attach (--image FILE | --device UUID) --volume-name NAME [--drive R] [--json]
                [--partition N] [--volume UUID] [--checkpoint XID] [--snapshot XID]
                [--allow-partial] [--resource-streams] [--check-space]
    apfs attach (--demo | --image FILE) (--create-workspace NEW.apfswork | --workspace EXISTING.apfswork)
                [--drive T] [--partition N] [--volume UUID] [--json]
    apfs attach --device UUID --volume UUID --partition-index FILE.apfsidx --expected-index SHA256
                (--create-workspace NEW.apfswork | --workspace PREV.apfswork --expected-workspace SHA256)
                [--drive T] [--json] [--quiet]
    apfs attach --device UUID --volume UUID --partition-index FILE.apfsidx
                --workspace PREV.apfswork --device-receipt CODE [--drive T] [--json] [--quiet]
    apfs recover-device --device UUID --volume UUID --partition-index FILE.apfsidx --expected-index SHA256
                        --workspace PREV.apfswork (--preview [--to NEW.apfswork] |
                        --to NEW.apfswork --expected-workspace SHA256) [--json] [--quiet]
    apfs workspace-check (--demo | --image FILE) --workspace EXISTING.apfswork [--workspace-digest] [--json]
    apfs workspace-compact (--demo | --image FILE) --workspace EXISTING.apfswork --to NEW.apfswork [--json]
    apfs workspace-recover (--demo | --image FILE) --workspace EXISTING.apfswork --to NEW.apfswork
                           [--preview | --expected-workspace SHA256] [--json]
    apfs drives [--json]
    apfs detach --drive R [--session UUID] [--json]
    apfs detach --drive R --session UUID --save-image NEW.apfs [--size-mib N] [--json]

    --demo                     使用随附的合成示例
    --image FILE               本机原始镜像、DMG、sparseimage 文件或 .sparsebundle 文件夹
    --device ID                用 list 列出的分区 UUID 代替 --image。会请求 UAC
    --partition N              选择镜像中的第几个 APFS 分区，从 1 开始
    --checkpoint XID           指定容器检查点
    --volume UUID              选择 APFS 卷
    --snapshot XID             选择 APFS 具名快照对应的版本号
    --check-space             在列目录、核对、复制或挂载前核对分配位图，排除有冲突的数据流
    --within-budget           仅用于 space 提示可限额核对的大卷，按实际所需位图计算，仍限 512 MiB
    --allow-partial            明确接受历史检查点或索引缺损风险
    --attribute NAME           计算指定的 Mac 扩展属性的摘要
    --attributes               另存其他 Mac 扩展属性，可能包含个人信息
    --resource-streams         用于 mount 或 attach，以只读命名流 AFP_Resource 提供独立资源分支，默认关闭
    --json                     用 JSON 行输出，进度和警告发送至标准错误
    --quiet                    不显示过程信息

    copy 和 compare 可重复使用 --path。路径从卷根开始，/ 代表全部。
    --path-mode auto（默认）按 Windows 显示路径查找，忽略大小写，遇到原名冲突时停止。
    --path-mode virtual 精确匹配 tree 或 browse 的 JSON 字段 path，分隔符可用 \ 或 /。
    --path-mode original 精确匹配 originalPath，只有 / 是分隔符，\ 是原名字符。请使用 JSON 解码后的值。
    两种精确模式都区分大小写及 Unicode 拼写。一次命令的所有 --path 或 diff --hash-pair 共用同一模式。
    diff 比较同卷目录字段。--from-checkpoint 可与 --from-snapshot 合用，未指定检查点时沿用当前检查点。
    --from-volume 从快照对照本检查点的普通卷。--rows 可选 all、attention、reference、current、fields、issues。
    默认仅汇总。--find 检索两个版本的显示路径或原名。--report 始终保存全部路径，请保护隐私。
    --hash-pair 指定当前版的一个文件路径，按原名匹配对照版，对两侧正文各读两遍，不含扩展属性。
    读取历史或受限目录须加 --allow-partial。仅一侧列出不能证明删除。两次复读不能证明历史数据未变。
    verify 从所选目录按 APFS 原始路径核对 SHA256SUMS 或迁移 JSON 中列出的文件正文。
    verify-local 核对已有的普通副本。文件需指定对应文件，目录需指定对应目录，按 Windows 显示名逐层匹配。
    默认只预检。--read 对照两端正文，--repeat 两边各读两遍。历史或受限目录读正文需 --allow-partial。
    --rows 可选 issues（默认）、all、different、summary。--report 始终保存本次完整范围。
    不检查本地多余文件，不核对资源分支和扩展属性。正文相符不能证明过去的原件完整。
    --save 将缺少、大小或正文不同的 APFS 文件另存到本地副本之外的新批次。保留原核对结果和退出码。
    只另存符合条件的普通文件。资源分支会一并保存，可用 --attributes 加上其他扩展属性。
    --expected 指清单本身的 SHA-256。--preview 只检查路径和已知大小，不读取文件内容。
    默认读取一遍，--repeat 复读一遍。历史或部分目录实际核对需要 --allow-partial。
    --report 在独立的本地位置新建含路径与摘要的 JSONL 报告。请注意保护隐私。
    candidates 对照迁移 JSON 里的未定位项，默认只预检。--items 用清单原编号，起始为 1。
    --read 需可信清单指纹和 --allow-partial。读取两次，只有都与清单相符才能另存。
    --to 另存到独立批次。只确认文件正文，不还原原始路径。返回码 3 仍表示目录有缺口。
    compare 仅核对旧批次与本次选择。copy --against 只把未匹配的项目另存到新批次。
    --against 要求同一卷版本和快照，可按优先次序重复至多 16 次。
    旧记录摘要可选，写在对应的 --against 后。例如 --against A --expected HASH_A --against B。
    每项采用首个与来源一致的副本。其后的重复项不复读。请保留所有旧批次。
    copy 自动保留独立资源分支，附加数据与正文分别保存，映射见核对记录。
    audit 只读复核已导出的批次。--expected 可传入当时单独保存的核对记录摘要。
    coverage 离线检查 1 到 16 批记录中列出的路径，不连接原盘。--expected 写在对应的 --against 后。
    默认取并集。--baseline N 仅检查第 N 批列出的路径，从 1 开始，仍按指定顺序选用副本。
    默认只读记录。--read 核对到首份合格副本，--all-copies 检查所有无冲突的合格候选，--repeat 每份正文读两遍。
    --rows 可选 issues（默认）、all、summary。--report 在全部批次之外新建逐项报告，包含路径和摘要。
    退出码 3 表示尚未全面核对或仍有警告，4 表示记录冲突、副本差异或核对停止。
    check 不提权、不挂载，仅检查随附的示例、读取助手、解码器和本机依赖。
    分段 DMG 请以 --image 指定第一段，之后按段号依次用 --segment 指定所有其余段。合计至多 64 段。
    image-check 读取全部选定文件或稀疏包成员，再按需还原并遍历每个逻辑扇区。
    continue-drive 以独立保存的 SHA-256 复核来源，在新文件接续本程序生成的 {NativeSizes} MiB 卷。
    检查点从 8 起还需 --history-key，使用上次成功卸载后单独保存的 208 字符接续凭据。检查点 2 至 7 不使用凭据。
    新旧文件共享卷标识，请勿同时挂载。请保留原件和新工作区，安全卸载后再使用新文件。
    resume-drive 用上次卸载时另行保存的完整镜像 SHA-256 核对本程序的成品，再向新卷导入最新版本。
    保留旧镜像，沿用容量和卷标。只接收已提交改动的受支持卷，旧的检查点历史不迁入新卷。
    resume-drive --disk-image 需要上次卸载后独立保存的整盘 SHA-256。新整盘沿用扇区大小和分区容量。
    new-drive --disk-image 将一个新分区保存在新的本机 .img 文件中。分区容量可选 {DiskSizes} MiB。
        默认 512 字节扇区。完整文件比分区多 2 MiB。不会打开物理盘进行写入。
    new-drive 新建实验性可写盘符，支持 {NativeSizes} MiB 的本地新镜像。请选择固定 NTFS 上的新路径。
    应用刷新时回读 APFS 检查点，关闭文件后使用 detach 安全卸载才生成指定镜像。请保留同目录下的
    .base.apfs 底本和 .apfswork 日志。仅支持普通文件和文件夹，测试请用副本，不能直接写入物理盘。
    六个轮换区域保留最近版本，可能含已删除的内容。每项需 4 KiB，各文件按 4 KiB 进位，盘符显示净预算。
    create-image 创建空白 APFS 单卷镜像，默认卷标为 APFS。--size-mib 可选 {Sizes}，单位为 MiB。
    save-image 仅支持本程序创建的标准卷。请先卸载工作区，再将最新已提交的普通文件和文件夹另存为独立镜像。
    未指定容量时沿用原镜像大小。--expected-workspace 核对整个 .apfswork 文件的 SHA-256。
    若底本是多次提交的可写卷成品，须提供工作区摘要。只复制当前版本，另存为独立新卷，无需接续凭据。
    新镜像会重新生成容器和卷 UUID、文件编号及根目录时间，Windows 归档标记不保留。
    两个命令均须使用本机绝对路径，只新建 .apfs 文件，不覆盖已有文件。保留源镜像和改动文件，不写入物理盘。
    index 另存整个已打开的目录清单。包含文件名，不包含文件正文。只在独立位置保存。
    index-device 只读核对整个物理分区两遍，可能耗时较长。--expected-partition 核对整个分区的 SHA-256。
    请在另一块固定 NTFS 磁盘上指定新 .apfsidx 的绝对路径，另行保管索引摘要。索引不能代替备份。
    stat 查看四种原始时间、Unix 属性及同一文件对象的可见路径。默认最多列 250 条。
    tags 只查看一个文件或文件夹自身的 Finder 标签。历史或受限目录读取标签需 --allow-partial。
    仅比对两遍标签原文，不读文件正文。色码来自属性记录，可能与 Finder 当前显示不同。
    browse 离线浏览 .apfsindex，不接入原盘。--find 会在所选目录和子目录中搜索。
    --kind 可选 all / images / videos / audio / documents / files / folders / issues / aliases / gaps / conflicts。
    --limit 默认列出前 250 条，0 只看摘要。条数限制不影响总数。图片和视频仅按后缀识别。
    --expected 比对单文件、按段号拼接的全部原文件或稀疏包成员摘要。--logical 比对含填零的逻辑扇区。
    仅凭稀疏包目录无法区分空白和此前丢失的分片。请用可信的原始镜像 SHA-256 核对 --logical。
    list 仅查 Windows 设备清单，未开放的 APFS 分区只列编号和原因，不提供 --device 参数。
    inspect 列出可用空间和核对预算。space 按选定卷对照容器位图、已知索引引用和文件区段。
    space 及 --check-space 最多额外读取 512 MiB 管理数据，另有来源稳定性检查。
    空间结果只适用于本次视图。核对没有完成时，--check-space 会阻止后续动作。
    attach 在当前 Windows 登录会话中启动独立挂载，默认只读。成功后可以关闭命令窗口。
    --create-workspace 在本机固定 NTFS 盘上新建改动文件。请给出完整路径，已有文件不会被覆盖。
    --workspace 打开之前保存的改动文件。示例或单个平面镜像的当前卷每次都会重读完整原镜像。
    设备工作区为实验功能。需先用 index-device 生成索引，提供当时独立保存的 --expected-index 摘要。
    索引及日志须位于与源盘独立的本机固定 NTFS 盘上。使用未更改的当前卷，不能同时从别处写入来源。
    设备仅按访问位置复核，不会再次双读整个分区。编辑只存入工作区，Windows 盘符显示本地可用空间。
    保留源盘、索引、改动文件和独立摘要。卸载设备工作区必须指定 --session，重开需要本次卸载的工作区摘要。
    继续编辑时可用上次卸载的 --device-receipt 一次提供两项摘要。请单独保存最新回执，注意命令行历史。
    回执无法证明来源或排除回退。仍须选择原分区与卷，重开时核对索引及日志，不能与手填摘要混用。
    recover-device --preview 只读预览设备工作区。原工作区完整摘要包含未提交尾部，无法排除旧版本回退。
    另存时用 --expected-workspace 提供此次预览的原件摘要，用 --to 指定新工作区。仅保留完整提交。
    保留原件，复核后再用副本及副本摘要重开。预览、另存均不挂载，不修改原件。
    卸载工作区后，workspace-check 核对当前提交和所有有效数据块，估算另存大小。
    加 --workspace-digest 会读取完整日志并报告当前 SHA-256，不能证明日志未回退。优先使用独立保存的卸载回执。
    workspace-compact 将当前版本另存到全新的改动文件，并逐块核验。原文件保留，新文件仍需要原镜像。
    workspace-recover 仅处理末尾有可识别未提交记录的离线工作区。--preview 完整读回检查并列出可恢复的部分，
    不创建文件。执行时可用 --expected-workspace 核对含尾部的原件 SHA-256。副本保留历史，可能缺少最后的编辑。
    drives 列出本程序可核实的后台挂载。卸载前请先关闭正在使用该盘的文件，并确认复制已完成。
    --save-image 会先检查目标，再卸载指定会话并核对最终改动。仅适用于本程序创建的标准新卷。
    另存失败时盘符可能已卸载，请保留原镜像和工作区。可使用 save-image 单独重试。
    detach 只卸载本程序的后台盘符。脚本请传入 attach 返回的 --session UUID，避免盘符复用时卸载其他会话。
    卸载盘符后，请按 Windows 提示安全移除外接设备。
    mount 只在该进程存活时保持挂载。按 Enter 或 Ctrl+C 卸载。
    双盘模式用 --reference-drive 指定对照盘符，对照版本选法与 diff 相同，两个只读盘成组卸载。
    --resource-streams 对两个盘符同时生效。仅显示可读普通文件的独立可读分支，压缩文件只提供正文。
    复制工具或目标文件系统可能不保留命名流。需要单独保存并核对资源分支时，请使用 apfs copy。
    历史或受限版本需要 --allow-partial。--check-space 仅适用于单盘挂载。
    此工具不修复、不写入源分区，也不跟随卷内的符号链接。
    WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos
    https://github.com/winfsp/winfsp
    """;
    readonly Dictionary<string,string> values=new(StringComparer.Ordinal);
    public List<string> Paths {get;}=[];
    public List<string> Segments {get;}=[];
    public List<PreviousBatch> Batches {get;}=[];
    public IReadOnlyCollection<int>? Items {get;}
    public string Command {get;}
    public DeviceRecoveryRequest? Recovery {get;}
    public DeviceWorkspaceReceipt? DeviceReceipt {get;}
    public bool Json=>Has("json");
    public bool Quiet=>Has("quiet");
    public bool Accept=>Has("allow-partial");
    public PathMode LookupMode {get;}
    static string DiskSizes=>string.Join("、",NativeVolumes.DiskSizesMiB);
    static string NativeSizes=>string.Join("、",NativeVolumes.SizesMiB);
    static string Sizes=>string.Join("、",NativeImages.SizesMiB);
    public static void Usage()=>Console.WriteLine(Help);
    public Options(string[] args)
    {
        Command=args.Length==0?"help":args[0];
        if(Command is "help" or "--help" or "-h"){Command="help";return;}
        var commandOptions=Command switch
        {
            "list" or "check" or "drives"=>"",
            "detach"=>"drive session save-image size-mib",
            "attach"=>"drive volume-name allow-partial resource-streams create-workspace workspace partition-index expected-index expected-workspace device-receipt",
            "workspace-check"=>"workspace workspace-digest",
            "workspace-compact"=>"workspace to",
            "workspace-recover"=>"workspace to preview expected-workspace",
            "create-image"=>"to size-mib label",
            "new-drive"=>"to size-mib label drive disk-image sector-size",
            "resume-drive"=>"image expected to drive disk-image",
            "continue-drive"=>"image expected to drive history-key",
            "save-image"=>"image workspace to size-mib expected-workspace",
            "space"=>"within-budget",
            "inspect"=>"snapshots",
            "image-check"=>"image demo expected logical",
            "tree"=>"path recursive find",
            "stat"=>"path limit",
            "tags"=>"path allow-partial",
            "index"=>"to",
            "index-device"=>"device volume to expected-partition",
            "recover-device"=>"device volume partition-index expected-index workspace preview to expected-workspace",
            "browse"=>"index expected path recursive find kind limit",
            "diff"=>"from-checkpoint from-snapshot from-volume rows find report hash-pair allow-partial",
            "hash"=>"path expected attribute",
            "verify"=>"path manifest expected preview repeat allow-partial report",
            "verify-local"=>"path local read preview repeat allow-partial report rows save to attributes",
            "candidates"=>"path manifest expected preview read allow-partial report to items",
            "copy"=>"path to allow-partial attributes against expected",
            "compare"=>"path attributes against expected",
            "audit"=>"folder expected",
            "coverage"=>"against expected baseline read repeat all-copies rows report",
            "mount"=>"drive from-checkpoint from-snapshot from-volume reference-drive allow-partial resource-streams",
            _=>throw new ArgumentException("未知命令。运行 apfs help 查看用法。")
        };
        var allowed=new HashSet<string>(("quiet json "+commandOptions).Split(' ',StringSplitOptions.RemoveEmptyEntries));
        if(allowed.Contains("path") || allowed.Contains("hash-pair"))allowed.Add("path-mode");
        bool writingImage=Command is "create-image" or "save-image" or "new-drive" or "resume-drive" or "continue-drive";
        if(!writingImage && Command is not ("list" or "audit" or "coverage" or "check" or "image-check" or "index-device" or "recover-device" or "browse" or "drives" or "detach"))
        {
            allowed.UnionWith("device image demo partition checkpoint volume".Split(' '));
            if(Command!="inspect")allowed.Add("snapshot");
            if(Command is not ("inspect" or "space" or "diff"))allowed.Add("check-space");
        }
        if(!writingImage && allowed.Contains("image"))allowed.Add("segment");
        bool maintenance=Command is "workspace-check" or "workspace-compact" or "workspace-recover";
        if(maintenance)allowed.ExceptWith(["device","snapshot","segment","check-space"]);
        string? beforeFolder=null;
        for(int i=1;i<args.Length;i++)
        {
            string arg=args[i];
            if(!arg.StartsWith("--",StringComparison.Ordinal) || !allowed.Contains(arg[2..]))
                throw new ArgumentException("未知或不适用的选项 "+arg);
            var key=arg[2..];
            string value="1";
            if(key is not ("json" or "quiet" or "disk-image" or "recursive" or "snapshots" or "demo" or "attributes" or "allow-partial" or
                "workspace-digest" or "preview" or "repeat" or "read" or "all-copies" or "check-space" or "within-budget" or "from-volume" or "resource-streams"))
            {
                if(++i>=args.Length || args[i].StartsWith("--",StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i]))
                    throw new ArgumentException(arg+" 需要一个值。");
                value=args[i];
            }
            // Validate raw Windows spellings before an image, receipt or
            // physical source can be opened. --path and --hash-pair are APFS names.
            if(key is "image" or "segment" or "index" or "manifest" or "local" or "against" or "folder" or "report" or "to")
                Apfs.Core.WindowsNames.RequireLocalSpelling(value,file:key is "segment" or "index" or "manifest");
            if(key is "workspace" or "create-workspace" || (maintenance || Command=="recover-device") && key=="to")
            {
                Apfs.Core.WindowsNames.RequireLocalSpelling(value,file:true);
                if(!Path.IsPathFullyQualified(value) || !value.EndsWith(".apfswork",StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("请使用 .apfswork 文件的本机绝对路径。");
            }
            if(key=="path")Paths.Add(value);
            else if(key=="segment")
            {
                if(Get("image") is not {} first)
                    throw new ArgumentException("请先用 --image 指定第一段，再按顺序列出 --segment。");
                if(Segments.Count>=Session.MaxImageSegments-1)
                    throw new ArgumentException($"分段镜像最多支持 {Session.MaxImageSegments} 段。");
                if(value.Equals(first,StringComparison.OrdinalIgnoreCase) || Segments.Contains(value,StringComparer.OrdinalIgnoreCase))
                    throw new ArgumentException("同一个镜像段不能重复指定。");
                Segments.Add(value);
            }
            else if(key=="against")
            {
                if(Batches.Count>=Supplement.MaxBatches)throw new ArgumentException($"最多指定 {Supplement.MaxBatches} 个旧批次。");
                if(Batches.Count>0 && beforeFolder!=null)throw new ArgumentException("多批核对时，请将 --expected 写在对应的 --against 之后。");
                Batches.Add(new(Path.GetFullPath(value),beforeFolder));
            }
            else if(key=="expected" && Command is "copy" or "compare" or "coverage")
            {
                if(value.Length!=64 || !value.All(char.IsAsciiHexDigit))
                    throw new ArgumentException("--expected 需要完整的 SHA-256。");
                if(Batches.Count==0 && beforeFolder==null)beforeFolder=value;
                else if(Batches.Count>0 && Batches[^1].Expected==null)Batches[^1]=Batches[^1] with {Expected=value};
                else throw new ArgumentException("一个旧批次只能给出一次 --expected。");
            }
            else if(!values.TryAdd(key,value))throw new ArgumentException("选项重复 "+arg);
        }
        LookupMode=Get("path-mode") switch
        {
            null or "auto"=>PathMode.Auto,
            "original"=>PathMode.Original,
            "virtual"=>PathMode.Virtual,
            _=>throw new ArgumentException("--path-mode 请选择 auto、virtual 或 original。")
        };
        if(Has("path-mode") && Paths.Count==0 && !Has("hash-pair"))
            throw new ArgumentException("--path-mode 需配合 --path 或 --hash-pair 使用。");
        if(Command is "list" or "check" or "drives")return;
        if(Command=="index-device")
        {
            Id("device");
            Session.ValidatePartitionIndexRequest(Id("volume"),
                Get("to")??throw new ArgumentException("请用 --to 指定新 .apfsidx 文件。"),Get("expected-partition"));
            return;
        }
        if(Command=="recover-device")
        {
            Id("device");
            Recovery=new(Id("volume"),
                Get("partition-index")??throw new ArgumentException("请用 --partition-index 指定分区索引。"),
                Get("expected-index")??throw new ArgumentException("请提供独立保存的 --expected-index 摘要。"),
                Get("workspace")??throw new ArgumentException("请用 --workspace 指定原工作区。"),
                Get("to"),Get("expected-workspace"));
            Recovery.Validate(!Has("preview"));
            return;
        }
        if(writingImage){ValidateImage();return;}
        if(Command=="detach")
        {
            if(!Has("drive"))throw new ArgumentException("请用 --drive 指定要卸载的后台盘符。");
            ValidateLetter(Get("drive"));
            if(Get("session") is string session && (!Guid.TryParse(session,out var guid) || guid==Guid.Empty))
                throw new ArgumentException("--session 需要非空会话 UUID。");
            if(Has("save-image"))
            {
                if(!Has("session"))throw new ArgumentException("卸载并另存时请用 --session 指定挂载会话。");
                ValidateImage();
            }
            else if(Has("size-mib"))throw new ArgumentException("卸载时 --size-mib 需要配合 --save-image 使用。");
            return;
        }
        if(Command=="browse")
        {
            if(!Has("index") || Paths.Count>1)
                throw new ArgumentException("请用 --index 指定目录文件，最多选择一条 --path。");
            if(Has("limit") && Number("limit") is null or >1_000_000)
                throw new ArgumentException("--limit 请使用 0 到 1000000 的整数。");
            if(Get("kind") is {} kind && !Enum.GetNames<Apfs.Export.IndexFilter>().Any(n=>n.ToLowerInvariant()==kind))
                throw new ArgumentException("未知的离线目录筛选类别。");
            if(Get("find") is {Length:>1024})throw new ArgumentException("搜索文字过长。");
            if(Get("expected") is {} pin && (pin.Length!=64 || !pin.All(char.IsAsciiHexDigit)))
                throw new ArgumentException("请提供完整的 SHA-256。");
            return;
        }
        if(Command=="coverage")
        {
            if(Batches.Count==0 || beforeFolder!=null)
                throw new ArgumentException("请用 --against 指定批次，--expected 写在对应的批次之后。");
            if(Has("baseline") && (Number("baseline") is not ulong n || n<1 || n>(ulong)Batches.Count))
                throw new ArgumentException("--baseline 必须是已选批次序号，从 1 开始。");
            if(!Has("read") && (Has("repeat") || Has("all-copies")))
                throw new ArgumentException("--repeat 和 --all-copies 需要 --read。");
            if(Get("rows") is not (null or "all" or "summary" or "issues"))
                throw new ArgumentException("请选择 summary、all 或 issues。");
            return;
        }
        if(Command=="audit")
        {
            if(!Has("folder"))throw new ArgumentException("请用 --folder 指定含核对记录的批次文件夹。");
            return;
        }
        if(Command=="image-check" && Has("image")==Has("demo"))throw new ArgumentException("请用 --image 选择一个镜像文件，或使用 --demo。");
        if(new[]{"image","device","demo"}.Count(Has)!=1)throw new ArgumentException("请指定一个来源，使用 --image、--device 或 --demo。");
        if(Get("volume-name") is {} volumeName &&
            (Has("demo") || Segments.Count!=0 || new[]{"partition","volume","snapshot","checkpoint","check-space",
             "resource-streams","allow-partial","workspace","create-workspace","partition-index","expected-index",
             "expected-workspace","device-receipt"}.Any(Has) ||
             Apfs.Core.WindowsNames.HasDisplayControl(volumeName) || System.Text.Encoding.UTF8.GetByteCount(volumeName)>256))
            throw new ArgumentException("--volume-name 只接受当前只读镜像或设备上的完整卷名，不能同时指定其他版本、工作区或读取选项。");
        if(Paths.Count>1 && Command is not ("copy" or "compare") || (Command is "hash" or "tags" or "copy" or "compare") && Paths.Count==0)
            throw new ArgumentException("请正确指定 --path。只有 copy 和 compare 支持多个路径。");
        if(Command=="tags" && Paths[0].Length>31999)throw new ArgumentException("指定的卷内路径过长。");
        if(Command=="copy" && !Has("to"))throw new ArgumentException("校验复制需要指定 --to。");
        if(Command=="index" && !Has("to"))throw new ArgumentException("保存离线目录需要指定 --to。");
        if(Command=="stat" && Has("limit") && Number("limit") is null or >1_000_000)
            throw new ArgumentException("--limit 请使用 0 到 1000000 的整数。");
        if(maintenance && !Has("workspace"))throw new ArgumentException("请用 --workspace 指定已有改动文件。");
        if(Command=="workspace-recover" && Get("expected-workspace") is string expectedLog &&
            (Has("preview") || expectedLog.Length!=64 || !expectedLog.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("恢复前可用 --preview 检查，执行时可提供完整的 --expected-workspace SHA-256。");
        if(Command is "workspace-compact" or "workspace-recover")
        {
            if(!Has("to"))throw new ArgumentException("请用 --to 指定新的 .apfswork 文件。");
            if(string.Equals(Get("to"),Get("workspace"),StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("另存路径不能与原工作区相同。");
        }
        bool indexed=Command=="attach" && (Has("device-receipt") || Has("partition-index") || Has("expected-index") || Has("expected-workspace") ||
            Has("device") && (Has("workspace") || Has("create-workspace")));
        if(indexed)
        {
            Id("device");
            if(Has("partition") || Has("checkpoint") || Has("workspace")==Has("create-workspace") ||
                Has("snapshot") || Has("resource-streams") || Has("allow-partial") || Segments.Count!=0)
                throw new ArgumentException("设备工作区只支持当前卷。请明确选择新建或用原摘要重开。");
            if(Get("device-receipt") is {} code)
            {
                if(!Has("workspace") || Has("expected-index") || Has("expected-workspace"))
                    throw new ArgumentException("设备回执只用于重开原工作区，不能同时手填摘要。");
                DeviceReceipt=DeviceWorkspaceReceipt.Parse(code);
                if(DeviceReceipt.PartitionId!=Id("device") || DeviceReceipt.VolumeId!=Id("volume"))
                    throw new ArgumentException("设备回执与指定分区或卷不符。");
            }
            DriveRequest.ValidateDeviceWorkspace(Id("volume"),
                Get("partition-index")??throw new ArgumentException("请选择 --partition-index 分区索引。"),
                DeviceReceipt?.IndexSha256??Get("expected-index")??throw new ArgumentException("请提供独立保存的 --expected-index 摘要。"),
                (Get("workspace")??Get("create-workspace"))!,Has("create-workspace"),
                DeviceReceipt?.WorkspaceSha256??Get("expected-workspace"));
        }
        else if(Has("workspace") || Has("create-workspace"))
        {
            if(Has("workspace") && Has("create-workspace"))
                throw new ArgumentException("新建和重开工作区请选择其中一种。");
            if(Has("device") || Segments.Count>0 || Has("allow-partial") || Has("snapshot") || Has("resource-streams"))
                throw new ArgumentException("本地工作区只支持单个平面镜像或内置示例。不能启用受限版本、快照或资源分支。");
        }
        if(Command=="mount")
        {
            if(Has("reference-drive")!=(Has("from-checkpoint") || Has("from-snapshot") || Has("from-volume")))
                throw new ArgumentException("双盘挂载需要同时指定 --reference-drive 和对照版本。");
            if(Has("reference-drive") && Has("check-space"))
                throw new ArgumentException("--check-space 只适用于单盘挂载，不会同时检查两个目录。");
        }
        if(Command=="diff" || Has("reference-drive"))
        {
            if(Has("from-volume")== (Has("from-checkpoint") || Has("from-snapshot")) ||
               Has("from-volume") && !Has("snapshot"))
                throw new ArgumentException("请指定对照检查点或快照。--from-volume 只能单独用于当前已选快照。");
        }
        if(Command=="diff")
        {
            if(Get("rows") is not (null or "all" or "attention" or "reference" or "current" or "fields" or "issues"))
                throw new ArgumentException("不支持的 --rows 筛选项。");
            if(Accept && !Has("hash-pair"))throw new ArgumentException("只有正文复读才需要 --allow-partial。");
        }
        if(Command=="verify-local")
        {
            if(Paths.Count!=1 || !Has("local"))throw new ArgumentException("verify-local 需指定一个 --path 和 --local。");
            if(Has("read") && Has("preview") || !Has("read") && (Has("repeat") || Accept))
                throw new ArgumentException("正文核对使用 --read，不能同时使用 --preview。");
            if(Get("rows") is not (null or "all" or "summary" or "different" or "issues"))
                throw new ArgumentException("请选择 summary、all、different 或 issues。");
            if(Get("save") is not (null or "missing" or "different" or "both") || Has("save")!=Has("to") ||
                Has("save") && !Has("read") || Has("attributes") && !Has("save"))
                throw new ArgumentException("另存需要 --read --save missing|different|both --to DIR，可加 --attributes。");
        }
        if(Command=="verify" && (Paths.Count!=1 || !Has("manifest") || Has("preview") && Has("repeat")))
            throw new ArgumentException("verify 需要 --path 和 --manifest。预检与复读选项不能同时使用。");
        if(Command=="candidates")
        {
            if(Paths.Count!=1 || !Has("manifest"))
                throw new ArgumentException("独立核对需要 --path 和 --manifest。");
            if(Has("read") && (Has("preview") || !Has("expected") || !Accept))
                throw new ArgumentException("实际读取需要 --read、--expected 和 --allow-partial，不能与 --preview 同时使用。");
            if(Has("to") && !Has("read"))throw new ArgumentException("另存前必须明确指定 --read。");
            if(Get("items") is string numbers)Items=ParseItems(numbers);
        }
        if((Command=="compare" || Command=="copy" && beforeFolder!=null) && Batches.Count==0)
            throw new ArgumentException("请用 --against 指定以前的批次目录。");
        if(Get("expected") is string s && (s.Length!=64 || !s.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("--expected 需要完整的 SHA-256。");
        if(Get("logical") is string logical && (logical.Length!=64 || !logical.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("--logical 需要完整的 SHA-256。");
        ValidateLetter(Get("drive"));
        ValidateLetter(Get("reference-drive"));
        if(Get("drive") is string a && Get("reference-drive") is string b &&
            char.ToUpperInvariant(a[0])==char.ToUpperInvariant(b[0]))throw new ArgumentException("两个版本需要不同的盘符。");
        foreach(var k in new[]{"device","volume"})
            if(Get(k) is string id && (!Guid.TryParse(id,out var guid) || Command=="attach" && guid==Guid.Empty))
                throw new ArgumentException("--"+k+" 需要有效的 UUID。");
        foreach(var k in new[]{"partition","checkpoint","snapshot","from-checkpoint","from-snapshot"})
            if(Has(k) && Number(k) is null or 0)throw new ArgumentException("--"+k+" 需要正整数。");
        if(Number("partition")>16384)throw new ArgumentException("分区号过大。");
        if(Command=="attach" && Has("partition") && (Has("device") || Has("demo") && Number("partition")!=1))
            throw new ArgumentException("--device 已指定分区，示例只有第一个分区。");
    }
    Guid Id(string key)
    {
        if(Get(key) is not {Length:36} value || !Guid.TryParseExact(value,"D",out var id) || id==Guid.Empty ||
            !value.Equals(id.ToString("D"),StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"--{key} 需要带连字符的非空 UUID。");
        return id;
    }
    void ValidateImage()
    {
        // Pass the exact spelling through. The reader owns handle-based
        // validation and creation. Never expand a relative or device path.
        string FilePath(string key,string extension)
        {
            string path=Get(key)??throw new ArgumentException($"请用 --{key} 指定 {extension} 文件。");
            WindowsNames.RequireLocalSpelling(path,file:true);
            if(path.Length<4 || !char.IsAsciiLetter(path[0]) || path[1]!=':' || path[2]!='\\' ||
                path.AsSpan(2).ContainsAny(':','/') || WindowsNames.HasDisplayControl(path) ||
                !path.EndsWith(extension,StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"--{key} 需要本机 {extension} 文件的绝对路径。");
            var parts=path[3..].Split('\\');
            var invalid=Path.GetInvalidFileNameChars();
            if(parts.Length>256 || parts.Any(p=>p.Length is 0 or >255 || p is "." or ".." ||
                char.IsWhiteSpace(p[0]) || char.IsWhiteSpace(p[^1]) || p.IndexOfAny(invalid)>=0 ||
                p.EnumerateRunes().Any(r=>r==Rune.ReplacementChar) || WindowsNames.Reserved(p) ||
                p.EndsWith(".sparsebundle",StringComparison.OrdinalIgnoreCase)) ||
                parts[^1][..^extension.Length] is "" or [..,'.' or ' '])
                throw new ArgumentException($"--{key} 的路径含有无效或不明确的文件名。");
            return path;
        }

        string target=FilePath(Command=="detach"?"save-image":"to",Has("disk-image")?".img":".apfs");
        if(Command is "resume-drive" or "continue-drive")
        {
            string original=FilePath("image",Has("disk-image")?".img":".apfs");
            if(Get("history-key") is {} historyKey && (historyKey.Length!=208 ||
                !historyKey.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
                throw new ArgumentException("请用 --history-key 提供卸载时保存的 208 字符接续凭据。");
            if(Get("expected") is not {Length:64} pin || !pin.All(char.IsAsciiHexDigit))
                throw new ArgumentException("请用 --expected 提供上次卸载时保存的镜像 SHA-256。");
            if(!Has("drive"))throw new ArgumentException("请用 --drive 指定可用盘符。");
            ValidateLetter(Get("drive"));
            if(original.Equals(target,StringComparison.OrdinalIgnoreCase) ||
                original.Equals(NativeVolumes.BasePath(target),StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请选择不与上一版镜像重名的新目标和底本。");
            return;
        }
        if(Command=="new-drive")
        {
            if(!Has("drive"))throw new ArgumentException("请用 --drive 指定可用盘符。");
            ValidateLetter(Get("drive"));
            if(Number("size-mib") is not ulong nativeSize || nativeSize>int.MaxValue ||
                !NativeVolumes.SizesMiB.Contains((int)nativeSize))
                throw new ArgumentException($"--size-mib 请选择 {NativeSizes} 中的整数。");
            if(Has("sector-size") && (!Has("disk-image") || Get("sector-size") is not ("512" or "4096")))
                throw new ArgumentException("--sector-size 只适用于新的 .img 磁盘镜像，可选 512 或 4096。");
            if(Has("disk-image"))_=NativeVolumes.MinimumDiskFreeBytes((int)nativeSize);
        }
        if(Has("size-mib") || Command=="create-image")
        {
            if(Number("size-mib") is not ulong size || size>int.MaxValue || !NativeImages.SizesMiB.Contains((int)size))
                throw new ArgumentException($"--size-mib 请选择 {Sizes} 中的整数。");
        }
        if(Get("label") is string label && (char.IsWhiteSpace(label[0]) || char.IsWhiteSpace(label[^1]) ||
            WindowsNames.HasDisplayControl(label) || label.AsSpan().ContainsAny('/','\\',':') ||
            new UTF8Encoding(false,true).GetByteCount(label)>255))
            throw new ArgumentException("--label 需要有效卷标，不得含首尾空白、控制字符、路径分隔符或冒号，UTF-8 编码最多 255 字节。");
        if(Command is "create-image" or "detach" or "new-drive")return;
        string image=FilePath("image",".apfs");
        FilePath("workspace",".apfswork");
        if(string.Equals(image,target,StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择与原镜像不同的新文件名。");
        if(Get("expected-workspace") is string hash && (hash.Length!=64 || !hash.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("--expected-workspace 需要完整的 SHA-256。");
    }

    static void ValidateLetter(string? value)
    {
        if(value!=null && (value.Length is <1 or >2 || value.Length==2 && value[1]!=':' ||
            !char.IsAsciiLetter(value[0]) || char.ToUpperInvariant(value[0])<'D'))
            throw new ArgumentException("请选择 D 到 Z 之间的盘符。");
    }
    static HashSet<int> ParseItems(string value)
    {
        static int Row(string raw)
        {
            if(raw.Length is >0 and <=6 && int.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out var id) &&
                id>0 && id<=300000)return id;
            throw new ArgumentException("--items 仅接受 1 至 300000 之间的清单编号，多个编号用逗号分开。");
        }
        var result=new HashSet<int>();
        foreach(string part in value.Split(','))
        {
            var limits=part.Split('-');
            if(limits.Length>2)throw new ArgumentException("--items 的编号范围无效。");
            int start=Row(limits[0]),end=limits.Length==2?Row(limits[1]):start;
            if(end<start)throw new ArgumentException("--items 的起始编号不能大于结束编号。");
            for(int i=start;i<=end;i++)
                if(!result.Add(i))throw new ArgumentException("--items 存在重复编号或重叠范围。");
        }
        return result;
    }
    public bool Has(string key)=>values.ContainsKey(key);
    public string? Get(string key)=>values.GetValueOrDefault(key);
    public ulong? Number(string key)=>ulong.TryParse(Get(key),NumberStyles.None,CultureInfo.InvariantCulture,out var value)?value:null;
}
