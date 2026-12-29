using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Cli;

internal static partial class Program
{
    static async Task<int> RecoverDevice()
    {
        var request=opt.Recovery??throw new ArgumentException("缺少设备工作区参数。");
        var device=SelectDevice(opt.Get("device")!);
        var service=new DeviceWorkspaces(device);
        var progress=new Throttle<ScanProgress>(p=>p.Step+(p.PercentOnly || p.Total==null?"":$"  {p.Count:N0} / {p.Total:N0}"));
        bool preview=opt.Has("preview");
        var result=preview?await service.PreviewAsync(request,cancel:Token,progress:progress):
            await service.RecoverAsync(request,cancel:Token,progress:progress);
        if(preview)Token.ThrowIfCancellationRequested();
        EmitRecovery(device.PartitionId,request,result,preview);
        return 0;
    }

    // Only called after the read channel has closed with confirmed helper exit.
    static void EmitRecovery(Guid device,DeviceRecoveryRequest request,WorkspaceRecoveryResult result,bool preview)
    {
        string line=preview?"只读预览完毕，未生成副本。":$"已另存到 {request.Destination}。原工作区已保留。";
        Emit(new {type="recover-device",device,request.Volume,request.Workspace,request.Destination,
            preview,published=!preview,result},line);
        if(opt.Json)return;
        Console.WriteLine($"原工作区 SHA-256（含未提交尾部）  {result.SourceSha256}");
        if(result.Generation>0)
        {
            Console.WriteLine($"完整提交 {result.Generation:N0} 次，保留 {result.TargetBytes:N0} 字节。");
            Console.WriteLine((preview?"拟保留部分":"副本")+$" SHA-256  {result.TargetSha256}");
        }
        Console.WriteLine(Safe(result.Warning));
    }
}
