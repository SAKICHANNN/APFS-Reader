using Apfs.Desktop;
using System.IO;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task IndexAllocationWorkflow()
    {
        // tools/sample.py adds one allocation group to DemoReader. Swap two bits
        // in that group's raw bitmap, leaving its free count and every stream intact.
        const int blockSize=4096,root=28,spare=900,map=81*blockSize;
        var bytes=File.ReadAllBytes(Path.Combine(Root,"sample","DemoReader.apfs"));
        bool Used(int block)=>(bytes[map+block/8] & (1<<(block%8)))!=0;
        Need(bytes.Length==1024*blockSize && ReadUInt64LittleEndian(bytes.AsSpan(root*blockSize+8))==1028 &&
            Used(root) && !Used(spare),"known directory root and unused block in DemoReader");
        bytes[map+root/8]^=(byte)(1<<(root%8));
        bytes[map+spare/8]^=(byte)(1<<(spare%8));
        var folder=Directory.CreateDirectory(Path.Combine(Root,"scratch","index-allocation"));
        var path=Path.Combine(folder.FullName,Guid.NewGuid().ToString("N")+".apfs");
        using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write))output.Write(bytes);

        await w.OpenImageAsync(path);await w.PendingListing;
        var cat=w.Current!;
        Need(cat is {SpaceReview:null,ExplorerFreeBytes:>0,Stats.ReadableFiles:11},"open before optional allocation review");
        var page=await ShowStorage();
        Need(page.CheckButton.IsVisible && page.Meter.IsVisible,"allocation review offered before conflict is known");
        Click(page.CheckButton);await Dialog("核对分配表");
        Action("开始核对");await Dialog("卷详情");
        page=(VolumePanel)w.ModalWorkspace.Content;
        Need(w.Current==cat && cat.SpaceReview is {Complete:true,Consistent:false,CountMismatches:0,
            FreeReservedBlocks:0,BlockedStreams:0} review && review.ReportedFreeBytes==review.CountedFreeBytes &&
            cat.ExplorerFreeBytes==null && cat.Stats.ReadableFiles==11,"isolate one free index block with matching totals");
        Need(page.Pages.SelectedIndex==1 && !page.Meter.IsVisible &&
            Rendered<TextBox>(page.Storage).Any(box=>box.IsVisible && box.IsReadOnly &&
                AutomationProperties.GetName(box)=="索引引用冲突" && box.Text=="1 个块"),"volume details show one index conflict");
        await Snap("index-allocation");
        Action("关闭");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(!w.Veil.IsVisible && w.Alert.IsVisible && w.AlertText.Text.Contains("索引"),"current view warns about index allocation");
        await Snap("index-allocation-notice");
        Need(w.TypeFilter.Items.Count==(int)TypeFilterKind.Conflicts && !w.TypeFilter.Items.Contains("分配冲突"),
            "index-only conflict adds no file conflict filter");
        Console.WriteLine("PASS  directory root marked free, matching totals, index warning and no blocked streams");
    }
}
