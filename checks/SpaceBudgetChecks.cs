using Apfs.Core;
using Apfs.Desktop;
using System.IO;
using System.Security.Cryptography;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // tools/check-space-budget.py --fixtures-only. Accept only the random
    // suffix of a run under this Release build's own artifacts/scratch.
    static async Task SpaceBudgetChecks()
    {
        const string key="APFS_READER_SPACE_BUDGET_ID";
        string? id=Environment.GetEnvironmentVariable(key);
        if(id is not {Length:12} || id[8]!='.' ||
            id.Where((_,i)=>i!=8).Any(c=>c is not (>= 'a' and <= 'z' or >= '0' and <= '5')))
            throw new ArgumentException($"Set {key} to the 8.3 random suffix only, without space-budget-.");
        string root=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,@"..\..\..\.."));
        Need(OperatingSystem.IsWindows() && w.Reader==null && !w.Veil.IsVisible &&
            Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory).Equals(
                Path.Combine(root,@"checks\bin\Release\net10.0-windows"),StringComparison.OrdinalIgnoreCase) &&
            Root.Equals(Path.Combine(root,"artifacts"),StringComparison.OrdinalIgnoreCase),"isolated Release fixture root");
        string run=Path.Combine(Root,"scratch","space-budget-"+id);
        var pins=new List<ImageSource>();
        try
        {
            var pair=await Task.Run(()=>(PinBudgetBundle(run,false,pins),PinBudgetBundle(run,true,pins)));
            await CheckBudgetBundle(pair.Item1,false);
            await CheckBudgetBundle(pair.Item2,true);
        }
        finally{foreach(var pin in pins)pin.Dispose();}
    }

    static string PinBudgetBundle(string run,bool over,List<ImageSource> pins)
    {
        // Pin the exact physical members, never hash the logical 24 TB image.
        // ImageSource checks every directory and refuses links and placeholders.
        string path=Path.Combine(run,over?"over.sparsebundle":"sparse.sparsebundle");
        string bands=Path.Combine(path,"bands");
        (string Name,int Size)[] files=[
            ("0",659456),("15d36b6",536576),("15d36b7",1048576),("15d36b8",1048576),
            ("15d36b9",1048576),("15d36ba",1048576),("15d36bb",1048576),("15d36bc",1048576),
            ("15d36bd",4096),("15d3977",516096)];
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer=new byte[1048576];
        void Pin(string name,int length)
        {
            var file=new ImageSource(name);
            pins.Add(file);
            if(file.Length!=length)throw new InvalidDataException("Unexpected budget fixture member length.");
            file.Read(0,buffer.AsSpan(0,length));
            sha.AppendData(buffer,0,length);
        }
        static void Exact(string folder,string[] expected)
        {
            if(!Directory.EnumerateFileSystemEntries(folder).Take(expected.Length+1)
                .Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(expected))
                throw new InvalidDataException("Unexpected budget fixture inventory.");
        }
        Pin(Path.Combine(path,"Info.plist"),302);
        foreach(var (name,length) in files)Pin(Path.Combine(bands,name),length);
        Exact(path,["Info.plist","bands"]);
        Exact(bands,files.Select(file=>file.Name).ToArray());
        string expected=over?"FF7DA8AE8A82A49D3B67152777FBB9065A1625665F2E7D8186E471343292104E":
            "C102FD999F7E578C5BCF84B8E6E5C9E3AB1675D70F135D1CF2089558114FB934";
        if(Convert.ToHexString(sha.GetHashAndReset())!=expected)
            throw new InvalidDataException("Unexpected budget fixture contents.");
        return path;
    }

    static async Task CheckBudgetBundle(string path,bool over)
    {
        await w.OpenImageAsync(path);await w.PendingListing;
        var session=w.Reader!;
        var cat=w.Current!;
        Need(session is {Device:null,Mount:null,ImageCheck:null,Failed:false,
                SparseInfo:{Directory:true,LogicalBytes:24_000_000_000_000L,StoredBytes:8007982,SuppliedBands:10}} &&
            session.Location==path && cat is {Partial:false,Stats.ReadableFiles:11,SpaceReview:null,
                Space.Plan:{Supported:false,CanTryWithinBudget:true,Chunks:178814,MaximumBytes:738324480}},
            "open fixed 24 TB fixture without an automatic allocation or image check");
        var before=cat.Stats;
        var csv=cat.Find("旅行手记/行程表.csv")!;
        void Unchecked(VolumePanel page)
        {
            Need(page.Pages.SelectedIndex==1 && page.CheckTitle.Text=="可限额核对分配表" &&
                page.CheckButton.IsVisible && page.CheckButton.IsEnabled && page.CheckButton.Content as string=="限额核对…" &&
                cat.SpaceReview==null && !cat.Partial && !session.Failed && csv.Readable && cat.Stats==before,
                "offer an opt-in check without changing the catalog");
        }
        async Task Confirm(VolumePanel page)
        {
            Unchecked(page);
            Click(page.CheckButton);await Dialog("限额核对分配表");
            Need(cat.SpaceReview==null && session.ImageCheck==null &&
                w.ModalButtons.Children.OfType<Button>().Select(b=>b.Content as string).SequenceEqual(["取消","开始核对"]) &&
                (Rendered<TextBox>(w.ModalContent).Any(t=>t.IsVisible && t.Text.Contains("512")) ||
                 Rendered<TextBlock>(w.ModalContent).Any(t=>t.IsVisible && t.Text.Contains("512"))),
                "disclose metadata limit and wait for explicit confirmation");
        }
        await Confirm(await ShowStorage());
        Action("取消");await Dialog("卷详情");
        await Confirm((VolumePanel)w.ModalWorkspace.Content);
        Action("开始核对");
        if(over)
        {
            await Dialog("已达核对上限",30000);
            Need(cat.SpaceReview==null && !cat.Partial && !session.Failed &&
                w.ModalButtons.Children.OfType<Button>().Count()==1,"over budget publishes no partial verdict");
            Action("知道了");
        }
        await Dialog("卷详情",30000);
        var result=(VolumePanel)w.ModalWorkspace.Content;
        if(over)Unchecked(result);
        else Need(result.Pages.SelectedIndex==1 && result.CheckTitle.Text=="分配记录相符" &&
            cat.SpaceReview is {Complete:true,Consistent:true,Maps:18,MetadataBytes:5976064,
                Chunks:178814,ComparedStreams:9,BlockedStreams:0} review && review.CountedFreeBytes==review.ReportedFreeBytes,
            "successful bounded review covers every chunk and reports the exact map cost");
        Action("关闭");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await w.Go(csv.Parent!);await w.PendingListing;
        Need(!w.Veil.IsVisible && w.Reader==session && w.Current==cat && !session.Failed && session.ImageCheck==null &&
            !cat.Partial && cat.Stats==before && csv.Readable && w.Listing.Items.OfType<FileRow>().Any(r=>r.Entry==csv),
            "same readable session and nested listing after the budget decision");
        byte[] prefix="\uFEFF日期,地点,备注"u8.ToArray();
        byte[] actual=new byte[prefix.Length];
        cat.Read(csv,0,actual);
        Need(actual.SequenceEqual(prefix) && session.ImageCheck==null && !session.Failed,"read only a known CSV prefix");
        Click(w.CloseSource);await Until(()=>w.Reader==null && !w.Veil.IsVisible,"release budget fixture");
        Console.WriteLine("PASS  opt-in allocation check, cancel, "+(over?"budget stop":"complete trial")+", browse and CSV prefix");
    }
}
