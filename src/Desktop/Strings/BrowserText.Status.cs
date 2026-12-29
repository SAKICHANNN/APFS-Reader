using Apfs.Core;

namespace Apfs.Desktop;

public static partial class BrowserText
{
    // Translate only the core's fixed descriptions. Unknown details remain
    // intact. Display text never selects a stream, path or policy.
    internal static string ContentStatus(string value)=>!UiLanguage.English?value:value switch
    {
        "可读取"=>"Readable","内联属性"=>"Inline attribute","稀疏文件"=>"Sparse file","多段文件"=>"Multiple extents",
        "内联压缩"=>"Inline compression","压缩属性流"=>"Compressed",
        "Zlib 资源分支"=>"Zlib fork","LZVN 资源分支"=>"LZVN fork","LZFSE 资源分支"=>"LZFSE fork",
        "LZBITMAP 资源分支"=>"LZBITMAP fork","存储资源分支"=>"Stored fork",
        "外置压缩头与资源分支"=>"External header and fork",
        _=>value
    };

    internal static string CatalogStatus(Catalog c)=>!UiLanguage.English?c.Quality:
        c.Snapshot!=null?c.Partial?"Partial snapshot":"Snapshot":
        c.Partial?c.Historical?"Partial history":"Partial index":c.Historical?"Historical checkpoint":"Index loaded";

    internal static string HashResults=>UiLanguage.English?"Results":"核对结果";
    internal static string LocalResults=>UiLanguage.English?"Copy results":"副本结果";
    internal static string StoppedLocal=>UiLanguage.English?
        "Reading stopped. Only the previous local comparison is available.":"来源已停读，仅可查看上次本地副本结果。";
    internal static string LastLocal=>UiLanguage.English?
        "View previous results. Press Ctrl+Shift+L to compare the selection or current folder again.":
        "查看上次本地副本结果。按 Ctrl+Shift+L 新建对照，核对所选项目或当前目录。";
    internal static string CheckLocal=>UiLanguage.English?
        "Compare the selection or this folder with a local copy  Ctrl+Shift+L":"对照所选项目或当前目录的本地副本  Ctrl+Shift+L";
    internal static string LastVersions=>UiLanguage.English?"View version comparison  Ctrl+Shift+D":"查看本次版本对照  Ctrl+Shift+D";
    internal static string BeforeCompare=>UiLanguage.English?"Disconnect the drive before comparing versions":"请先卸载本程序的盘符再对照版本";
}
