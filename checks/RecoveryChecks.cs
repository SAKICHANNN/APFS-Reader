using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Only consume the synthetic directory printed by Suite.WorkspaceRecoveryTests.
    // No HWND, drive discovery, file dialog or clipboard is needed.
    static async Task RecoveryChecks(string fixture)
    {
        Need(fixture.Length==40 && Guid.TryParseExact(fixture[8..],"N",out var id) &&
            fixture=="recover-"+id.ToString("N"),"synthetic fixture name");
        string scratch=Path.Combine(Root,"scratch"),seed=Path.Combine(scratch,fixture);
        static void Local(string path)=>Need((File.GetAttributes(path)&
            (FileAttributes.ReparsePoint|FileAttributes.Offline))==0,"local fixture");
        foreach(string dir in new[]{Root,Screens,scratch,seed})Local(dir);
        string image=Path.Combine(seed,"blank.apfs"),cut=Path.Combine(seed,"cut.apfswork"),
            clean=Path.Combine(seed,"clean.apfswork"),metadata=Path.Combine(seed,"metadata.apfswork");
        Local(image);
        Need(new FileInfo(image).Length==4<<20,"4 MiB source");
        static byte[] Log(string path)
        {
            Local(path);
            Need(new FileInfo(path).Length is >=4096 and <=1048576,"bounded fixture");
            var bytes=File.ReadAllBytes(path);
            Need(bytes.AsSpan().StartsWith("APFSLOG1"u8),"workspace header");
            return bytes;
        }
        static string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
        byte[] prefix=Log(clean),input=Log(cut),extended=Log(metadata);
        Need(input.Length-prefix.Length==4197 && input.AsSpan().StartsWith(prefix) &&
            prefix.AsSpan().EndsWith("COMMIT02"u8) && extended.Length>input.Length &&
            extended.AsSpan().StartsWith(input),"known interrupted tail");
        string run="recovery-ui-"+Guid.NewGuid().ToString("N"),work=Path.Combine(scratch,run);
        foreach(var dir in new[]{work,Path.Combine(Screens,run)})
        {
            Need(!Directory.Exists(dir),"fresh output");
            Directory.CreateDirectory(dir);
            Local(dir);
        }
        string destination=Path.Combine(work,"恢复副本-"+new string('长',48)+".apfswork");
        void Untouched()=>Need(!File.Exists(destination) && !Directory.EnumerateFiles(work,"*.partial").Any() &&
            Log(cut).SequenceEqual(input),"no implicit publication");
        var request=new DriveRequest{Images=[image]};
        var plan=WorkspaceRecovery.Preview(request,cut,destination);
        Need(plan.SourceSha256==Hash(input) && plan.TargetSha256==Hash(prefix) &&
            plan.RecoveredTailBytes==4197 && plan.Generation>0,"exact preview hashes and retained generation");
        Untouched();
        var c=new DriveCenter(new("测试卷","本机合成样本",request),
            list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>([]),letters:()=>[]);
        var root=(FrameworkElement)c.Content;
        async Task Render(string name,FrameworkElement focus,int width,int height)
        {
            var size=new Size(width,height);
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            c.Scroll.ScrollToVerticalOffset(focus.TranslatePoint(new(),c.Actions).Y+15);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            root.UpdateLayout();
            Need(PresentationSource.FromVisual(root)==null && c.Scroll.ScrollableWidth==0,"detached vertical layout");
            if(focus==c.RecoveryPane)
                Need(c.RecoveryDetails.ActualHeight is >80 and <180 && c.RecoveryDetails.ExtentHeight>
                    c.RecoveryDetails.ViewportHeight,"bounded, scrollable full paths and receipt");
            foreach(Control b in focus==c.RecoveryPane?
                new Control[]{c.RecoveryConsent,c.RecoveryBack,c.RecoveryApply,c.RecoveryDetails}:
                [c.CheckLog,c.CompactLog,c.RecoverLog,c.SaveImage])
            {
                if(b.Visibility!=Visibility.Visible)continue;
                var origin=b.TranslatePoint(new(),focus);
                Need(b.Focusable && b.IsTabStop && b.ActualWidth>30 && b.ActualHeight>10 && origin.X>=-1 &&
                    origin.X+b.ActualWidth<=focus.ActualWidth+1 && origin.Y+b.ActualHeight<=focus.ActualHeight+1,
                    "reachable "+b.Name);
            }
            await CenterSnap(c,Path.Combine(run,name));
        }
        async Task Preview()
        {
            await c.PreviewRecovery(destination);
            Need(c.RecoveryPane.Visibility==Visibility.Visible && !c.RecoveryApply.IsEnabled &&
                c.RecoveryConsent.IsChecked!=true && c.RecoveryDetails.Text.Contains(plan.SourceSha256) &&
                c.RecoveryDetails.Text.Contains(destination) && c.RecoverySummary.Text.Contains($"{4197:N0}") &&
                c.RecoverySummary.Text.Contains($"{plan.Generation:N0}") && c.RecoverySummary.Text.Contains("缺失"),
                "preview before consent "+c.Notice.Text);
            Untouched();
        }
        async Task Confirm()
        {
            c.RecoveryConsent.IsChecked=true;
            Click(c.RecoveryApply);
            await Until(()=>c.Actions.IsEnabled,"recovery finished",30000);
            Need(!c.RecoveryApply.IsEnabled && c.RecoveryConsent.IsChecked!=true,"one use approval");
        }
        try
        {
            c.LocalChanges.IsChecked=true;
            c.SelectLog(cut,true);
            Need(c.LogActions.Visibility==Visibility.Collapsed,"no recovery on a new workspace");
            c.SelectLog(clean,false);
            await c.PreviewRecovery(destination);
            Need(c.RecoveryPane.Visibility==Visibility.Collapsed && c.Notice.Text.Contains("没有未提交"),"clean log refused");
            c.SelectLog(cut,false);
            Need(c.LogActions.Visibility==Visibility.Visible && c.SaveImage.Visibility==Visibility.Visible,"existing workspace actions");
            await Render("actions",c.LocalSetup,622,390);
            await Preview();
            await Render("preview",c.RecoveryPane,857,640);
            c.RecoveryApply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Need(c.Actions.IsEnabled,"disabled invocation refused");
            c.RecoveryContrast(true);
            await Render("contrast",c.RecoveryPane,692,448);
            Need(c.RecoveryPane.Background==SystemColors.WindowBrush &&
                c.RecoverySummary.Foreground==SystemColors.WindowTextBrush,"system contrast colors");
            c.RecoveryContrast(false);
            c.RecoveryConsent.IsChecked=true;
            Click(c.RecoveryBack);
            Need(!c.RecoveryApply.IsEnabled && c.RecoveryPane.Visibility==Visibility.Collapsed,"cancel clears consent");
            await Preview();
            c.RecoveryConsent.IsChecked=true;
            c.Sources.SelectedIndex=1;
            Need(c.RecoveryPane.Visibility==Visibility.Collapsed && !c.RecoveryApply.IsEnabled,"changing source revokes approval");
            c.Sources.SelectedIndex=0;
            c.LocalChanges.IsChecked=true;
            string other=Path.Combine(work,"interrupted.apfswork");
            using(var f=new FileStream(other,FileMode.CreateNew,FileAccess.Write))f.Write(input);
            c.SelectLog(other,false);
            await Preview();
            using(var f=new FileStream(other,FileMode.Append,FileAccess.Write))f.Write(extended.AsSpan(input.Length));
            await Confirm();
            Need(c.Notice.Text.Contains("SHA-256") && Log(other).SequenceEqual(extended),"changed tail refused "+c.Notice.Text);
            Untouched();
            c.SelectLog(cut,false);
            string occupied=Path.Combine(work,"occupied.apfswork");
            await c.PreviewRecovery(occupied);
            using(var f=new FileStream(occupied,FileMode.CreateNew,FileAccess.Write))f.Write(input);
            await Confirm();
            Need(c.RecoveryPane.Visibility==Visibility.Collapsed && c.Notice.Text.Contains("存在") &&
                Log(occupied).SequenceEqual(input),"no replacement after preview "+c.Notice.Text);
            Untouched();
            await Preview();
            await Confirm();
            string receipt=c.RecoveryDetails.Text;
            c.RecoveryDetails.SelectAll();
            Need(c.RecoveryDetails.IsReadOnly && c.RecoveryDetails.SelectedText==receipt &&
                new[]{image,cut,destination,plan.SourceSha256,plan.TargetSha256,"保留","旧内容"}.All(receipt.Contains) &&
                c.RecoveryApply.Visibility==Visibility.Collapsed && c.RecoveryTitle.Text.Contains("核验"),
                "selectable receipt "+c.Notice.Text);
            Need(Log(destination).SequenceEqual(prefix) && Log(cut).SequenceEqual(input) &&
                Equals(c.LogName.ToolTip,cut) && c.Letters.Items.Count==0,"exact copy, original still selected");
            c.RecoveryDetails.Select(0,0);
            c.RecoveryDetails.ScrollToHome();
            await Render("receipt",c.RecoveryPane,692,448);
            Click(c.RecoveryBack);
            Need(c.LogActions.Visibility==Visibility.Visible && !c.RecoveryApply.IsEnabled,"back to maintenance");
            await c.PreviewRecovery(destination);
            Need(c.RecoveryPane.Visibility==Visibility.Collapsed && Log(destination).SequenceEqual(prefix),"occupied target refused");
        }
        finally{c.Close();}
        Console.WriteLine("PASS  workspace recovery preview, approval, changed tail and exact copy "+run);
    }
}
