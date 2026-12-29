using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // The independent worker test supplies both the scoped private directory
    // and a retained receipt digest. UI tests never start another drive.
    static async Task HistoryDialogs(string folder,string digest)
    {
        const string prefix="fresh-apfs-";
        Need(folder.Length==prefix.Length+32 && folder.StartsWith(prefix,StringComparison.Ordinal) &&
            Guid.TryParseExact(folder[prefix.Length..],"N",out _) && digest.Length==64 && digest.All(char.IsAsciiHexDigit),
            "private continuation fixture");
        string home=Path.Combine(Root,"scratch",folder),path=Path.Combine(home,"edited.apfs"),
            previous=Path.Combine(home,"original.apfs"),reply=Path.Combine(home,"published.json");
        string target=Path.Combine(home,Guid.NewGuid().ToString("N")+".apfs");
        foreach(string current in new[]{Root,Screens,Path.Combine(Root,"scratch"),home,path,previous,reply})
            Need((File.GetAttributes(current)&FileAttributes.ReparsePoint)==0,"local fixture");
        long size=new FileInfo(path).Length;
        Need((size==4L<<20 || size==192L<<20) && new FileInfo(previous).Length==size &&
            new FileInfo(reply).Length is >0 and <65536,"bounded active drive fixture");
        byte[] raw=File.ReadAllBytes(reply);
        Need(Convert.ToHexString(SHA256.HashData(raw)).Equals(digest,StringComparison.OrdinalIgnoreCase),"receipt hash");
        var result=JsonSerializer.Deserialize<DriveStatus>(raw,new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Need(NativeVolumes.HasPublicationReceipt(result) && result.Capacity==size && result.NativeHistoryKey is {Length:208} &&
            result.NativeXid>=8 && result.NativeTargetName==Path.GetFileName(path) &&
            result.NativePreviousSha256!=null && result.NativeHistoryStartXid is >=2 and <=7,"genuine resumed publication");
        string key=result.NativeHistoryKey!,sha=result.NativeSha256!,old=result.NativePreviousSha256!;
        string changed=(key[0]=='A'?"B":"A")+key[1..];
        string[] Contents()=>Directory.GetFileSystemEntries(home).Order(StringComparer.Ordinal).ToArray();
        var before=Contents();
        string run="continued-"+Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(Screens,run));
        Console.WriteLine("SCREENS  "+run);
        NewVolumeDialog Make(string initial,bool remember)
        {
            var d=new NewVolumeDialog(null,NativeVolumes.CapacityBytes,
                (_,_)=>throw new InvalidOperationException("unrelated create preflight"))
            {
                WindowStartupLocation=WindowStartupLocation.Manual,Left=-32000,Top=-32000,
                ShowActivated=false,ShowInTaskbar=false,Opacity=0
            };
            d.Letters.SelectedItem=d.Letters.Items.Cast<string>().First(x=>x[0] is >= 'T' and <= 'Z');
            d.ContinueFrom(initial,p=>p==path?sha:p==previous?old:null,
                (p,h)=>remember && p==path && h==sha?key:null);
            return d;
        }
        static async Task Inspect(NewVolumeDialog d)
        {
            Click(d.Apply);
            await Until(()=>d.PreviousFields.IsEnabled,"check previous");
            Need(d.ResumePlan!=null && d.HistoryChoice.Visibility==Visibility.Visible &&
                d.KeepHistory.IsChecked!=true && !d.PreservingHistory && !d.Apply.IsEnabled,
                "default independent copy and fresh consent "+d.StatusLine.Text);
        }
        async Task Capture(NewVolumeDialog d,string name,bool compact=false,bool bottom=false)
        {
            var root=(FrameworkElement)d.Content;
            var size=compact?new Size(412,302):new Size(596,684);
            void Layout(){root.Measure(size);root.Arrange(new Rect(size));root.UpdateLayout();}
            Layout();
            if(bottom)d.Viewport.ScrollToEnd();else d.Viewport.ScrollToTop();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Layout();
            Need(d.Viewport.ScrollableWidth==0 && d.Viewport.ViewportHeight>50 &&
                d.Apply.TranslatePoint(new(),root).Y+d.Apply.ActualHeight<=size.Height+1 &&
                d.Apply.ActualWidth>60 && d.Apply.Focusable && d.KeepHistory.Focusable &&
                (d.KeyPanel.Visibility!=Visibility.Visible || d.HistoryKey.ActualWidth>=204 && d.HistoryKey.Focusable),
                "history fields, action bounds and focus");
            if(bottom)Need(d.Viewport.VerticalOffset>=d.Viewport.ScrollableHeight-1,"bottom reached");
            await CenterSnap(d,Path.Combine(run,name));
        }
        var form=Make(path,false);
        try
        {
            await Inspect(form);
            form.SetDestination(target);
            form.Confirm.IsChecked=true;
            Need(form.Apply.IsEnabled && !form.PreservingHistory,"ordinary import still available");
            form.KeepHistory.IsChecked=true;
            Need(form.KeyPanel.Visibility==Visibility.Visible && !form.Apply.IsEnabled &&
                form.Confirm.IsChecked!=true && !form.Confirm.IsEnabled && form.BasePath.Text==path &&
                form.HistoryKey.Text=="" && form.StatusLine.Text.Contains("凭据"),"require retained key");
            await Capture(form,"missing");
            form.HistoryKey.Text=changed;
            Need(!form.Confirm.IsEnabled && form.StatusLine.Text.Contains("不匹配"),"wrong history key");
            form.HistoryKey.Text=key;
            form.Confirm.IsChecked=true;
            Need(form.Apply.IsEnabled && form.HistoryHint.Text.Contains("同时挂载"),"history opt-in");
            await Capture(form,"ready");
            Need(form.HistoryKey.LineCount>=3 && form.HistoryKey.ExtentHeight<=form.HistoryKey.ViewportHeight+1 &&
                form.KeyHint.Text.Contains("相符"),"show the complete verified key");
            await Capture(form,"small",true,true);
            form.HistoryKey.Text=changed;
            Need(form.Confirm.IsChecked!=true && !form.Apply.IsEnabled,"changing proof revokes consent");
            form.KeepHistory.IsChecked=false;
            Need(form.Confirm.IsEnabled && !form.Apply.IsEnabled && form.BasePath.Text==NativeVolumes.BasePath(target),
                "revert to independent copy");
            Click(form.Reselect);
            form.Original.Text=previous;
            Need(form.HistoryKey.Text=="" && form.FullPath.Text=="","no proof reused across files");
            await Inspect(form);
            form.KeepHistory.IsChecked=true;
            form.SetDestination(target);
            form.Confirm.IsChecked=true;
            Need(form.KeyPanel.Visibility==Visibility.Collapsed && form.Apply.IsEnabled &&
                form.BasePath.Text==previous && form.ResumePlan!.CanReplayHistory,"automatic complete low-generation replay");
            await Capture(form,"early");
        }
        finally{form.Close();}
        var modal=Make(path,true);
        async Task Confirm()
        {
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await Inspect(modal);
                modal.KeepHistory.IsChecked=true;
                Need(modal.KeyHint.Text.Contains("本窗口") && modal.HistoryKey.Text==key,"session receipt reused");
                modal.SetDestination(previous);
                modal.Confirm.IsChecked=true;
                Click(modal.Apply);
                await Until(()=>modal.Fields.IsEnabled,"reject occupied path");
                Need(!modal.Apply.IsEnabled && modal.Confirm.IsChecked!=true &&
                    modal.StatusLine.Text.Contains("已经存在"),"reject occupied path "+modal.StatusLine.Text);
                modal.SetDestination(target);
                modal.Confirm.IsChecked=true;
                Click(modal.Apply);
                await Until(()=>!modal.IsVisible || modal.Fields.IsEnabled,"preflight finished");
                Need(!modal.IsVisible,"continuation refused "+modal.StatusLine.Text);
            }
            finally{if(modal.IsVisible)modal.Close();}
        }
        Task? exercise=null;
        modal.Loaded+=(_,_)=>exercise=Confirm();
        bool? ok=modal.ShowDialog();
        await (exercise??throw new InvalidOperationException("not loaded"));
        Need(ok==true && modal.PreservingHistory && modal.SelectedHistoryKey==key && modal.Destination==target &&
            modal.ResumePlan?.Sha256==sha && before.SequenceEqual(Contents()),"no filesystem changes during preflight");
        string receiptFile=Path.Combine(Root,"scratch",run+".apfsreceipt");
        var manager=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>([]),letters:()=>['U'])
        {
            ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-32000,Top=-32000,Width=875,Height=715
        };
        try
        {
            manager.Show();
            await Until(()=>manager.Actions.IsEnabled && manager.Cards.Items.Count==0,"empty test inventory");
            manager.RememberPublication(result);
            manager.HistoryPanel.IsExpanded=true;
            Need(manager.SavedKey.Text==key && manager.SavedDigest.Text==sha &&
                manager.SavedHistory.Visibility==Visibility.Visible,"publication in receipt list");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            manager.UpdateLayout();
            var export=manager.ExportReceipt;
            Need(manager.SelectedReceipt?.HistoryKey==key && export.IsVisible &&
                export.IsEnabled && export.Focusable && export.ActualWidth>40,
                $"verified export action key={manager.SelectedReceipt?.HistoryKey==key} visible={export.Visibility} shown={export.IsVisible} enabled={export.IsEnabled} focus={export.Focusable} width={export.ActualWidth}");
            Need(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true) &&
                Root==Path.Combine(Environment.CurrentDirectory,"artifacts"),"export only to dedicated scratch");
            await manager.ExportVolumeReceipt(manager.SelectedReceipt!,receiptFile);
            Need(File.Exists(receiptFile) && manager.Notice.Text.Contains("已另存") &&
                NativeVolumeReceipt.Load(receiptFile).Sha256==sha,"manual receipt export");
            manager.ShowHome(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            manager.UpdateLayout();
            Need(manager.HomeSaved.IsVisible && manager.HomeExport.IsVisible && manager.HomeExport.Focusable &&
                manager.HomeExport.ActualWidth>60 && manager.HomeSavedTitle.Text.Contains(result.NativeTargetName!) &&
                manager.HomeSavedHint.Text.Contains("凭证已另存") && !manager.HistoryPanel.IsExpanded &&
                !manager.SavedDigest.IsVisible && !manager.SavedKey.IsVisible,"direct save action without hashes");
            var entry=manager.ResumeDialog();
            try
            {
                Need(entry.Original.Text=="" && entry.OriginalHash.Text=="" &&
                    entry.HashBox.Visibility==Visibility.Collapsed && !entry.Apply.IsEnabled,
                    "a title cannot supply a trusted local path");
            }
            finally{entry.Close();}
            await CenterSnap(manager,Path.Combine(run,"home-receipt"));
            manager.ShowHome(false);
            manager.HistoryPanel.IsExpanded=true;
            bool refused=false;
            try{manager.RememberPublication(result with{NativeHistoryKey=changed});}catch(IOException){refused=true;}
            Need(refused && manager.HistoryRows.Items.Count==1,"reject tampered release receipt");
            manager.RememberDevice(new("核对索引","test.apfsidx",Guid.NewGuid(),3,old));
            Need(manager.SavedKey.Text=="" && manager.SavedHistory.Visibility==Visibility.Collapsed &&
                manager.SelectedReceipt==null && manager.ExportReceipt.Visibility==Visibility.Collapsed &&
                manager.SavedDigest.Text==old,"no stale key on unrelated selection");
            manager.HistoryRows.SelectedIndex=1;
            await manager.Reload();
            Need(manager.SavedKey.Text==key && manager.SavedDigest.Text==sha && manager.CopyKey.IsEnabled,
                "receipt not lost on refresh");
            manager.DeviceHistory.BringIntoView();
            await CenterSnap(manager,Path.Combine(run,"receipt"));
            manager.RememberImageLog(result);
            Need(manager.SelectedReceipt==null && manager.ExportReceipt.Visibility==Visibility.Collapsed &&
                manager.SavedDigest.Text==result.WorkspaceSha256 && manager.SavedDigest.Text!=sha &&
                manager.SavedKey.Text=="" && manager.SavedHistory.Visibility==Visibility.Collapsed &&
                manager.ReceiptOwner.Text.Contains(result.SourceName,StringComparison.Ordinal),
                "distinct workspace and published image digests");
            bool stale=false;
            try{manager.RememberImageLog(result with{WorkspaceSha256=null});}catch(IOException){stale=true;}
            Need(stale && manager.HistoryRows.Items.Count==3,"no incomplete workspace digest");
            await CenterSnap(manager,Path.Combine(run,"journal"));
            manager.HistoryRows.SelectedIndex=2;
            Need(manager.SavedDigest.Text==sha && manager.SavedKey.Text==key,"publication still selected by identity");
            string input=Path.Combine(home,"idle.apfs"),log=Path.Combine(home,"edited.apfs.apfswork");
            Need(result.SourceName==Path.GetFileName(input) && result.WorkspaceName==Path.GetFileName(log) &&
                new FileInfo(input).Length==size && new FileInfo(log).Length==result.WorkspaceBytes &&
                result.WorkspaceBytes is >4096 and <=67108864,"private recovery pair");
            foreach(string file in new[]{input,log})
                Need((File.GetAttributes(file)&FileAttributes.ReparsePoint)==0,"no redirected recovery input");
            manager.AddImage(input);
            manager.LocalChanges.IsChecked=true;
            manager.SelectLog(log,false);
            await manager.MaintainSelected(null);
            Need(manager.Notice.Text.Contains("本次测量不能排除旧副本",StringComparison.Ordinal) &&
                manager.Notice.Text.EndsWith(result.WorkspaceSha256!,StringComparison.Ordinal) &&
                manager.CopyDigest.Visibility==Visibility.Visible,"measure verified current bytes separately");
            var offline=manager.NewImageDialog(true);
            try
            {
                Need(offline.Expected.Text=="" && !offline.Expected.IsReadOnly && offline.Identity.IsExpanded,
                    "a measurement must not prefill a trusted receipt");
            }
            finally{offline.Close();}
        }
        finally{manager.Close();}
        // A new window has no in-memory digest and cannot obtain a path
        // from the receipt. The image still needs full readback and consent.
        var reopened=new NewVolumeDialog(null,NativeVolumes.CapacityBytes,
            (_,_)=>throw new InvalidOperationException("not creating a blank"));
        try
        {
            reopened.ContinueFrom("",_=>null);
            Need(!reopened.ChooseReceipt.IsEnabled,"choose the image independently");
            reopened.Original.Text=path;
            Need(reopened.OriginalHash.Text=="" && reopened.ChooseReceipt.IsEnabled &&
                !reopened.Apply.IsEnabled,"no automatic discovery of a receipt");
            await reopened.LoadVolumeReceipt(receiptFile);
            Need(reopened.OriginalHash.Text==sha && reopened.Apply.IsEnabled && reopened.ResumePlan==null &&
                reopened.HashHint.Text.Contains("来源可信") && reopened.HistoryKey.Text=="","receipt only supplies a reference");
            await Capture(reopened,"import");
            await Capture(reopened,"import-small",true,true);
            await reopened.LoadVolumeReceipt(path);
            Need(!reopened.Apply.IsEnabled && reopened.OriginalHash.Text=="" && reopened.StatusLine.Text.Length>0,
                "invalid receipt clears previously imported digest");
            await reopened.LoadVolumeReceipt(receiptFile);
            reopened.Original.Text=previous;
            Need(reopened.OriginalHash.Text=="" && reopened.HistoryKey.Text=="" && !reopened.Apply.IsEnabled,
                "other image loses imported authority");
            await reopened.LoadVolumeReceipt(receiptFile);
            Click(reopened.Apply);
            await Until(()=>reopened.PreviousFields.IsEnabled,"mismatched image checked");
            Need(reopened.ResumePlan==null && reopened.StatusLine.Text.Length>0 && reopened.HistoryKey.Text=="",
                "a valid receipt cannot validate other bytes");
            reopened.Original.Text=path;
            await reopened.LoadVolumeReceipt(receiptFile);
            await Inspect(reopened);
            reopened.KeepHistory.IsChecked=true;
            Need(reopened.HistoryKey.Text==key && reopened.KeyHint.Text.Contains("所选回执") &&
                reopened.Confirm.IsChecked!=true && !reopened.Apply.IsEnabled &&
                NativeVolumeReceipt.Load(receiptFile).Matches(reopened.ResumePlan!),"verified history without inherited consent");
            await Capture(reopened,"import-verified");
            reopened.SetDestination(target);
            reopened.Confirm.IsChecked=true;
            Need(reopened.Apply.IsEnabled,"explicit opt-in after a fresh verification");
            reopened.OriginalHash.Text=sha+" ";
            Need(reopened.ResumePlan==null && reopened.Confirm.IsChecked!=true &&
                reopened.HistoryKey.Text=="" && !reopened.HashHint.Text.Contains("已载入"),
                "editing the digest revokes receipt and consent");
        }
        finally{reopened.Close();}
        var simple=new NewVolumeDialog(null,NativeVolumes.CapacityBytes,
            (_,_)=>throw new InvalidOperationException("not creating a blank"),simple:true);
        try
        {
            simple.ContinueFrom("",_=>null);
            Need(!simple.Apply.IsEnabled && !simple.ChooseReceipt.IsEnabled && simple.HashBox.Visibility==Visibility.Collapsed &&
                simple.OriginalHash.IsReadOnly && !simple.ReceiptTitle.Text.Contains("SHA"),"no technical input required");
            simple.Original.Text=path;
            Need(!simple.Apply.IsEnabled && simple.ChooseReceipt.IsEnabled,"no unattended trust");
            simple.OriginalHash.Text=sha;
            Need(!simple.Apply.IsEnabled,"hidden text never grants authority");
            simple.OriginalHash.Clear();
            await simple.LoadVolumeReceipt(receiptFile);
            Need(simple.Apply.IsEnabled && simple.HashHint.Text.Contains("已载入凭证") &&
                simple.ResumePlan==null,"trusted selection required before full check");
            await Capture(simple,"simple-edit");
            simple.Original.Text=previous;
            Need(!simple.Apply.IsEnabled && simple.OriginalHash.Text=="","different image clears credential");
            await simple.LoadVolumeReceipt(receiptFile);
            Click(simple.Apply);
            await Until(()=>simple.PreviousFields.IsEnabled,"simple mismatch");
            Need(simple.ResumePlan==null && simple.StatusLine.Text.Length>0 && !simple.Fields.IsVisible,
                "credential does not match a different complete image");
            simple.Original.Text=path;
            await simple.LoadVolumeReceipt(receiptFile);
            Click(simple.Apply);
            await Until(()=>simple.PreviousFields.IsEnabled,"simple inspect");
            Need(simple.ResumePlan?.Sha256==sha && !simple.PreservingHistory &&
                simple.HistoryChoice.Visibility==Visibility.Collapsed && !simple.KeepHistory.IsEnabled &&
                simple.KeyPanel.Visibility==Visibility.Collapsed && simple.HistoryKey.Text=="" &&
                simple.SizeHint.Text.Contains("还可放") && !simple.PreviousFacts.Text.Contains("检查点") &&
                simple.Apply.Content as string=="打开新版本" && !simple.Apply.IsEnabled,"simple edit after verified receipt");
            simple.SetDestination(path);
            Need(!simple.Confirm.IsEnabled && !simple.Apply.IsEnabled,"never target original");
            simple.SetDestination(target);
            simple.Confirm.IsChecked=true;
            Need(simple.Apply.IsEnabled && simple.Destination=="","new output after independent consent");
            await Capture(simple,"simple-edit-ready");
            await Capture(simple,"simple-edit-compact",true,true);
            simple.KeepHistory.IsChecked=true;
            Need(!simple.Apply.IsEnabled && !simple.Confirm.IsEnabled,"hidden history cannot change copy semantics");
            simple.KeepHistory.IsChecked=false;
            simple.Confirm.IsChecked=true;
            Need(simple.Apply.IsEnabled,"renewed consent");
            simple.OriginalHash.Text=old;
            Need(simple.ResumePlan==null && simple.Confirm.IsChecked!=true && !simple.Apply.IsEnabled,
                "hidden change revokes simple selection");
        }
        finally{simple.Close();}
        var known=new NewVolumeDialog(null,NativeVolumes.CapacityBytes,
            (_,_)=>throw new InvalidOperationException("not creating a blank"),simple:true);
        try
        {
            known.ContinueFrom(path,p=>p==path?sha:null,(p,digest)=>p==path && digest==sha?key:null);
            Need(known.Apply.IsEnabled && known.HashHint.Text.Contains("直接核对") &&
                known.OriginalHash.Text==sha && known.ResumePlan==null,"exact in-window selection");
            Click(known.Apply);
            await Until(()=>known.PreviousFields.IsEnabled,"known version full reread");
            Need(known.ResumePlan?.Sha256==sha && known.HistoryChoice.Visibility!=Visibility.Visible &&
                known.HistoryKey.Text=="" && !known.Apply.IsEnabled,"remembered edit reread, no carried permission");
        }
        finally{known.Close();}
        Console.WriteLine("PASS  simple edit validates the selected receipt, resists stale input and keeps the old disk");
        Need(before.SequenceEqual(Contents()),"no change to source folder");
        Console.WriteLine("PASS  receipt exported, reloaded in a fresh window and checked against full image");
        Console.WriteLine("PASS  active drive receipts, preserved identities, key check, selection and consent");
    }
}
