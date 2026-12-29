using Apfs.Core;
using Apfs.Desktop;
using Apfs.Export;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static void AddressLogic()
    {
        var index=NameIndex();
        static void Check(bool okay,string message)
        {
            if(!okay)throw new InvalidOperationException(message);
        }
        AddressHit<IndexRow> Find(string text,CancellationToken ct=default)=>
            AddressQuery.Resolve(text,mode=>PathLookup.For(index,mode,ct)(text),row=>row.VirtualPath,ct);

        Check(Find("图/u200D片").Item==index[7] && Find(@"\图\u200D片") is {Ambiguous:true,Item.Number:7},
            "use separators deliberately and retain the exact display row");
        foreach(var path in new[]{@"图\u200D片",@"\图\U200D片",@"\图\u200D片\"})
            Check(Find(path) is {Item:null,Problem:var why} && why==AddressQuery.Conflict,"unconfirmed backslash collision");
        Check(Find(index[4].VirtualPath).Item==index[4] && Find(index[1].VirtualPath).Item==index[1],
            "explicit aliases and device names");
        Check(Find("E\u0301").Item==index[2] && Find("É").Item==index[2],"unique case-insensitive NFC lookup");
        foreach(string path in new[]{"",@"\\图",@"图//u200D片","图/../图","./图","R:\\图","\\图\0",
            "bad\ud800",new string('x',32001),IndexPathText.Display(index[5].VirtualPath),
            IndexPathText.Original(index[4].OriginalPath)})
            Check(Find(path).Item==null,"malformed, host or escaped display text accepted");
        try{Find(@"\图\u200D片",new CancellationToken(true));throw new InvalidOperationException("cancellation ignored");}
        catch(OperationCanceledException){}
        Console.WriteLine("PASS  address resolution, exact virtual row, literal separators, NFC and cancellation");
    }

    // Run with a shown check window and no mount. No Clipboard or Shell API.
    static async Task AddressChecks()
    {
        AddressLogic();
        const string basePath=@"C:\Example\APFS Reader 0123456789abcdef0123456789abcdef\";
        Need(AddressQuery.InMount(basePath,basePath[..^1])==@"\" &&
            AddressQuery.InMount(basePath,basePath.ToLowerInvariant()+@"Album\旅行.raw")==@"\Album\旅行.raw" &&
            AddressQuery.InMount(@"Q:\",@"q:\Sample")==@"\Sample","complete folder and letter prefixes");
        foreach(string near in new[]{basePath[..^1]+"2",basePath+"..\\Sibling",basePath+"Album/../other",
            basePath+"Other:fork",basePath+"./sub",basePath.Replace("Example","Examples"),@"C:\Example\",@"C:\", "Q:"})
            Need(AddressQuery.InMount(basePath,near)==null,"reject paths outside the connected folder");
        Need(w.Reader?.Mount==null && !w.Offline.IsVisible && !w.Veil.IsVisible,"isolated address checks");
        var ui=w.Offline;
        var index=NameIndex();
        var previous=ui.Visibility;
        try
        {
            ui.Visibility=Visibility.Visible;
            ui.Bind(index);await ui.Pending;
            // An offline listing can complete before WPF has arranged its
            // address editor. Never synthesize an Enter on a collapsed view.
            await Until(()=>ui.Address.IsVisible && ui.Address.IsEnabled,"offline address editor visible");
            Task Offline(string text)
            {
                ui.Address.Text=text;InputKey(ui.Address,Key.Enter);
                return ui.Pending.WaitAsync(TimeSpan.FromSeconds(10));
            }
            var hidden=Offline(index[7].VirtualPath);
            ui.Visibility=Visibility.Collapsed;
            await hidden;
            Need(ui.Folder==index.Root && ui.Selected==null,"hidden address lookup cannot navigate");
            ui.Visibility=Visibility.Visible;
            await Until(()=>ui.Address.IsVisible && ui.Address.IsEnabled,"offline address editor restored");
            var stale=Offline(index[7].VirtualPath);
            ui.Address.Text="改动";ui.Address.Text=index[7].VirtualPath;
            await stale;
            Need(ui.Folder==index.Root && ui.Selected==null,"restored text cannot revive an old query");
            await Offline(@"图\u200D片");
            Need(ui.Folder==index.Root && w.ToastText.Text==AddressQuery.Conflict,"offline relative collision");
            await Offline(index[7].VirtualPath);
            Need(ui.Selected==index[7] && w.ToastText.Text==AddressQuery.Notice,"offline exact path with warning");
            await Offline(IndexPathText.Display(index[5].VirtualPath));
            Need(ui.Selected==index[7] && w.ToastText.Text==AddressQuery.Escaped,"display marker is never an address");
            var change=Offline(@"\");
            ui.Clear();
            await change;
            Need(ui.Current==null && ui.Items.Items.Count==0,"stale offline navigation");
        }
        finally{ui.Clear();ui.Visibility=previous;}

        await w.OpenImageAsync(Path.Combine(Root,"sample","Adversarial.apfs"));await w.PendingListing;
        await Until(()=>w.Address.IsVisible && w.Address.IsEnabled,"current address editor visible");
        var catalog=w.Current!;
        var folder=catalog.Find("边界")!;
        var upper=folder.Children.Single(x=>x.OriginalName=="A");
        var lower=folder.Children.Single(x=>x.OriginalName=="a");
        Need(upper.ObjectId!=lower.ObjectId && catalog.Find(@"\边界\a")==upper,"case collision fixture");
        Task Enter(string text)
        {
            w.Address.Text=text;InputKey(w.Address,Key.Enter);
            return w.PendingListing.WaitAsync(TimeSpan.FromSeconds(10));
        }
        var first=Enter(upper.Path);
        InputKey(w.Address,Key.Escape);await first;
        Need(w.Address.Text==@"\" && !w.Veil.IsVisible,"escape cancels live lookup");
        var superseded=Enter(upper.Path);
        await Enter(@"\边界\a");await superseded;
        Need(!w.Veil.IsVisible && w.ToastText.Text==AddressQuery.Conflict &&
            w.Listing.Items.OfType<FileRow>().Any(row=>row.Entry==folder),"no wrong details after case collision");
        await Enter(upper.Path);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(w.Listing.SelectedItem is FileRow selected && selected.Entry==upper &&
            w.ToastText.Text==AddressQuery.Notice && !w.Veil.IsVisible &&
            w.Listing.ItemContainerGenerator.ContainerFromItem(selected) is DataGridRow {IsVisible:true},
            "ambiguous absolute display name highlights its actual row");
        await Enter("\\边界\\e\u0301");
        Need(!w.Veil.IsVisible && w.ToastText.Text==AddressQuery.Conflict &&
            ((FileRow)w.Listing.SelectedItem!).Entry==upper,"NFD input cannot select a different spelling");
        var late=Enter(@"\");
        await w.Go(folder);await late;
        Need(w.Current==catalog && w.Listing.Items.OfType<FileRow>().Any(r=>r.Entry==lower),"new browsing wins");
        await Enter(@"Z:\边界\A");
        Need(w.ToastText.Text.Contains("不属于") && !w.Veil.IsVisible,"never look up unmounted drive letters");
        Console.WriteLine("PASS  current/loose address collisions, visible exact selection, edited and stale requests");
    }
}
