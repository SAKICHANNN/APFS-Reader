using Apfs.Desktop;
using Apfs.Export;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task PathDisplayWorkflow()
    {
        // The unmarked escape of one root folder is a real two-component
        // path to a different object. Modify only the synthetic first leaf.
        const string hidden="边界\u200F图",line="读\u2028测试",literal=@"\边界\u200F图";
        var data=File.ReadAllBytes(Path.Combine(Root,"sample","Adversarial.apfs"));
        void Rename(string oldName,string newName)
        {
            var leaf=data.AsSpan(29*4096,4096);
            byte[] before=Encoding.UTF8.GetBytes(oldName+"\0"),after=Encoding.UTF8.GetBytes(newName+"\0");
            int at=leaf.IndexOf(before);
            Need(at>0 && leaf.LastIndexOf(before)==at && before.Length==after.Length,"known synthetic directory key");
            after.CopyTo(leaf[at..]);
        }
        Rename("项目资料",hidden);
        Rename("读取测试",line);
        Rename("com1.txt","u200F图");
        // Same APFS page checksum as tools/sample.py finish().
        const ulong mod=uint.MaxValue;
        ulong sum=0,weighted=0;
        for(int i=8;i<4096;i+=4)
        {
            sum=(sum+ReadUInt32LittleEndian(data.AsSpan(29*4096+i)))%mod;
            weighted=(weighted+sum)%mod;
        }
        ulong first=mod-(sum+weighted)%mod;
        WriteUInt32LittleEndian(data.AsSpan(29*4096),(uint)first);
        WriteUInt32LittleEndian(data.AsSpan(29*4096+4),(uint)(mod-(sum+first)%mod));
        var folder=Directory.CreateDirectory(Path.Combine(Root,"scratch","path-display"));
        string path=Path.Combine(folder.FullName,Guid.NewGuid().ToString("N")+".apfs");
        using(var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write))stream.Write(data);
        await w.OpenImageAsync(path);await w.PendingListing;
        var cat=w.Current!;
        var risk=cat.Find(hidden)!;
        var actual=cat.Find(literal)!;
        Need(risk is {IsFolder:true,Renamed:false} && actual is {Readable:true} &&
            DirectoryIndex.Label(risk.Path)==actual.Path && risk.ObjectId!=actual.ObjectId,"literal escape collision");
        foreach(string invalid in new[]{"x\u0085y","x\u200Fy","x\u2028y","x\u2029y","x\u2066y","x\ufeffy",
            "👩\u200D💻","bad\ud800",new string('x',32001)})
            Need(!AddressQuery.CanCopy(@"\"+invalid),"do not copy text the address bar cannot use");
        foreach(string name in new[]{"旅行 2026 🌊.raw","كلمة.jpg","u200F图","图~200F片"})
            Need(AddressQuery.CanCopy(@"\"+name),"ordinary Unicode and literal text remain addressable");

        var grid=w.Listing;
        FileRow Row(string name)=>grid.Items.Cast<FileRow>().Single(row=>row.Name==name);
        Task Copy()
        {
            w.CopyVolumeMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            return w.PendingPathCopy;
        }
        Task Enter(string text)
        {
            w.Address.Text=text;InputKey(w.Address,Key.Enter);
            return w.PendingListing.WaitAsync(TimeSpan.FromSeconds(10));
        }
        var writes=new List<string>();
        var prior=w.PathCapture;
        w.PathCapture=new(()=>null,writes.Add);
        try
        {
            var normal=Row("旅行手记");
            grid.SelectedItem=normal;await Copy();
            Need(writes.SequenceEqual([normal.Entry.Path]),"ordinary volume copy");
            foreach(var row in new[]{Row(hidden),Row(line)})
            {
                grid.SelectedItem=row;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Need(row.DisplayName.StartsWith("<已转义> ",StringComparison.Ordinal) &&
                    w.SelectionSummary.Text==row.DisplayName && !w.CopyVolumeMenu.IsEnabled &&
                    Rendered<TextBlock>(grid).Any(t=>t.Text==row.DisplayName),"row, selection and command agree");
                grid.SelectedItems.Add(normal);
                await Copy();
                Need(writes.Count==1 && w.ToastText.Text.Contains("未复制任何路径"),"reject entire mixed selection");
            }
            await w.Go(risk);
            string shown=IndexPathText.Display(risk.Path);
            Need(w.Address.Text==shown && w.ListingTitle.Text==IndexPathText.Display(hidden) &&
                Equals(w.Address.ToolTip,shown),"folder address and title are display-only");
            w.Search.Text="采访";await w.PendingListing;
            var child=Row("采访提纲.md");
            grid.SelectedItem=child;
            Need(child.DisplayFolder==shown && child.Hint.StartsWith(shown,StringComparison.Ordinal) &&
                !w.CopyVolumeMenu.IsEnabled && w.Address.Text==shown,"ancestor survives search and redraw");
            await Snap("escaped-parent");
            await Enter(shown);
            Need(!w.Veil.IsVisible && w.ToastText.Text==AddressQuery.Escaped && grid.SelectedItem==child,
                "escaped address never opens the other file");
            await Enter(@"\边界");
            grid.SelectedItem=Row("u200F图");await Copy();
            Need(writes.Count==2 && writes.Last()==literal,"copy literal path");
            var open=Enter(literal);await Dialog("文件详情");
            Need(Rendered<TextBox>(w.ModalWorkspace).Any(box=>AutomationProperties.GetName(box)=="文件标识" &&
                box.Text==actual.ObjectId.ToString()),"literal spelling opens the real file");
            Action("关闭");await open;
            var upper=Row("A");
            grid.SelectedItem=upper;await Copy();
            Need(writes.Count==3 && writes.Last()==upper.Entry.Path,"exact display name survives case collision");
            await Enter(writes.Last());
            Need(grid.SelectedItem is FileRow selected && selected.Entry==upper.Entry && w.ToastText.Text==AddressQuery.Notice,
                "exact colliding address highlights the copied row");
        }
        finally{w.PathCapture=prior;}
        Console.WriteLine("PASS  marked paths, untouched clipboard on mixed selections, literal and exact address round trips");
    }
}
