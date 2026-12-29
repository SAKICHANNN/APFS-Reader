using System.IO;
using System.Windows;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task LocalDriveHome(string path,DriveStatus end)
    {
        var active=end with{WorkspaceGeneration=0,WorkspaceBytes=4096,WorkspaceSha256=null};
        string header=new('A',64),final=end.WorkspaceSha256!;
        string requested=path;
        int creates=0,connects=0,scans=0,confirms=0;
        var opened=new List<string>();
        var inventory=new List<DriveStatus>();
        bool stale=false,wrongVolume=false,fail=false;
        char[] free=[];
        var window=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>(inventory.ToArray()),letters:()=>free)
        {
            HomeOps=new(_=>{scans++;throw new InvalidOperationException();},
                (_,_,_,_)=>throw new InvalidOperationException(),
                (current,_)=>{confirms++;return Task.FromResult(stale?current with{VolumeSerialNumber=999}:current);},
                opened.Add),
            LocalOps=new((file,label,_)=>
            {
                creates++;
                var image=new ImageResult(LocalDrives.StarterPath(file),label,4<<20,new string('C',64),
                    end.ContainerId,end.VolumeId,0,0,0,0,null,null,null);
                return Task.FromResult(new CreatedLocalDrive(image,file,header));
            },(request,expected,_)=>
            {
                connects++;
                if(fail)throw new IOException("Simulated startup failure");
                if(!request.LocalDrive || request.Images.Single()!=LocalDrives.StarterPath(requested) ||
                    request.Workspace!=requested || request.Letter!='U' || request.CreateWorkspace ||
                    expected!=(active.WorkspaceGeneration==0?header:final))throw new InvalidDataException();
                var drive=wrongVolume?active with{VolumeId=Guid.NewGuid()}:active;
                inventory.Add(drive);
                return Task.FromResult(drive);
            }),
            ShowActivated=false,ShowInTaskbar=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-32000,Top=-32000
        };
        window.ShowHome(true);
        try
        {
            window.Show();
            await Until(()=>window.Actions.IsEnabled && window.HomeEdit.IsVisible,"local home readiness");
            await window.StartLocal(new(path,"Studio",null));
            Need(creates==0 && connects==0 && opened.Count==0,"no files without an available letter");
            free=['U','V'];
            fail=true;
            await window.StartLocal(new(path,"Studio",null));
            Need(creates==1 && connects==1 && window.LocalCheck(path)==header && opened.Count==0,
                "recover a new pair when the drive letter was lost");
            var retry=window.LocalDialog(true);
            try{Need(retry.FullPath.Text==path && !retry.PickCheck.IsEnabled,"retry the known pair");}
            finally{retry.Close();}
            fail=false;
            await window.StartLocal(new(path,null,header));
            Need(creates==1 && connects==2 && opened.SequenceEqual(new[]{active.Root}) &&
                window.Notice.Text.Contains(LocalDriveText.Finish),"retry without creating or choosing another pair");
            await window.StartLocal(new(path,null,header));
            Need(connects==2 && opened.Count==2 && confirms==2,"reuse this exact session");
            stale=true;
            await window.StartLocal(new(path,null,header));
            stale=false;
            Need(connects==2 && opened.Count==2 && confirms==3,"block a reassigned letter");
            Need(window.RememberFinal(end) && window.LocalCheck(path)==final,"advance on verified disconnect");
            window.RememberImageLog(end);
            Need(window.SelectedImageCheck?.WorkspaceSha256==final && window.HomeSaved.IsVisible &&
                window.HomeExport.IsVisible,"make the updated check available on Home");
            var resume=window.LocalDialog(true);
            try{Need(resume.FullPath.Text==path && !resume.PickCheck.IsEnabled,"use the exact checked workspace");}
            finally{resume.Close();}
            inventory.Clear();
            await window.StartLocal(new(path,null,header));
            Need(connects==2 && opened.Count==2,"reject stale plans");
            active=end with{SessionId=Guid.NewGuid(),WorkspaceSha256=null};
            await window.StartLocal(new(path,null,final));
            Need(connects==3 && opened.Count==3 && creates==1,"fresh checked session");
            inventory.Clear();
            active=active with{SessionId=Guid.NewGuid(),WorkspaceGeneration=0,WorkspaceBytes=4096};
            wrongVolume=true;
            requested=Path.Combine(Path.GetDirectoryName(path)!,"Other",Path.GetFileName(path));
            await window.StartLocal(new(requested,"Studio",null));
            Need(connects==4 && creates==2 && inventory.Count==1 && opened.Count==3 && scans==0,
                "never reveal another volume with matching names or perform physical discovery");
        }
        finally
        {
            window.Close();
            if(window.ReviewingReceipts)Click(window.ExitWithout);
        }
        Console.WriteLine("PASS  checked local drive handoff, retry, reuse, new volume identity and stale letters");
    }
}
