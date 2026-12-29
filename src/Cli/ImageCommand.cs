using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Cli;

internal static partial class Program
{
    static Throttle<ScanProgress> ImageProgress()=>new(p=>$"{p.Step}  {p.Count:N0}"+
        (p.Total==null?"":$" / {p.Total:N0}"));

    static async Task<int> DetachAndSave(DriveStatus expected,string destination,int? size)
    {
        Status("检查新镜像的目标位置并核实挂载会话…");
        var pair=await NativeImages.PrepareSaveAsync(expected,destination,size,Token);
        ImageResult result;
        try
        {
            Status("已卸载 "+pair.Status.Root+"，正在核对并另存…");
            result=NativeImages.SaveDetached(pair,destination,size,Token,ImageProgress());
        }
        catch
        {
            // Keep stdout reserved for the single complete success receipt.
            Console.Error.WriteLine($"已卸载 {pair.Status.Root}，另存尚未完成。请保留原镜像和工作区。"+
                $"可用 save-image 重试，指定 --expected-workspace {pair.Status.WorkspaceSha256}。");
            throw;
        }
        Emit(new {type="detached",drive=pair.Status,result},$"已卸载 {pair.Status.Root} 并核验新镜像 {result.Path}。"+
            $"共 {result.Files:N0} 个文件，{result.Folders:N0} 个文件夹。");
        ImageSummary(result);
        return 0;
    }

    static int ImageCommand()
    {
        string destination=opt.Get("to")!;
        int? size=(int?)opt.Number("size-mib");
        var progress=ImageProgress();
        var result=opt.Command=="create-image"
            ?NativeImages.Create(destination,size!.Value,opt.Get("label")??"APFS",Token,progress)
            :NativeImages.Save(opt.Get("image")!,opt.Get("workspace")!,destination,size,
                opt.Get("expected-workspace"),Token,progress);
        Emit(new {type=opt.Command,result},
            $"已新建 APFS 镜像 {result.Path}  卷标 {result.Label}  {result.Bytes:N0} 字节，"+
            $"普通文件 {result.Files:N0} 个，文件夹 {result.Folders:N0} 个。");
        ImageSummary(result);
        return 0;
    }

    static void ImageSummary(ImageResult result)
    {
        if(!opt.Json)
        {
            Console.WriteLine($"镜像 SHA-256  {result.Sha256}");
            if(result.WorkspaceSha256!=null)
            {
                Console.WriteLine($"工作区第 {result.Generation:N0} 次提交  SHA-256  {result.WorkspaceSha256}");
                Console.WriteLine("已保留源镜像和改动文件。新镜像可独立打开，容器和卷 UUID、文件编号及根目录时间已重建。");
            }
        }
    }
}
