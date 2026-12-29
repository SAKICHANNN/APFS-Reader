using System.Globalization;
using System.IO;
using System.Windows;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task WorkspaceCheckDialogs(string folder,string image,string log,string earlier,string digest,int step)
    {
        DriveCenter Manager()=>new(new("Studio","Offline",new DriveRequest{Images=[image]}),
            list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>([]),letters:()=>[]);
        var end=new DriveStatus
        {
            SessionId=Guid.NewGuid(),HostPid=158,StartedUtc=DateTimeOffset.UtcNow,Letter='U',
            SourceKind="image",SourceName=Path.GetFileName(image),ContainerId=Guid.NewGuid(),VolumeId=Guid.NewGuid(),
            VolumeName="Studio",VolumeSerialNumber=21,VolumeXid=1,Partition=1,Checkpoint=1,
            ReadOnly=false,WorkspaceName=Path.GetFileName(log),WorkspaceGeneration=step,
            WorkspaceBytes=new FileInfo(log).Length,WorkspaceSha256=digest
        };
        string path=Path.Combine(folder,"Session.apfscheck");
        var first=Manager();
        try
        {
            first.RememberImageLog(end);
            var selected=first.SelectedImageCheck!;
            Need(selected?.WorkspaceSha256==digest && first.HomeSaved.Visibility==Visibility.Visible &&
                first.HomeExport.Content.ToString()=="保存核对记录","save action for the journal only");
            first.SavedDigest.Text=new string('A',64);
            await first.SaveImageCheck(selected!,path);
            Need(!File.Exists(path) && first.SelectedImageCheck==null,"do not save from changed displayed text");
            first.SavedDigest.Text=digest;
            first.ShowHome(true);
            await first.SaveImageCheck(selected!,path);
            Need(ImageWorkspaceReceipt.Load(path).WorkspaceSha256==digest &&
                first.HomeSavedHint.Text.Contains("已保存") && first.HomeExport.Content.ToString()!.Contains("再存"),
                "saved through the active history selection");
        }
        finally{first.Close();}

        UiLanguage.Start(["--lang","en"],CultureInfo.CurrentUICulture);
        var fresh=Manager();
        try
        {
            fresh.LocalChanges.IsChecked=true;
            fresh.SelectLog(log,false);
            Need(fresh.PlanConnection('U').Expected==null && fresh.PickImageCheck.Visibility==Visibility.Visible &&
                fresh.PickImageCheck.Content.ToString()=="Use saved check","no automatic trust from nearby records");
            await fresh.LoadImageCheck(path);
            Need(fresh.PlanConnection('U').Expected==digest && fresh.LocalHint.Text.Contains("Session.apfscheck") &&
                fresh.PickImageCheck.Content.ToString()=="Choose another check","ready for checked reconnect");
            await fresh.MaintainSelected(null);
            Need(fresh.Notice.Text.Contains("Matches the saved workspace check"),"verify current journal "+fresh.Notice.Text);
            // The manager is deliberately offscreen. Give the ordinary
            // dialog the same selection without creating an owner HWND.
            string compact=Path.Combine(folder,"Smaller.apfswork");
            await fresh.MaintainSelected(compact);
            Need(File.Exists(compact),"verified compact output "+fresh.Notice.Text);
            var save=new ImageDialog(fresh.CurrentImage()!);
            try{Need(save.Expected.IsReadOnly && save.Expected.Text==digest,"also pin standalone export");}
            finally{save.Close();}
            fresh.SelectLog(compact,false);
            string compactDigest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(compact)));
            Need(fresh.PlanConnection('U').Expected==compactDigest && compactDigest!=digest &&
                fresh.PickImageCheck.Visibility==Visibility.Collapsed,"remember the compact copy independently");
            fresh.SelectLog(earlier,false);
            Need(fresh.PlanConnection('U').Expected==null,"new journal requires a new selection");
            await fresh.LoadImageCheck(path);
            await fresh.MaintainSelected(null);
            Need(fresh.Notice.Text.Contains("differs from the saved version") &&
                fresh.PlanConnection('U').Expected==digest,"earlier valid prefix cannot pass as current");
            string rejected=Path.Combine(folder,"NotPublished.apfswork");
            int stages=Directory.GetFiles(folder,"*.partial").Length;
            await fresh.MaintainSelected(rejected);
            Need(!File.Exists(rejected) && Directory.GetFiles(folder,"*.partial").Length==stages,
                "mismatched old version cannot create a compact output or a stage");
            await fresh.LoadImageCheck(Path.Combine(folder,"not-here.apfscheck"));
            Need(fresh.LogActions.Visibility==Visibility.Collapsed && !fresh.Connect.IsEnabled &&
                fresh.EarlierDialog()==null,"a bad check clears the draft");
            fresh.SelectLog(log,false);
            var load=fresh.LoadImageCheck(path);
            fresh.SelectLog(earlier,false);
            await load;
            Need(fresh.PlanConnection('U').Expected==null && fresh.PlanConnection('U').Request.Workspace==earlier,
                "a late check cannot bind to another selection");
        }
        finally{fresh.Close();UiLanguage.Start(["--lang","zh"],CultureInfo.CurrentUICulture);}
        Console.WriteLine("PASS  save workspace check, close, reload in another language and detect an older complete copy");
    }
}
