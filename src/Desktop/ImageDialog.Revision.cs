using System.IO;
using System.Windows;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

public partial class ImageDialog
{
    string? selectedCheck;
    bool CanPreserve=>inputs is {Live:null,ClosedLocal:false};
    bool DiskCopy=>inputs?.Disk==true;
    bool Preserving=>CanPreserve && (DiskCopy || PreserveVolume.IsChecked==true);

    // The desktop report is about the entire published file, including both GPTs.
    static ImageResult DiskSummary(DiskRevisionResult disk)=>new(disk.Path,disk.Label,disk.Bytes,disk.Sha256,
        disk.ContainerId,disk.VolumeId,disk.Files,disk.Folders,disk.DataBytes,disk.FreeBytes,
        disk.SourceSha256,disk.WorkspaceSha256,disk.Generation);

    bool ValidCheck
    {
        get
        {
            if(!CanPreserve)return true;
            if(Reviewed)return ConfirmReview.IsChecked==true;
            string value=Expected.Text;
            if((inputs!.Expected??selectedCheck) is string pin && pin!=value)return false;
            return !Preserving || value.Length==64 && value.All(char.IsAsciiHexDigit) && value.Any(c=>c!='0');
        }
    }

    void ShowSaveMode()
    {
        bool keep=Preserving;
        bool bound=inputs!.Expected!=null || selectedCheck!=null;
        Explanation.Text=DiskCopy?SetupText.DiskCopyIntro:keep?SetupText.PrivateIntro:SetupText.ExportDescription;
        Safety.Text=keep?SetupText.PrivateWarning:SetupText.ExportDetails;
        Apply.Content=keep?SetupText.PrivateAction:SetupText.CheckExport;
        SizeField.Visibility=SaveSpace.Visibility=keep?Visibility.Collapsed:Visibility.Visible;
        Capacity.IsEnabled=SaveSpace.IsEnabled=!keep;
        UseCheck.Visibility=keep && inputs.Expected==null?Visibility.Visible:Visibility.Collapsed;
        UseCheck.Content=selectedCheck==null?DriveText.UseCheck:DriveText.ChangeCheck;
        Identity.Header=keep?(bound?SetupText.PrivateBound:SetupText.PrivatePaste):
            bound?SetupText.BoundDigest:SetupText.VerifyDigest;
        HashHint.Text=bound?SetupText.ChangeStops:keep?SetupText.PrivateProof:SetupText.WorkspaceHashHint;
        Expected.IsReadOnly=bound;
        ShowRecovery();
    }

    static string RevisionError(Exception error,string detail)=>error switch
    {
        NotSupportedException=>SetupText.PrivateUnsupported,
        InvalidDataException e when e.Message.StartsWith("APFS existing image:",StringComparison.Ordinal)=>
            SetupText.PrivateUnsupported,
        InvalidDataException=>SetupText.PrivateMismatch,
        _=>detail
    };

    async void CheckClick(object sender,RoutedEventArgs e)
    {
        if(active!=null || Result!=null || !Preserving || inputs!.Expected!=null)return;
        try
        {
            var picker=new OpenFileDialog
            {
                AddToRecent=false,DereferenceLinks=false,CheckFileExists=true,Multiselect=false,
                DefaultExt=".apfscheck",Filter=DriveText.CheckFilter,Title=DriveText.OpenCheckTitle
            };
            if(picker.ShowDialog(this)==true)await ReadRevisionCheck(picker.FileName);
        }
        catch(Exception error){Status(Display.Error(error),true);}
    }

    internal async Task ReadRevisionCheck(string path)
    {
        if(active!=null || Result!=null || !Preserving || inputs!.Expected!=null)return;
        using var cancel=new CancellationTokenSource();
        active=cancel;
        Fields.IsEnabled=Apply.IsEnabled=false;
        checkedAttempt=true;
        ForgetRecovery();
        selectedCheck=null;
        Expected.Clear();
        Status(DriveText.ReadingCheck);
        string? problem=null;
        try
        {
            var check=await Task.Run(()=>ImageWorkspaceReceipt.Load(path,cancel.Token),cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            selectedCheck=Expected.Text=check.WorkspaceSha256;
            Identity.IsExpanded=false;
        }
        catch(OperationCanceledException){problem=SetupText.ExportCanceled;}
        catch(Exception){problem=LocalDriveText.CheckProblem;}
        finally
        {
            active=null;
            Fields.IsEnabled=Back.IsEnabled=true;
            ValidateFields();
            if(problem!=null)Status(problem,true);
            if(closeAfterCancel)Close();
        }
    }
}
