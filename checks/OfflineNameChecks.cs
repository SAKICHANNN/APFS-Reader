using Apfs.Core;
using Apfs.Desktop;
using Apfs.Export;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Independent v1 serialization. Exercise the real loader and Find without
    // ever passing these synthetic paths to a file, device or Shell API.
    static DirectoryIndex NameIndex()
    {
        const string signature="APFS Reader directory";
        using var data=new MemoryStream();
        var options=new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
        void Emit(object record)
        {
            data.Write(JsonSerializer.SerializeToUtf8Bytes(record,options));
            data.WriteByte(10);
        }
        Emit(new IndexOrigin(signature,1,DateTime.UnixEpoch,null,Guid.NewGuid(),"文字",5,null,null,
            false,false,0,0,null,null,null));
        void Row(int number,int parent,string name,int children=-1,string? original=null)
        {
            bool folder=children>=0;
            Emit(new {number,parent,objectId=number==0?2:20+number,name,original,
                kind=folder?"Folder":"File",length=folder?(int?)null:0,createdUtc=(DateTime?)null,modifiedUtc=(DateTime?)null,
                children=Math.Max(children,0),missingBranches=0,reportedChildren=(int?)null,withLayout=!folder,
                compressed=false,attributes=0,resource=false,unavailableAttributes=0,allocation=(string?)null,problem=(string?)null});
        }
        Row(0,-1,"",6);
        Row(1,0,"_NUL",original:"NUL");
        Row(2,0,"é",original:"e\u0301");
        Row(3,0,"图",3);
        Row(4,0,"图~005Cu200D片",original:@"图\u200D片");
        Row(5,0,"图\u200D片");
        Row(6,0,"方\u200E向",1);
        Row(7,3,"u200D片");
        Row(8,3,"\u200C");
        Row(9,3,"\u200D");
        Row(10,6,"文件 🌊");
        var bodySha256=Convert.ToHexStringLower(SHA256.HashData(data.ToArray()));
        Emit(new {endOf=signature,bodySha256,totals=new IndexTotals(10,2,8,8,0,0,0,0,3,0,0,0,0)});
        data.Position=0;
        // Load(Stream) is internal to Export and does not need a filesystem.
        var load=typeof(DirectoryIndex).GetMethod("Load",BindingFlags.Static|BindingFlags.NonPublic)!;
        return (DirectoryIndex)load.Invoke(null,[data,null,default(CancellationToken),null])!;
    }

    static void OfflineNameLogic()
    {
        static void Assert(bool valid,string why)
        {
            if(!valid)throw new InvalidOperationException(why);
        }
        var index=NameIndex();
        string legacy=DirectoryIndex.Label(index[5].VirtualPath);
        Assert(index.Find(legacy)==index[7],"fixture must reproduce a colliding escaped display path");
        foreach(int n in new[]{1,2,3,4,7})
        {
            var row=index[n];
            string? path=IndexPathText.ForCopy(index,row);
            Assert(path==row.VirtualPath && !IndexPathText.DisplayOnly(path) && IndexPathText.Resolve(index,path)==row,
                "ordinary virtual path round trip");
        }
        Assert(index[4].OriginalPath==@"/图\u200D片" &&
            DirectoryIndex.Label(index[5].OriginalPath)==index[4].OriginalPath &&
            IndexPathText.Original(index[4].OriginalPath)!=IndexPathText.Original(index[5].OriginalPath) &&
            IndexPathText.Resolve(index,IndexPathText.Original(index[4].OriginalPath))==null,
            "literal APFS backslash folded into a directory separator");
        foreach(string bad in new[]{"","//",@"\\图",@"\/图",@"图\\u200D片",@"图/\u200D片",@"图//",
            @"图\..\图\u200D片",@"图\.\u200D片","图/../图","图/./u200D片",new string('x',32001)})
            Assert(IndexPathText.Resolve(index,bad)==null,"empty or folded address");
        Assert(IndexPathText.Resolve(index,@"\")==index.Root && IndexPathText.Resolve(index,"图/u200D片")==index[7],
            "root or normal components rejected");
        Assert(IndexPathText.ForCopy(index,NameIndex()[7])==null,"foreign row was copied");
        foreach(int n in new[]{5,6,8,9,10})
        {
            var row=index[n];
            string display=IndexPathText.Display(row.VirtualPath);
            Assert(IndexPathText.DisplayOnly(display) && index.Find(display)==null &&
                IndexPathText.DisplayOnly(row.VirtualPath) && IndexPathText.ForCopy(index,row)==null,
                "display escape was interpreted as a virtual directory");
        }
        foreach(string tag in new[]{"👩\u200D💻","می\u200Cروم","e\u0301","  旅行 🌊  ",@"👩\u200D💻"})
            Assert(MainWindow.TagNameText(tag)==tag,"Finder tag lost original spelling");
        foreach(string bad in new[]{"A\u200D\u202EB","a\u2066b","a\u200Eb","a\u2028b","a\nb"})
            Assert(MainWindow.TagNameText(bad)==DirectoryIndex.Label(bad),"control or bidi character exposed");
        Console.WriteLine("PASS  offline escaped collisions, alias round trips and literal Finder tag names");
    }

    // Call after IndexIdentity closes the independent offline view.
    static async Task OfflineNameChecks()
    {
        OfflineNameLogic();
        const string joined="👩\u200D💻  می\u200Cروم";
        var tile=MainWindow.TagTile(new FinderTag(joined+"\n4",joined,FinderTagColor.Blue),0);
        var box=((DockPanel)tile.Child).Children.OfType<StackPanel>().Single().Children.OfType<TextBox>().Single();
        Need(box.IsReadOnly && box.Text==joined && AutomationProperties.GetName(box).Contains(joined) &&
            AutomationProperties.GetName(box).Contains("蓝色"),"readable and selectable Finder name and color");

        var index=NameIndex();
        var ui=w.Offline;
        Need(ui.Current==null && !ui.IsVisible && w.IndexCopyCapture==null,"isolated offline view");
        var previous=ui.Visibility;
        var copies=new List<string>();
        w.IndexCopyCapture=copies.Add;
        try
        {
            ui.Visibility=Visibility.Visible;
            ui.Bind(index);
            await ui.Pending;
            void Select(int n)=>ui.Items.SelectedItem=ui.Items.Items.OfType<IndexPanel.Line>().Single(x=>x.Row==index[n]);
            Select(5);
            Need(!ui.CopyButton.IsEnabled && ui.DetailsButton.IsEnabled &&
                AutomationProperties.GetHelpText(ui.CopyButton)==IndexPathText.Blocked,"accessible copy restriction");
            Need(ui.TryCopyKey(Key.C,ModifierKeys.Control) && copies.Count==0 &&
                w.ToastText.Text==IndexPathText.Blocked,"blocked shortcut did not publish text");
            ui.Address.Text=((IndexPanel.Line)ui.Items.SelectedItem).Path;
            InputKey(ui.Address,Key.Enter);await ui.Pending;
            Need(ui.Selected==index[5] && ui.Folder==index.Root && w.ToastText.Text.Contains("转义"),"escaped path changed rows");
            async Task NoOriginal(string reason)
            {
                Click(ui.DetailsButton);await Dialog("离线记录详情");
                Need(!w.ModalButtons.Children.OfType<Button>().Any(x=>x.Content as string=="复制原始路径") &&
                    Rendered<TextBlock>(w.ModalContent).Any(x=>x.Text.Contains(reason)),"no ambiguous copy action");
                if(reason=="已转义")await Snap("offline-escaped");
                Action("关闭");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Need(copies.Count==0,"unsafe original copied");
            }
            await NoOriginal("已转义");
            Select(4);
            await NoOriginal("原名含反斜杠");
            Select(2);
            Click(ui.DetailsButton);await Dialog("离线记录详情");Action("复制原始路径");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(copies.SequenceEqual([index[2].OriginalPath]) && copies[0]!=index[2].VirtualPath,
                "explicit original preserves decomposed Unicode");
            copies.Clear();
            Select(2);
            Need(ui.CopyButton.IsEnabled && !ui.TryCopyKey(Key.C,ModifierKeys.Control|ModifierKeys.Shift),"ordinary copy enabled");
            Click(ui.CopyButton);
            Need(copies.SequenceEqual([index[2].VirtualPath]),"copy preserves the indexed virtual name");
            ui.Navigate(index[7]);await ui.Pending;
            Need(ui.TryCopyKey(Key.C,ModifierKeys.Control) && copies.SequenceEqual([index[2].VirtualPath,index[7].VirtualPath]),
                "literal u200D component is a navigable path");
            ui.Navigate(index.Root);await ui.Pending;
            ui.Address.Text=copies[1];
            InputKey(ui.Address,Key.Enter);await ui.Pending;
            Need(ui.Selected==index[7] && ui.Folder==index[3],"virtual path did not return to its exact row");
        }
        finally
        {
            ui.Clear();ui.Visibility=previous;
            w.IndexCopyCapture=null;
        }
        Console.WriteLine("PASS  offline UI copy, shortcut, navigation and accessible joined tag text");
    }
}
