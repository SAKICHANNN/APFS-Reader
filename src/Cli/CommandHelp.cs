using System.Globalization;
using System.Text;

namespace Apfs.Cli;

// Help is resolved before creating a source, helper, workspace or drive.
// Both languages share the same syntax and supported size lists.
internal static partial class CommandHelp
{
    const string Credit="WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos\nhttps://github.com/winfsp/winfsp";
    const string Usage="apfs help [COMMAND] [--lang en|zh]";
    sealed record Topic(string Name,string Syntax,string Detail);

    internal static int? TryRun(string[] args)
    {
        bool prefix=args.Length!=0 && args[0] is "help" or "--help" or "-h";
        bool suffix=args.Length>=2 && args[1] is "--help" or "-h";
        if(!prefix && !suffix && args.Length!=0)return null;
        bool english=CultureInfo.CurrentUICulture.TwoLetterISOLanguageName!="zh";
        string? name=!prefix && suffix?args[0]:null;
        bool language=false,quiet=false;
        for(int i=prefix?1:2;i<args.Length;i++)
        {
            if(args[i]=="--quiet" && !quiet){quiet=true;continue;}
            if(args[i]=="--lang" && !language && i+1<args.Length && args[i+1] is "en" or "zh")
            {
                language=true;
                english=args[++i]=="en";
                continue;
            }
            if(prefix && name==null && !args[i].StartsWith('-')){name=args[i];continue;}
            return Invalid(english);
        }
        bool brief=args.Length==0 || name=="start";
        Topic[] topics=[..ReadTopics(english),..DriveTopics(english)];
        if(!brief && name!=null && !topics.Any(t=>t.Name==name))return Invalid(english);
        var page=new StringBuilder().AppendLine("APFS Reader    Windows x64").AppendLine();
        if(name==null || brief)
        {
            page.AppendLine(english?"""
                Browse a Mac volume in Windows. Physical source disks stay read-only.
                Changes go into a separate local workspace or a new disk image.

                Try these without a disk or drive letter
                  apfs check
                  apfs tree --demo
                  apfs stat --demo --json

                Find a command
                  apfs help attach       Open a drive in File Explorer
                  apfs help copy         Copy files and verify the results
                  apfs help new-drive    Create a local writable APFS image
                  apfs help edit-drive   Check and edit a private image copy
                  apfs help              Show all commands
                """:"""
                在 Windows 中访问 Mac 硬盘。原盘只读，编辑保存在本机工作区或新的镜像中。

                不接硬盘、不分配盘符也能试用
                  apfs check
                  apfs tree --demo
                  apfs stat --demo --json

                按用途查看说明
                  apfs help attach       在资源管理器中打开
                  apfs help copy         复制文件并核对副本
                  apfs help new-drive    在本机新建可编辑的 APFS 镜像
                  apfs help edit-drive   检查并编辑 APFS 镜像的独立副本
                  apfs help              查看所有命令
                """);
            page.AppendLine("  "+Usage).AppendLine();
        }
        if(!brief)
        {
            foreach(var item in topics)
            {
                if(name!=null && name!=item.Name)continue;
                page.AppendLine(item.Syntax).AppendLine(item.Detail).AppendLine();
            }
            var supported=name==null?null:Options.Allowed(name,out _,out _);
            if(supported==null || supported.Contains("demo") && supported.Contains("partition"))
            {
                foreach(var line in Sources(english).EnumerateLines())
                {
                    var trim=line.TrimStart();
                    if(supported!=null && trim.StartsWith("--") &&
                        !supported.Contains(trim[2..].ToString().Split(' ')[0]))continue;
                    page.Append(line).AppendLine();
                }
                page.AppendLine();
            }
            if(supported==null || supported.Contains("path-mode"))page.AppendLine(Paths(english)).AppendLine();
            if(supported==null || supported.Contains("resource-streams"))page.AppendLine(Streams(english)).AppendLine();
            page.AppendLine(english?
                "Use --json for JSON Lines and --quiet to hide progress. Warnings go to stderr.":
                "--json 按行输出 JSON，--quiet 隐藏进度。警告写到标准错误。").AppendLine();
        }
        Console.WriteLine(page.Append(Credit).ToString().ReplaceLineEndings());
        return 0;
    }

    static int Invalid(bool english)
    {
        Console.Error.WriteLine(english?"Unknown help topic or option. Use "+Usage:"未知帮助主题或选项。用法为 "+Usage);
        return 2;
    }

    static string Sources(bool english)=>english?"""
        Common source options where supported
          --demo               Use the built-in synthetic sample.
          --image FILE         Use a local image, DMG, sparse image or .sparsebundle.
          --segment FILE       Add a DMG segment in order, up to 64 parts in total.
          --device UUID        Use a partition from list. Expect an elevation prompt.
          --partition N        Select an APFS partition in an image, starting at 1.
          --checkpoint XID     Select a container checkpoint.
          --volume UUID        Choose an APFS volume.
          --snapshot XID       Select a named snapshot by transaction ID.
          --check-space        Check allocation before proceeding, up to 512 MiB of metadata.
          --allow-partial      Accept risks of incomplete or historical metadata.
        The reader never repairs or writes the source partition and does not follow
        symbolic links inside the volume. A historical name can outlive its data.
        """:"""
        常用来源选项，具体以命令支持范围为准
          --demo               使用随附的合成示例。
          --image FILE         选择本机原始镜像、DMG、sparseimage 文件或 .sparsebundle 文件夹。
          --segment FILE       按顺序追加 DMG 分段，总计最多 64 段。
          --device UUID        选择 list 中的分区，需要管理员确认。
          --partition N        选择镜像中的 APFS 分区，从 1 开始。
          --checkpoint XID     指定容器检查点。
          --volume UUID        选择 APFS 卷。
          --snapshot XID       指定具名快照的事务编号。
          --check-space        先核对分配位图，最多额外读取 512 MiB 管理数据。
          --allow-partial      明确接受历史检查点或索引缺损风险。
        此工具不修复或写入源分区，也不跟随卷内的符号链接。历史记录对应的数据块可能已复用。
        """;

    static string Paths(bool english)=>english?"""
        Paths start at the volume root. Use / for the whole volume.
          --path-mode auto       Windows display names, case-insensitive. Stop on conflicts.
          --path-mode virtual    Exact JSON path. Use / or backslash as a separator.
          --path-mode original   Exact JSON originalPath. Only / separates components.
        Decode the JSON string first. Both exact modes preserve case and Unicode spelling.
        One mode applies to all --path arguments or the diff --hash-pair in a command.
        """:"""
        路径从卷根开始，/ 代表全部。请使用 JSON 解码后的路径。
          --path-mode auto       默认按 Windows 显示路径查找，忽略大小写，原名冲突时停止。
          --path-mode virtual    精确匹配 JSON 字段 path，分隔符可用反斜杠或 /。
          --path-mode original   精确匹配 originalPath，仅把 / 当作分隔符。
        两种精确模式都区分大小写及 Unicode 拼写。一次命令的 --path 或 diff --hash-pair 共用同一模式。
        """;

    static string Streams(bool english)=>english?"""
        --resource-streams exposes readable independent resource forks as read-only
        AFP_Resource streams. This is off by default. Compressed files expose data only.
        Copy utilities and destination file systems may drop streams. Use apfs copy
        to preserve and verify resource forks separately.
        """:"""
        --resource-streams 以只读命名流 AFP_Resource 提供独立资源分支，默认关闭。
        压缩文件只提供正文。复制工具或目标文件系统可能不保留命名流。
        需要单独保存并核对资源分支时，请使用 apfs copy。
        """;
}
