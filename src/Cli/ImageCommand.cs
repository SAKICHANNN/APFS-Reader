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
        bool sparse=opt.Has("sparse"),fit=opt.Has("fit"),preserve=opt.Has("preserve-volume");
        ImageResult result;
        if(opt.Command=="create-image")
        {
            string label=opt.Get("label")??"APFS";
            result=sparse?NativeImages.CreateSparse(destination,size!.Value,label,Token,progress):
                NativeImages.Create(destination,size!.Value,label,Token,progress);
        }
        else
        {
            string image=opt.Get("image")!,workspace=opt.Get("workspace")!;
            string? expected=opt.Get("expected-workspace");
            result=preserve?NativeImages.SaveRevision(image,workspace,destination,expected!,Token,progress):
                fit?NativeImages.SaveFitted(image,workspace,destination,sparse,expected,Token,progress):
                sparse?NativeImages.SaveSparse(image,workspace,destination,size,expected,Token,progress):
                NativeImages.Save(image,workspace,destination,size,expected,Token,progress);
        }
        Emit(preserve?new {type=opt.Command,result,preserveVolume=true,mayContainDeletedData=true}:
            fit?new {type=opt.Command,result,fit,sparse}:
            sparse?new {type=opt.Command,result,sparse}:new {type=opt.Command,result},
            $"已新建 APFS 镜像 {result.Path}  卷标 {result.Label}  {result.Bytes:N0} 字节，"+
            $"普通文件 {result.Files:N0} 个，文件夹 {result.Folders:N0} 个。");
        ImageSummary(result,preserve);
        if(sparse && !opt.Json)
            Console.WriteLine("已采用 NTFS 稀疏存储。复制到其他位置时可能需要整个镜像的容量。");
        return 0;
    }

    static void ImageSummary(ImageResult result,bool preserve=false)
    {
        if(!opt.Json)
        {
            Console.WriteLine($"镜像 SHA-256  {result.Sha256}");
            if(result.WorkspaceSha256!=null)
            {
                Console.WriteLine($"工作区第 {result.Generation:N0} 次提交  SHA-256  {result.WorkspaceSha256}");
                Console.WriteLine(preserve?
                    "原镜像和改动文件均已保留。新副本沿用原容器和卷标识，可能含有已删除的数据，请妥善保管。":
                    "已保留源镜像和改动文件。新镜像可独立打开，容器和卷 UUID、文件编号及根目录时间已重建。");
            }
        }
    }
}
