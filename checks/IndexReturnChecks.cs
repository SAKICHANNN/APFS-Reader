using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Export;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // In-memory v1 index. The final two rows share a name and an APFS object
    // number but identify different paths. No source, shell or disk is needed.
    static DirectoryIndex ReturnIndex()
    {
        const string signature="APFS Reader directory";
        using var data=new MemoryStream();
        var options=new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
        void Emit(object record)
        {
            data.Write(JsonSerializer.SerializeToUtf8Bytes(record,options));
            data.WriteByte(10);
        }
        Emit(new IndexOrigin(signature,1,DateTime.UnixEpoch,null,Guid.NewGuid(),"相册",5,null,null,
            false,false,0,0,null,null,null));
        void Row(int number,int parent,string name,int children=0)
        {
            bool folder=children>0;
            Emit(new {number,parent,objectId=number==0?2:20+Math.Min(515,number),name,original=(string?)null,
                kind=folder?"Folder":"File",length=folder?(int?)null:0,createdUtc=(DateTime?)null,modifiedUtc=(DateTime?)null,
                children,missingBranches=0,reportedChildren=(int?)null,withLayout=!folder,
                compressed=false,attributes=0,resource=false,unavailableAttributes=0,allocation=(string?)null,problem=(string?)null});
        }
        Row(0,-1,"",1);
        Row(1,0,"Archive",2);
        Row(2,1,"Album A",512);
        Row(3,1,"Album B",1);
        for(int i=0;i<512;i++)Row(i+4,2,$"IMG_{i:0000}.dng");
        Row(516,3,"IMG_0511.dng");
        var bodySha256=Convert.ToHexStringLower(SHA256.HashData(data.ToArray()));
        Emit(new {endOf=signature,bodySha256,totals=new IndexTotals(516,3,513,513,0,0,0,0,0,513,0,0,0)});
        data.Position=0;
        var load=typeof(DirectoryIndex).GetMethod("Load",BindingFlags.Static|BindingFlags.NonPublic)!;
        return (DirectoryIndex)load.Invoke(null,[data,null,default(CancellationToken),null])!;
    }

    static async Task IndexReturnChecks()
    {
        var ui=w.Offline;
        Need(!ui.IsVisible && ui.Current==null && w.Reader==null && w.IndexCopyCapture==null,"isolated index navigation");
        var index=ReturnIndex();
        var previous=ui.Visibility;
        var copies=new List<string>();
        Task Alt(Key key)
        {
            Need(ui.TryHistoryKey(key,ModifierKeys.Alt),"offline history shortcut handled");
            return ui.Pending;
        }
        async Task Locate()
        {
            Need(ui.LocateButton.IsVisible && ui.Selected!=null,"location offered for a selected search result");
            Click(ui.LocateButton);await ui.Pending;
        }
        try
        {
            w.IndexCopyCapture=copies.Add;
            ui.Visibility=Visibility.Visible;
            ui.Bind(index);await ui.Pending;
            Need(!ui.PrevButton.IsEnabled && !ui.NextButton.IsEnabled,"initial index history empty");
            ui.Items.SelectedIndex=0;
            InputKey(ui.Items,Key.Enter);await ui.Pending;
            ui.Filter.SelectedIndex=1;
            ui.Query.Text="IMG_";await ui.Pending;
            Click(ui.SizeSort);await ui.Pending;
            Need(ui.Items.Items.Count==513 && ui.Folder==index[1],"subtree search includes both albums");
            ui.Items.SelectedIndex=512;
            var original=(IndexPanel.Line)ui.Items.SelectedItem;
            Need(original.Row==index[516] && original.Row.ObjectId==index[515].ObjectId &&
                original.Name==index[515].Name,"distinct sibling album identities");
            await Smallest("index-return",ui.PrevButton,ui.NextButton,ui.RootButton,ui.UpButton,ui.Address,
                ui.Filter,ui.Query,ui.Items,ui.LocateButton,ui.CopyButton,ui.DetailsButton);
            await Locate();
            Need(ui.Folder==index[3] && ui.Selected==index[516] && ui.Query.Text=="" &&
                ui.Filter.SelectedIndex==0 && !ui.LocateButton.IsVisible,"locate exact saved path in its parent");
            Click(ui.NameSort);await ui.Pending;
            await Alt(Key.Left);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(ui.Folder==index[1] && ui.Address.Text==@"\Archive" && ui.Query.Text=="IMG_" &&
                ui.Filter.SelectedIndex==1 && ui.SizeSort.Content.ToString()!.Contains('↓') &&
                ui.Items.SelectedIndex==512 && ui.Selected==index[516] && ui.Items.SelectedItem!=original &&
                ui.Items.ItemContainerGenerator.ContainerFromIndex(512) is ListBoxItem {IsVisible:true} &&
                ui.Items.ItemContainerGenerator.ContainerFromIndex(0)==null,"restore exact hit, sort and virtualized scroll");
            Need(ui.TryCopyKey(Key.C,ModifierKeys.Control) && copies.SequenceEqual([index[516].VirtualPath]),
                "restored copy uses the exact saved path");
            var restored=ui.Pending;
            await Alt(Key.Right);
            Need(!ui.NextButton.IsEnabled && ui.Pending==restored && ui.Selected==index[516],"no forward through active filter");
            InputKey(ui.Items,Key.Escape);await ui.Pending;
            Need(ui.Current==index && ui.NextButton.IsEnabled && ui.Selected==null,"Escape clears search and keeps history");
            Click(ui.NextButton);await ui.Pending;
            Need(ui.Folder==index[3] && ui.Selected==null,"forward to located directory without reviving selection");
            InputKey(ui.Items,Key.Back);await ui.Pending;
            Need(ui.Folder==index[1] && ui.Selected==index[3],"Backspace selects the folder just left");
            Click(ui.PrevButton);await ui.Pending;
            Need(ui.Folder==index[3],"ordinary directory history");

            ui.Filter.SelectedIndex=1;await ui.Pending;
            ui.Items.SelectedIndex=0;
            Click(ui.DetailsButton);await Dialog("离线记录详情");
            Action("在目录中定位");
            await Until(()=>ui.Filter.SelectedIndex==0,"details location");await ui.Pending;
            Click(ui.PrevButton);await ui.Pending;
            Need(ui.Filter.SelectedIndex==1 && ui.Selected==index[516] && ui.Folder==index[3],
                "type-only search returns even when location did not change folders");
            await Alt(Key.Left);
            Need(ui.Folder==index[3] && ui.Selected==null && !ui.NextButton.IsEnabled,"back clears same-folder filter");
            ui.Address.Text=index[515].VirtualPath;
            InputKey(ui.Address,Key.Enter);await ui.Pending;
            Need(ui.Folder==index[2] && ui.Selected==index[515],"typed path targets the other hard link");
            await Alt(Key.Left);await Alt(Key.Right);
            Need(ui.Folder==index[2] && ui.Selected==null,"address navigation participates in directory history");

            ui.Query.Text="IMG_";await ui.Pending;
            ui.Items.SelectedIndex=511;await Locate();
            var pending=Alt(Key.Left);
            ui.Query.Text="IMG_0003";await Task.WhenAll(pending,ui.Pending);
            Need(ui.Items.Items.Count==1 && ui.Selected==null && !ui.CopyButton.IsEnabled &&
                !ui.LocateButton.IsVisible,"new query supersedes an earlier return");
            ui.Items.SelectedIndex=0;await Locate();
            pending=Alt(Key.Left);
            ui.Visibility=Visibility.Collapsed;await pending;
            Need(!ui.TryHistoryKey(Key.Left,ModifierKeys.Alt) && ui.Selected==null,"hidden view rejects pending actions");
            ui.Visibility=Visibility.Visible;await ui.Pending;
            Need(ui.Selected==null && ui.Items.Items.Count==1,"showing the index never restores hidden selection");
            ui.Items.SelectedIndex=0;await Locate();
            pending=Alt(Key.Left);
            var fresh=ReturnIndex();
            ui.Bind(fresh);await Task.WhenAll(pending,ui.Pending);
            ui.Navigate(index[516]);
            Need(ui.Current==fresh && ui.Folder==fresh.Root && !ui.PrevButton.IsEnabled && !ui.NextButton.IsEnabled &&
                ui.Query.Text=="" && ui.Selected==null && !ui.CopyButton.IsEnabled && copies.Count==1 &&
                w.Reader==null,"rebind rejects stale data even with identical row numbers and paths");
            ui.Query.Text="Album B";await ui.Pending;
            ui.Items.SelectedIndex=0;await Locate();
            Need(ui.Folder==fresh[1] && ui.Selected==fresh[3],"locate a folder without entering it");
            await Alt(Key.Left);
            Need(ui.Folder==fresh.Root && ui.Selected==fresh[3] && ui.Query.Text=="Album B","return to folder hit");
            InputKey(ui.Items,Key.Enter);await ui.Pending;
            Need(ui.Folder==fresh[3] && ui.Selected==null,"Enter still opens the selected folder");
        }
        finally
        {
            ui.Clear();ui.Visibility=previous;
            w.IndexCopyCapture=null;
        }
        Console.WriteLine("PASS  offline directory history, exact hard-link return, scroll, stale input, hidden and replaced indexes");
    }
}
