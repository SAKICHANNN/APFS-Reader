using System.Globalization;
using System.IO;
using System.Windows;
using Apfs.Desktop;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task RecoveryDetailsChecks(string run,Target target,DeviceVolume selected,
        DeviceDialogOperations ops,string index,string log,string copy,string digest,WorkspaceRecoveryResult result)
    {
        bool english=UiLanguage.English;
        UiLanguage.Start(["--lang","en"],CultureInfo.CurrentUICulture);
        try
        {
            var next=result with{Warning="未翻译的提示"};
            var api=ops with{Preview=(_,_,_,_)=>Task.FromResult(next),Recover=(_,_,_,_)=>Task.FromResult(next)};
            List<DeviceReceipt> receipts=[];
            var d=new DeviceWorkspaceDialog(target,'T',selected with{Name="Archive"},receipts.Add,api)
            {
                ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
                Left=-32000,Top=-32000,Width=660,Height=718
            };
            try
            {
                d.Show();
                d.ActionMode.SelectedIndex=3;
                d.IndexFile.Text=index;
                d.IndexDigest.Text=digest;
                d.LogFile.Text=log;
                void Preview(WorkspaceRecoveryResult candidate)
                {
                    next=candidate;
                    d.Destination.Clear();
                    d.Destination.Text=copy;
                    Click(d.Apply);
                    Need(d.Request==null && d.Acknowledge.IsChecked!=true && receipts.Count==0,"no implicit consent");
                }
                var clean=next with{SourceBytes=next.TargetBytes,RecoveredTailBytes=0,SourceSha256=next.TargetSha256};
                var header=clean with{SourceBytes=4096,TargetBytes=4096,Generation=0,Blocks=0,PayloadBytes=0};
                foreach(var bad in new[]{next with{Generation=long.MaxValue},next with{SourceId=new('0',64)},
                    next with{SourceSha256="?"},next with{TargetSha256=next.SourceSha256},next with{Blocks=-1},
                    next with{PayloadBytes=long.MaxValue},next with{SourceBytes=long.MinValue},
                    next with{TargetBytes=long.MaxValue},next with{RecoveredTailBytes=0},
                    header with{Generation=1},header with{Blocks=1,PayloadBytes=1},clean with{Generation=0},
                    clean with{TargetSha256=result.SourceSha256},clean with{SourceBytes=42500,TargetBytes=42500}})
                {
                    Preview(bad);
                    Need(d.Receipt.Text=="" && d.Outcome.Visibility==Visibility.Collapsed &&
                        d.Message.Text.Contains("do not agree"),"inconsistent preview cannot prompt publication");
                }
                Preview(header);
                Need(!d.Apply.IsEnabled && d.Summary.Text.Contains("no commits") &&
                    !d.Summary.Text.Contains("retained") && !d.Use.IsVisible,"no save for an empty journal");
                Preview(clean);
                Need(d.Summary.Text.Contains("No bytes excluded") && !d.Summary.Text.Contains("missing"),
                    "no loss claimed for a clean log");
                Preview(result with{SourceBytes=result.TargetBytes+1,RecoveredTailBytes=1});
                Need(d.Summary.Text.Contains("1 unsaved byte is excluded"),"a partial page may be only one byte");
                Preview(result);
                Need(d.Summary.Text.Contains("Recent edits may be missing") &&
                    d.Summary.Text.Contains($"{result.RecoveredTailBytes:N0} unsaved bytes") &&
                    d.Summary.Text.Contains($"{result.TargetBytes:N0} of {result.SourceBytes:N0}") &&
                    d.Summary.Text.Contains("entire original") && d.Summary.Text.Contains("latest version") &&
                    !d.Summary.Text.Any(c=>c>=0x4e00 && c<=0x9fff),"loss, scope and freshness in English");
                d.Viewport.ScrollToEnd();
                await CenterSnap(d,Path.Combine(run,"recovery-en"));
                d.Receipt.Text=result.TargetSha256;
                d.Acknowledge.IsChecked=true;
                Click(d.Apply);
                Need(receipts.Count==0 && d.Request==null,"displayed source digest must match");
                Preview(result);
                d.Acknowledge.IsChecked=true;
                Click(d.Apply);
                Need(receipts.Single().Sha256==result.TargetSha256 && d.Receipt.Text==result.TargetSha256 &&
                    d.Summary.Text.Contains("SHA-256 of the copy") && d.Summary.Text.Contains("missing") &&
                    !d.Summary.Text.Contains("entire original"),"copy digest and retained range");
            }
            finally{d.Close();}
            Console.WriteLine("PASS  recovery sizes, uncommitted bytes and receipt ownership in English");
        }
        finally{UiLanguage.Start(["--lang",english?"en":"zh"],CultureInfo.CurrentUICulture);}
    }
}
