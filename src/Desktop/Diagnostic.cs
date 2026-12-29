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
        var check=await Work(BrowserText.CheckApp,BrowserText.CheckAppHint,
            (ct,_)=>Task.Run(()=>Session.SelfTest(ct),ct));
        string label=check.Passed?check.WinFsp==null?BrowserText.MountMissing:BrowserText.CheckPassed:BrowserText.CheckFailed;
        bool warn=!check.Passed||check.WinFsp==null;
        await Ask(label,warn?"\uE7BA":"\uE73E",[
            Facts((BrowserText.Version,check.Version),(BrowserText.Runtime,check.Runtime),
                (BrowserText.Sample,BrowserText.SampleResult(check.Files,Display.Size(check.Bytes))),
                (BrowserText.Samples,BrowserText.MatchesSample(check.Decoders.Count(t=>t.Passed),check.Decoders.Count)),
                (BrowserText.Helper,check.BridgeError??BrowserText.DigestOk),("WinFsp",check.WinFsp??BrowserText.WinFspUnavailable)),
            Body(check.Codec?string.Join("、",check.Decoders.Select(t=>t.Name)):
                string.Join("\n",check.Decoders.Where(t=>!t.Passed).Select(t=>t.Name+"   "+t.Problem))),
            Body(BrowserText.CheckScope)],
            [("close",BrowserText.Close)],warn);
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
