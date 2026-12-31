using System.Globalization;
using System.Text;
using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
namespace Apfs.Cli;

internal sealed class Options
{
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
    // The suffix selects the parser only. It cannot establish GPT validity.
    internal bool DiskRevision=>(Command=="edit-drive" || Command=="save-image" && Has("preserve-volume")) &&
        Get("image")?.EndsWith(".img",StringComparison.OrdinalIgnoreCase)==true;
    public bool Accept=>Has("allow-partial");
    public PathMode LookupMode {get;}
    static string NativeSizes=>string.Join("、",NativeVolumes.SizesMiB);
    static string Sizes=>string.Join("、",NativeImages.SizesMiB);
    internal static HashSet<string> Allowed(string command,out bool writingImage,out bool maintenance)
    {
        var commandOptions=command switch
        {
            "list" or "check" or "drives"=>"",
            "detach"=>"drive session save-image size-mib",
            "attach"=>"drive volume-name allow-partial resource-streams create-workspace workspace partition-index expected-index expected-workspace device-receipt",
            "workspace-check"=>"workspace workspace-digest",
            "workspace-compact"=>"workspace to",
            "workspace-recover"=>"workspace to preview expected-workspace",
            "create-image"=>"to size-mib label sparse",
            "new-drive"=>"to size-mib label drive disk-image sector-size",
            "edit-drive"=>"image expected to preview drive",
            "resume-drive"=>"image expected to drive disk-image",
            "continue-drive"=>"image expected to drive history-key",
            "save-image"=>"image workspace to size-mib expected-workspace sparse fit preserve-volume preview review-id",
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
        writingImage=command is "create-image" or "save-image" or "new-drive" or "edit-drive" or "resume-drive" or "continue-drive";
        if(!writingImage && command is not ("list" or "audit" or "coverage" or "check" or "image-check" or "index-device" or "recover-device" or "browse" or "drives" or "detach"))
        {
            allowed.UnionWith("device image demo partition checkpoint volume".Split(' '));
            if(command!="inspect")allowed.Add("snapshot");
            if(command is not ("inspect" or "space" or "diff"))allowed.Add("check-space");
        }
        if(!writingImage && allowed.Contains("image"))allowed.Add("segment");
        maintenance=command is "workspace-check" or "workspace-compact" or "workspace-recover";
        if(maintenance)allowed.ExceptWith(["device","snapshot","segment","check-space"]);
        return allowed;
    }

    public Options(string[] args)
    {
        if(args.Length==0)throw new ArgumentException("Missing command.",nameof(args));
        Command=args[0];
        var allowed=Allowed(Command,out var writingImage,out var maintenance);
        string? beforeFolder=null;
        for(int i=1;i<args.Length;i++)
        {
            string arg=args[i];
            if(!arg.StartsWith("--",StringComparison.Ordinal) || !allowed.Contains(arg[2..]))
                throw new ArgumentException("未知或不适用的选项 "+arg);
            var key=arg[2..];
            string value="1";
            if(key is not ("json" or "quiet" or "disk-image" or "sparse" or "fit" or "preserve-volume" or "recursive" or "snapshots" or "demo" or "attributes" or "allow-partial" or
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

        if(Command=="save-image" && (Has("preview") || Has("review-id")))
        {
            if(!Has("preserve-volume") || Has("expected-workspace") || Has("size-mib") || Has("fit") || Has("sparse"))
                throw new ArgumentException("Recovery needs --preserve-volume without a saved check or sizing options.");
            if(Has("preview"))
            {
                if(Has("to") || Has("review-id"))
                    throw new ArgumentException("Leave out --to and --review-id for a read-only review.");
                FilePath("image",DiskRevision?".img":".apfs");
                FilePath("workspace",".apfswork");
                return;
            }
            if(Get("review-id") is not {Length:64} id || !id.All(char.IsAsciiHexDigit) || id.All(c=>c=='0'))
                throw new ArgumentException("Use the complete --review-id from the recovery preview.");
        }
        string target=FilePath(Command=="detach"?"save-image":"to",Has("disk-image") || DiskRevision?".img":".apfs");
        if(Command=="edit-drive")
        {
            string source=FilePath("image",DiskRevision?".img":".apfs");
            if(Has("drive")==Has("preview"))
                throw new ArgumentException("Choose --preview to check or --drive LETTER to start editing.");
            ValidateLetter(Get("drive"));
            if(Get("expected") is {} check && (check.Length!=64 || !check.All(char.IsAsciiHexDigit) ||
                check.All(c=>c=='0')))throw new ArgumentException("Use the full original SHA-256 with --expected.");
            if(source.Equals(target,StringComparison.OrdinalIgnoreCase) ||
                source.Equals(NativeVolumes.BasePath(target),StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a separate filename for the edited copy.");
            return;
        }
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
        if(Has("preserve-volume"))
        {
            if(Has("size-mib") || Has("fit") || Has("sparse"))
                throw new ArgumentException("--preserve-volume 需要保留完整容量，不能同时调整容量或使用稀疏输出。");
            if(!Has("review-id") && (Get("expected-workspace") is not {Length:64} check || check.All(c=>c=='0')))
                throw new ArgumentException("--preserve-volume 需要用 --expected-workspace 指定上次卸载时保存的校验值。");
        }
        if(Has("fit") && Has("size-mib"))throw new ArgumentException("自动选容量 --fit 不能与指定容量 --size-mib 同用。");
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
        string image=FilePath("image",DiskRevision?".img":".apfs");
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
