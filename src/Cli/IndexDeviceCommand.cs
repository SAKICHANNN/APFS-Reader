using Apfs.Core;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.Cli;

internal static partial class Program
{
    // A file may already have been published when cancellation or an uncertain
    // helper exit is observed. Hold back all stdout until cleanup has completed.
    sealed class IndexDeviceCommand
    {
        Task<HelperExitStatus>? evidence;
        PartitionIndexReceipt? receipt;

        internal int Capture(Session session)
        {
            evidence=session.HelperExit??throw new InvalidOperationException("缺少物理分区读取助手的退出凭据。");
            var progress=new Throttle<ScanProgress>(p=>$"{p.Step}  {p.Count:N0} / {p.Total:N0} 字节");
            receipt=session.CapturePartitionIndex(Guid.Parse(opt.Get("volume")!),opt.Get("to")!,
                opt.Get("expected-partition"),Token,progress);
            return 0;
        }

        internal int Finish(int code,CancellationToken cancel)
        {
            if(receipt==null)return code;
            if(code!=0 || evidence==null ||
                !evidence.IsCompletedSuccessfully || evidence.Result!=HelperExitStatus.Confirmed)
            {
                Console.Error.WriteLine("未确认建索引成功。目标文件可能已生成，请勿使用。");
                return code!=0?code:3;
            }
            string path=opt.Get("to")!;
            // The receipt exists only after the final no-replace rename. A
            // later Ctrl+C cannot undo it. Keep the receipt after clean shutdown.
            string note=(cancel.IsCancellationRequested?"取消时索引已保存。":"")+"请将索引 SHA-256 另行保管。索引不能代替备份。";
            try
            {
                Emit(new {type="index-device",device=Guid.Parse(opt.Get("device")!),path,result=receipt,note},
                    $"已核对完整分区两遍，索引已保存到 {path}。");
                if(!opt.Json)
                {
                    Console.WriteLine($"分区 SHA-256  {receipt.PartitionSha256}");
                    Console.WriteLine($"索引 SHA-256  {receipt.IndexSha256}");
                    Console.WriteLine(note);
                }
                return 0;
            }
            catch(IOException error)
            {
                Console.Error.WriteLine("无法输出索引回执。"+Safe(Display.Error(error)));
                return 1;
            }
        }
    }
}
