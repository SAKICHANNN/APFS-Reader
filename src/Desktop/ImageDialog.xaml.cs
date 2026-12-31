using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Apfs.Core;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

internal sealed record ImageInputs(string Image,string Workspace,string? Expected=null,DriveStatus? Live=null,
    bool ClosedLocal=false)
{
    internal bool Disk=>Live==null && !ClosedLocal && Image.EndsWith(".img",StringComparison.OrdinalIgnoreCase);

    internal static ImageInputs? ClosedImage(DriveRequest request,string workspace,string? expected)
    {
        if(request.Demo || request.Device!=null || request.Images is not [string image] ||
            request.Snapshot!=null || request.Checkpoint is 0 or >int.MaxValue ||
            request.ExpectedVolumeXid!=null && request.ExpectedVolumeXid!=request.Checkpoint ||
            !Path.IsPathFullyQualified(image))return null;
        var pair=new ImageInputs(image,workspace,expected);
        if(pair.Disk)
            return request.Partition is null or 1 && !request.LocalDrive && request.PartitionIndex==null &&
                !request.AllowPartial && !request.ResourceStreams?pair:null;
        return image.EndsWith(".apfs",StringComparison.OrdinalIgnoreCase)?pair:null;
    }
}

public partial class ImageDialog:Window
{
    sealed record SizeChoice(int? MiB,string Name,bool Fit=false)
    {
        public override string ToString()=>Name;
    }

    readonly ImageInputs? inputs;
    CancellationTokenSource? active;
    string? destination,pathWarning;
    string PathHint=>DiskCopy?SetupText.DiskCopyPath:SetupText.PathHint;
    bool loaded,closeAfterCancel;
    internal DetachedWorkspace? Detached {get;private set;}
    internal ImageResult? Result {get;private set;}

    internal ImageDialog(ImageInputs? source=null)
    {
        if(source is {ClosedLocal:true} && (source.Live!=null ||
            LocalDrives.StarterPath(source.Workspace)!=source.Image ||
            source.Expected is {} proof && (proof.Length!=64 || !proof.All(char.IsAsciiHexDigit) || proof.All(c=>c=='0'))))
            throw new ArgumentException(DriveText.SourceChanged);
        InitializeComponent();
        inputs=source;
        var work=SystemParameters.WorkArea;
        MinWidth=Math.Min(MinWidth,Math.Max(430,work.Width-18));
        MinHeight=Math.Min(MinHeight,Math.Max(340,work.Height-18));
        Width=Math.Clamp(work.Width-52,MinWidth,Math.Max(MinWidth,Width));
        Height=Math.Clamp(work.Height-65,MinHeight,source==null?602:738);
        bool blank=source==null;
        Title=Heading.Text=blank?SetupText.NewImage:SetupText.ExportImage;
        Explanation.Text=blank?SetupText.CreateDescription:SetupText.ExportDescription;
        Safety.Text=blank?
            SetupText.BlankDetails:
            SetupText.ExportDetails;
        Apply.Content=blank?SetupText.CreateImage:SetupText.CheckExport;
        if(source!=null)
        {
            Inputs.Visibility=Identity.Visibility=Visibility.Visible;
            Original.Text=SetupText.OriginalImage+DriveCenter.Label(Path.GetFileName(source.Image));
            Journal.Text=SetupText.Workspace+DriveCenter.Label(Path.GetFileName(source.Workspace));
            Original.ToolTip=DriveCenter.Label(source.Image);
            Journal.ToolTip=DriveCenter.Label(source.Workspace);
            NameField.Visibility=Visibility.Collapsed;
            Grid.SetColumn(SizeField,0);
            Grid.SetColumnSpan(SizeField,3);
            if(DiskCopy)
            {
                Title=Heading.Text=SetupText.SaveDiskImage;
                Destination.Text=PathHint;
                AutomationProperties.SetHelpText(FullPath,PathHint);
            }
            else if(CanPreserve)PreserveVolume.Visibility=Visibility.Visible;
            if(!LocalExport)Capacity.Items.Add(new SizeChoice(null,SetupText.SameSize));
            if(!DiskCopy && (source.Live==null || LocalExport))Capacity.Items.Add(new SizeChoice(null,SetupText.FitSize,true));
            bool pinned=source.Expected!=null;
            Identity.Header=pinned?SetupText.BoundDigest:SetupText.VerifyDigest;
            Identity.IsExpanded=!pinned && source.Live==null && !DiskCopy;
            HashHint.Text=pinned?SetupText.ChangeStops:
                SetupText.WorkspaceHashHint;
            Expected.Text=source.Expected??"";
            Expected.IsReadOnly=pinned;
        }
        if(source?.Live is {} live)
        {
            // A local drive negotiates a measured export. An ordinary
            // editable image still requires a fixed, fully funded size.
            SaveSpace.Visibility=Visibility.Collapsed;
            SaveSpace.IsEnabled=false;
            Title=Heading.Text=SetupText.DisconnectTitle(live.Letter);
            Explanation.Text=SetupText.CloseFirst;
            Safety.Text=LocalExport?SetupText.LocalDetach:SetupText.DetachDetails;
            if(LocalExport)
            {
                SizeField.Visibility=Visibility.Collapsed;
                Capacity.IsEnabled=false;
            }
            Expected.IsReadOnly=true;
            Identity.Visibility=Visibility.Collapsed;
            Apply.Content=SetupText.DetachSave;
        }
        if(source is {ClosedLocal:true})
        {
            Title=Heading.Text=ReviewOnly?LocalDriveText.ReviewTitle:LocalDriveText.CheckedTitle;
            Explanation.Text=ReviewOnly?LocalDriveText.ReviewInfo:LocalDriveText.CheckedInfo;
            Safety.Text=LocalDriveText.CopySafety;
            ConfirmReview.Visibility=ReviewOnly?Visibility.Visible:Visibility.Collapsed;
            SaveSpace.Visibility=SizeField.Visibility=Identity.Visibility=Visibility.Collapsed;
            SaveSpace.IsEnabled=Capacity.IsEnabled=false;
            Expected.IsReadOnly=true;
            if(ReviewOnly)Apply.Content=LocalDriveText.SaveReview;
        }
        if(!LocalExport && !DiskCopy)
            foreach(int n in NativeImages.SizesMiB)
                Capacity.Items.Add(new SizeChoice(n,n<1024?$"{n} MiB":$"{n/1024} GiB"));
        Capacity.SelectedIndex=blank?NativeImages.SizesMiB.TakeWhile(n=>n!=64).Count():0;
        Loaded+=(_,_)=>{if(blank){VolumeLabel.Focus();VolumeLabel.SelectAll();}else if(LocalExport || DiskCopy)FullPath.Focus();else Capacity.Focus();};
        loaded=true;
        ValidateFields();
    }

    void ValidateSelection(object sender,RoutedEventArgs args)
    {
        if(!loaded || active!=null || Result!=null)return;
        if(sender==PreserveVolume || sender==Expected)ForgetRecovery();
        if(sender==PreserveVolume && CanPreserve && inputs!.Expected==null && selectedCheck==null)
            Identity.IsExpanded=!Preserving;
        ValidateFields();
    }

    bool LocalExport=>inputs?.Live?.LocalDrive==true || inputs?.ClosedLocal==true;
    bool ReviewOnly=>inputs is {ClosedLocal:true,Expected:null};
    bool SparseOutput=>LocalExport || !Preserving && inputs?.Live==null && SaveSpace.IsChecked==true;

    void ValidateFields()
    {
        string? size=Capacity.SelectedItem is SizeChoice{MiB:not null} choice?choice.Name:null;
        if(CanPreserve)ShowSaveMode();
        SizeHint.Text=Preserving?SetupText.PrivateFolder:inputs?.ClosedLocal==true?LocalDriveText.CopySpace:
            Capacity.SelectedItem is SizeChoice{Fit:true}?SetupText.FitHint(SparseOutput):
            SparseOutput?SetupText.Smaller(size):size!=null?SetupText.FullWrite(size):SetupText.Larger;
        AutomationProperties.SetHelpText(Capacity,SizeHint.Text);
        AutomationProperties.SetHelpText(SaveSpace,SizeHint.Text);
        PreserveVolume.ToolTip=SetupText.PrivateSize;
        AutomationProperties.SetHelpText(PreserveVolume,SetupText.PrivateSize+" "+SetupText.PrivateWarning);
        string label=VolumeLabel.Text;
        string? warning=null;
        if(inputs==null)
        {
            if(string.IsNullOrWhiteSpace(label) || label!=label.Trim() || WindowsNames.HasDisplayControl(label) ||
                label.AsSpan().ContainsAny('/','\\',':') || Encoding.UTF8.GetByteCount(label)>255)
                warning=SetupText.NameHint;
        }
        else if(Expected.Text is {Length:>0} text && (text.Length!=64 || !text.All(char.IsAsciiHexDigit)))
            warning=SetupText.HashLength;
        if(!ValidCheck && !CanReview)warning??=SetupText.PrivateProof;
        warning??=pathWarning;
        Status(warning??"",warning!=null);
        Apply.IsEnabled=warning==null && ValidCheck && Capacity.SelectedItem!=null && destination!=null &&
            (!ReviewOnly || ConfirmReview.IsChecked==true);
    }

    void Status(string text,bool warning=false)
    {
        StatusLine.ToolTip=null;
        StatusLine.Foreground=(Brush)FindResource(warning?"Amber":Result==null?"Muted":"Good");
        StatusLine.Text=DriveCenter.Label(text);
        StatusLine.Visibility=text.Length==0?Visibility.Collapsed:Visibility.Visible;
    }

    void ChooseClick(object sender,RoutedEventArgs e)
    {
        if(active!=null || Result!=null)return;
        try
        {
            var dialog=new SaveFileDialog
            {
                AddToRecent=false,DereferenceLinks=false,CreateTestFile=false,CreatePrompt=false,
                OverwritePrompt=false,AddExtension=true,DefaultExt=DiskCopy?".img":".apfs",
                Filter=DiskCopy?SetupText.DiskFilter:SetupText.ImageFilter,
                FileName=inputs==null?SetupText.BlankName:
                    Path.GetFileNameWithoutExtension(LocalExport?inputs.Workspace:inputs.Image)+
                    (DiskCopy?" · "+SetupText.RevisionDisk:SetupText.ExportSuffix),
                Title=SetupText.ChooseNew
            };
            if(dialog.ShowDialog(this)==true)SetDestination(dialog.FileName);
        }
        catch(Exception ex)
        {
            // A refused replacement path must never leave an older choice armed.
            destination=null;
            FullPath.Text="";
            Destination.Text=PathHint;
            Destination.ToolTip=null;
            Apply.IsEnabled=false;
            Status(Display.Error(ex),true);
        }
    }

    internal void SetDestination(string path)
    {
        if(active!=null || Result!=null)throw new InvalidOperationException();
        FullPath.Text=path;
        if(destination!=path)throw new IOException(pathWarning??(DiskCopy?SetupText.NewDiskName:SetupText.NewFile));
    }

    void PathChanged(object sender,TextChangedEventArgs args)
    {
        if(!loaded || active!=null || Result!=null)return;
        destination=pathWarning=null;
        if(ReviewOnly || recovery!=null)ConfirmReview.IsChecked=false;
        string path=FullPath.Text;
        if(path.Length>0)
        {
            try
            {
                if(DiskCopy)
                {
                    if(!path.EndsWith(".img",StringComparison.OrdinalIgnoreCase))
                        throw new IOException(SetupText.NewDiskName);
                    NativeVolumes.CheckDiskPath(path);
                }
                else NativeImages.ValidateTargetPath(path);
                if(path.Equals(inputs?.Image,StringComparison.OrdinalIgnoreCase) ||
                    path.Equals(Detached?.Image,StringComparison.OrdinalIgnoreCase))
                    throw new IOException(SetupText.ExportFile);
                destination=path;
            }
            catch(Exception ex){pathWarning=Display.Error(ex);}
        }
        Destination.Text=destination==null?PathHint:DriveCenter.Label(Path.GetFileName(destination));
        Destination.ToolTip=destination;
        Destination.Foreground=(Brush)FindResource(destination==null?"Muted":"Ink");
        ValidateFields();
    }

    async void ApplyClick(object sender,RoutedEventArgs e)
    {
        if(Result!=null){DialogResult=true;return;}
        await BeginWork();
    }

    internal async Task BeginWork()
    {
        if(active!=null || Result!=null || !Apply.IsEnabled || destination==null ||
            Capacity.SelectedItem is not SizeChoice choice)return;
        if(FullPath.Text!=destination)return;
        if(inputs?.Live!=null && choice.Fit!=LocalExport)return;
        if(choice.Fit && (choice.MiB!=null || inputs==null || !LocalExport && Detached!=null))return;
        var target=destination;
        bool preserve=Preserving;
        if(!ValidCheck || PreserveVolume.IsChecked==true && !CanPreserve)return;
        var reviewed=Reviewed?recovery:null;
        if(preserve && reviewed==null)checkedAttempt=true;
        bool sparse=SparseOutput;
        string label=VolumeLabel.Text;
        string? expected=Expected.Text.Length==0?null:Expected.Text;
        if(inputs is {ClosedLocal:true} && (inputs.Expected!=expected || !choice.Fit || !sparse ||
            ReviewOnly && ConfirmReview.IsChecked!=true))return;
        using var cancel=new CancellationTokenSource();
        active=cancel;
        Fields.IsEnabled=Apply.IsEnabled=false;
        Meter.Visibility=Visibility.Visible;
        Meter.IsIndeterminate=true;
        Back.Content=SetupText.CancelOperation;
        Status(SetupText.Preparing);
        Meter.BringIntoView();
        var progress=ImageProgress(cancel);
        try
        {
            if(inputs?.Live is {} drive && Detached==null)
            {
                Status(SetupText.CheckingTarget(drive.Letter));
                Detached=await NativeImages.PrepareSaveAsync(drive,target,choice.MiB,cancel.Token);
                // Hand-off completed. Any future attempt in this window must
                // verify this exact receipt without contacting the letter again.
                Title=Heading.Text=SetupText.SaveDetached;
                Explanation.Text=SetupText.Detached(drive.Letter);
                Safety.Text=SetupText.BoundAfter;
                Identity.Visibility=Visibility.Visible;
                Identity.Header=SetupText.BoundDigest;
                HashHint.Text=SetupText.ChangeStops;
                Original.ToolTip=DriveCenter.Label(Detached.Image);
                Journal.ToolTip=DriveCenter.Label(Detached.Workspace);
                Expected.Text=Detached.Status.WorkspaceSha256!;
                Apply.Content=SetupText.CheckExport;
            }
            var receipt=Detached;
            Result=await Task.Run(()=>
            {
                if(receipt!=null)return NativeImages.SaveDetached(receipt,target,choice.MiB,cancel.Token,progress);
                if(inputs==null)return sparse?
                    NativeImages.CreateSparse(target,choice.MiB!.Value,label,cancel.Token,progress):
                    NativeImages.Create(target,choice.MiB!.Value,label,cancel.Token,progress);
                if(inputs.ClosedLocal)
                    return NativeImages.SaveLocalCopy(inputs.Workspace,target,inputs.Expected,cancel.Token,progress);
                if(inputs.Disk)
                {
                    var disk=reviewed!=null?
                        NativeImages.RecoverDiskRevision(inputs.Image,inputs.Workspace,target,reviewed.ReviewId,
                            cancel.Token,progress):
                        NativeImages.SaveDiskRevision(inputs.Image,inputs.Workspace,target,expected!,cancel.Token,progress);
                    return DiskSummary(disk);
                }
                if(reviewed!=null)return NativeImages.RecoverRevision(inputs.Image,inputs.Workspace,target,
                    reviewed.ReviewId,cancel.Token,progress);
                if(preserve)return NativeImages.SaveRevision(inputs.Image,inputs.Workspace,target,expected!,
                    cancel.Token,progress);
                if(choice.Fit)return NativeImages.SaveFitted(inputs.Image,inputs.Workspace,target,sparse,expected,
                    cancel.Token,progress);
                return sparse?
                    NativeImages.SaveSparse(inputs.Image,inputs.Workspace,target,choice.MiB,expected,cancel.Token,progress):
                    NativeImages.Save(inputs.Image,inputs.Workspace,target,choice.MiB,expected,cancel.Token,progress);
            },cancel.Token);
            Fields.Visibility=Visibility.Collapsed;
            Report.Visibility=Visibility.Visible;
            Heading.Text=preserve?SetupText.PrivateSaved:Result.Generation==null?SetupText.Created:SetupText.Exported;
            Explanation.Text=preserve?SetupText.PrivateWarning:SetupText.ReadBack;
            string Size(long bytes)=>LocalExport || preserve?DriveSpace.Format(bytes):Display.Size(bytes);
            Summary.Text=DriveCenter.Label(Result.Label)+"   ·   "+Size(Result.Bytes);
            ResultPath.Text=DriveCenter.Label(Result.Path);
            Stats.Text=SetupText.Summary(Result.Files,Result.Folders,Size(Result.FreeBytes));
            if(sparse)Stats.Text+=" "+SetupText.SavedSpace;
            Digest.Text=Result.Sha256;
            Status(inputs==null?SetupText.ChooseToEdit:
                SetupText.CommitSaved(Result.Generation));
            if(reviewed!=null)
            {
                RecoverySaved=true;
                Heading.Text=LocalDriveText.ReviewSaved;
                Status(LocalDriveText.FreshnessUnknown,true);
                Apply.Content=SetupText.UseImage;
            }
            else if(inputs is {ClosedLocal:true})
            {
                if(ReviewOnly)Heading.Text=LocalDriveText.ReviewSaved;
                Explanation.Text=ReviewOnly?LocalDriveText.ReviewInfo:LocalDriveText.CheckedInfo;
                Status(ReviewOnly?LocalDriveText.FreshnessUnknown:LocalDriveText.CheckedSaved,ReviewOnly);
                Apply.Content=LocalDriveText.ReadCopy;
            }
            else Apply.Content=SetupText.UseImage;
            Apply.IsEnabled=true;
            Viewport.ScrollToTop();
            Apply.Focus();
        }
        catch(OperationCanceledException)
        {
            Status((Detached==null?"":SetupText.Closed)+SetupText.ExportCanceled,true);
        }
        catch(Exception ex)
        {
            string detail=Display.Error(ex);
            Status(reviewed!=null && ex is InvalidDataException?SetupText.ReviewChanged:
                preserve?RevisionError(ex,detail):inputs is {ClosedLocal:true}?LocalDriveText.CopyError(ex):
                (Detached==null?"":SetupText.ExportFailed)+detail,true);
            if(StatusLine.Text!=detail)StatusLine.ToolTip=DriveCenter.Label(detail);
        }
        finally
        {
            if(Result==null && reviewed!=null)
            {
                ForgetRecovery();
                ShowSaveMode();
            }
            active=null;
            Meter.Visibility=Visibility.Collapsed;
            Meter.IsIndeterminate=false;
            Fields.IsEnabled=Back.IsEnabled=true;
            Back.Content=Result==null?SetupText.Cancel:SetupText.Close;
            Apply.IsEnabled=Result!=null || ValidCheck;
            if(Result==null)StatusLine.BringIntoView();
            if(closeAfterCancel && Result==null)Close();
        }
    }

    void BackClick(object sender,RoutedEventArgs e)
    {
        if(active==null){Close();return;}
        Back.IsEnabled=false;
        active.Cancel();
        Status(SetupText.Preserving);
    }

    void BeforeClose(object? sender,CancelEventArgs e)
    {
        if(active==null)return;
        e.Cancel=true;
        closeAfterCancel=true;
        BackClick(this,new());
    }

    void Shortcuts(object sender,KeyEventArgs e)
    {
        if(e.Key!=Key.Escape || Capacity.IsDropDownOpen)return;
        e.Handled=true;
        BackClick(this,new());
    }
}
