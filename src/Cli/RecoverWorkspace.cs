using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Cli;

internal static partial class Program
{
    static int RecoverWorkspace()
    {
        var request=new DriveRequest
        {
            Demo=opt.Has("demo"),Images=DriveImages(),Partition=(int?)opt.Number("partition"),
            Volume=opt.Get("volume") is string id?Guid.Parse(id):null,Checkpoint=opt.Number("checkpoint")
        };
        string source=opt.Get("workspace")!,target=opt.Get("to")!;
        bool preview=opt.Has("preview");
        var progress=new Throttle<ScanProgress>(s=>$"{s.Step}  {s.Count:N0}"+(s.Total==null?"":$" / {s.Total:N0}"));
        var result=preview?WorkspaceRecovery.Preview(request,source,target,Token,progress):
            WorkspaceRecovery.Recover(request,source,target,opt.Get("expected-workspace"),Token,progress);
        Emit(new {type=opt.Command,preview,requiresOriginalImage=true,result},
            (preview?"仅预览，未生成文件。":"已生成并核验恢复副本。")+result.Warning);
        if(!opt.Json)
        {
            Console.WriteLine(Safe((preview?"计划保存到  ":"恢复副本  ")+target));
            Console.WriteLine($"原件 SHA-256  {result.SourceSha256}");
            Console.WriteLine($"已提交部分 SHA-256  {result.TargetSha256}");
        }
        return 0;
    }
}
