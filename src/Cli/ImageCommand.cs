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
        if(opt.Has("preview") || opt.Has("review-id"))return RecoveryCommand();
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

    static int RecoveryCommand()
    {
        bool en=System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName!="zh";
        string image=opt.Get("image")!,workspace=opt.Get("workspace")!;
        string caution=en?
            "The journal may be older than your last edits. Keep both originals. The copy can contain deleted files.":
            "无法确认工作区是否包含最后一次编辑。请保留两份原件，副本可能包含已删除的文件。";
        if(opt.Has("preview"))
        {
            var review=NativeImages.ReviewRevision(image,workspace,Token,ImageProgress());
            Emit(new {type=opt.Command,preview=true,preserveVolume=true,freshnessUnknown=true,
                    mayContainDeletedData=true,review},
                en?$"Recovery preview of {review.Label}. No file was created.":
                    $"恢复预览  {review.Label}。没有创建文件。");
            if(!opt.Json)
            {
                Console.WriteLine(en?
                    $"Journal version {review.Generation}, {review.Files:N0} files, {review.Folders:N0} folders.":
                    $"工作区版本 {review.Generation}，{review.Files:N0} 个文件，{review.Folders:N0} 个文件夹。");
                Console.WriteLine(en?$"Allow {review.MinimumFreeBytes:N0} bytes of free space.":
                    $"本机需要预留 {review.MinimumFreeBytes:N0} 字节可用空间。");
                Console.WriteLine(caution);
                Console.WriteLine(en?"After review, replace --preview with --to, a new absolute .apfs path and this option.":
                    "核对后去掉 --preview，用 --to 指定新 .apfs 文件的绝对路径，并加上下面的选项。");
                Console.WriteLine("--review-id "+review.ReviewId);
            }
            return 0;
        }
        string reviewId=opt.Get("review-id")!.ToUpperInvariant();
        var result=NativeImages.RecoverRevision(image,workspace,opt.Get("to")!,reviewId,Token,ImageProgress());
        Emit(new {type=opt.Command,recovery=true,reviewId,preserveVolume=true,freshnessUnknown=true,
                mayContainDeletedData=true,result},
            en?$"Saved a recovery copy at {result.Path}.":$"恢复副本已保存到 {result.Path}。");
        if(!opt.Json)
        {
            Console.WriteLine(caution);
            Console.WriteLine("SHA-256  "+result.Sha256);
        }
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
