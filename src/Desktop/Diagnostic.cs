using Apfs.Reader;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
namespace Apfs.Desktop;

public partial class MainWindow
{
    internal async Task Diagnose()
    {
        var check=await Work("检查本机组件","正在检查内置示例和程序组件，不会访问物理磁盘。",
            (ct,_)=>Task.Run(()=>Session.SelfTest(ct),ct));
        string label=check.Passed?check.WinFsp==null?"可浏览和复制，挂载缺少依赖":"组件检查通过":"部分组件未就绪";
        bool warn=!check.Passed||check.WinFsp==null;
        await Ask(label,warn?"\uE7BA":"\uE73E",[
            Facts(("版本",check.Version),("运行库",check.Runtime),
                ("内置示例",$"{check.Files:N0} 个文件  ·  {Display.Size(check.Bytes)}  ·  两次读取均与原文相符"),
                ("解码样本",$"{check.Decoders.Count(t=>t.Passed)} / {check.Decoders.Count} 项与原文相符"),
                ("设备助手",check.BridgeError??"文件摘要匹配"),("WinFsp",check.WinFsp??"未安装或缺少配套接口")),
            Body(check.Codec?string.Join("、",check.Decoders.Select(t=>t.Name)):
                string.Join("\n",check.Decoders.Where(t=>!t.Passed).Select(t=>t.Name+"   "+t.Problem))),
            Body("本次检查没有请求管理员权限，也没有挂载盘符。实际设备连接和挂载结果请以操作时的提示为准。")],
            [("close","关闭")],warn);
    }

    // Validate the deployed launcher plus compiled XAML, styles, bindings,
    // real fixture browsing and a render pass. Do not prompt, inspect devices
    // or create files in this command-line mode.
    internal async Task<int> CheckWindow()
    {
        if(!(await Task.Run(()=>Session.SelfTest())).Passed)return 4;
        using var sample=Session.Demo();
        var view=sample.Inspect(sample.Layout.Single());
        sample.Read(view.Selection.Volumes.Single());
        ShowActivated=false;ShowInTaskbar=false;Opacity=0;
        WindowStartupLocation=WindowStartupLocation.Manual;
        Left=-32000;Top=-32000;
        Show();
        await Replace(sample);
        await PendingListing;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if(Listing.Items.Count!=4 || Veil.IsVisible || !BrowserPage.IsVisible)return 5;
        await Go(Current!.Find("读取测试")!);
        await PendingListing;
        if(Listing.Items.Count!=4 || Listing.ActualWidth<200)return 6;
        var bitmap=new RenderTargetBitmap(900,600,96,96,PixelFormats.Pbgra32);
        bitmap.Render(LayoutRoot);
        uint[] pixels=new uint[900*600];
        bitmap.CopyPixels(pixels,900*4,0);
        if(!pixels.Contains(0xFF13223Bu) || !pixels.Contains(0xFFFFFFFFu))return 7;
        await ReleaseSession();
        return 0;
    }
}
