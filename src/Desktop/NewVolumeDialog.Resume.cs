using System.IO;
using System.Windows;
using System.Windows.Controls;
using Apfs.Core;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

public partial class NewVolumeDialog
{
    // Previous and destination are separate steps. A pending read can
    // never accept the destination or launch the background host.
    internal NativeResumePlan? ResumePlan {get;private set;}
    Func<string,string?>? knownReceipt;
    NativeVolumeReceipt? importedReceipt;
    long previousRevision;
    Func<string,string,string?>? knownHistory;
    internal bool PreservingHistory {get;private set;}
    internal string? SelectedHistoryKey {get;private set;}
    bool Continuing=>ResumePlan!=null && KeepHistory.IsChecked==true;
    string? ChosenKey=>Continuing && ResumePlan!.NeedsHistoryKey?HistoryKey.Text.Trim():null;

    void HistoryEdited(object sender,RoutedEventArgs e)
    {
        if(!initialized || ResumePlan==null)return;
        Confirm.IsChecked=false;
        ValidateFields();
    }

    string? ConfigureHistory(NativeResumePlan prior)
    {
        if(simple)return SimpleCopy();
        bool possible=prior.CanReplayHistory || prior.NeedsHistoryKey;
        bool enabled=Continuing;
        KeepHistory.IsEnabled=possible;
        HistoryChoice.Visibility=Visibility.Visible;
        KeyPanel.Visibility=enabled && prior.NeedsHistoryKey?Visibility.Visible:Visibility.Collapsed;
        HistoryHint.Text=!possible?SetupText.SeparateRequired:enabled?
            SetupText.KeepHistory:
            SetupText.NewByDefault;
        KeyHint.Text=ChosenKey is {Length:>0} loaded && loaded==importedReceipt?.HistoryKey?
            SetupText.FromReceipt:
            ChosenKey is {Length:>0} key && key==knownHistory?.Invoke(prior.Image,prior.Sha256)?
            SetupText.FromWindow:
            enabled && prior.CanContinueWith(ChosenKey)?SetupText.KeyMatch:
            SetupText.PasteKey;
        OriginCaption.Text=enabled?SetupText.Original:SetupText.Base;
        RetainTitle.Text=enabled?SetupText.KeepWorkspace:SetupText.KeepAfter;
        ConsentText.Text=enabled?SetupText.ConsentHistory:
            SetupText.ConsentExperiment;
        System.Windows.Automation.AutomationProperties.SetName(Confirm,ConsentText.Text);
        System.Windows.Automation.AutomationProperties.SetName(BasePath,enabled?SetupText.SourcePath:SetupText.BasePath);
        Heading.Text=enabled?SetupText.ContinueVolume:SetupText.NextLocation;
        Apply.Content=enabled?SetupText.ContinueMount:SetupText.MountVersion;
        Intro.Text=enabled?SetupText.SourceReadOnly:
            SetupText.ReusedSettings;
        if(!enabled)return null;
        if(!possible)return SetupText.UnsupportedHistory;
        if(!prior.CanContinueWith(ChosenKey))
            return string.IsNullOrEmpty(ChosenKey)?SetupText.ProvideKey:SetupText.WrongKey;
        return null;
    }
    CancellationTokenSource? checkingSource;
    internal bool CheckingPrevious=>checkingSource!=null;
    bool SelectingPrevious=>knownReceipt!=null && ResumePlan==null;
    static bool DiskFile(string path)=>path.EndsWith(".img",StringComparison.OrdinalIgnoreCase);

    internal void ContinueFrom(string path,Func<string,string?> known,Func<string,string,string?>? history=null)
    {
        if(closed || checking || IsLoaded || knownReceipt!=null)throw new InvalidOperationException();
        knownReceipt=known??throw new ArgumentNullException(nameof(known));
        DiskMode.Visibility=SuggestSize.Visibility=GrowingDrive.Visibility=Visibility.Collapsed;
        batch=null;
        ShowEstimate("");
        DiskMode.IsChecked=false;
        Capacity.ItemsSource=sizes;
        knownHistory=history;
        Title=simple?SetupText.ResumeLocal:SetupText.ResumeImage;
        if(!simple)Height=Math.Min(Math.Max(MinHeight,SystemParameters.WorkArea.Height-55),745);
        Original.Text=path;
        PickVersion();
    }

    void PickVersion()
    {
        ResumePlan=null;
        KeepHistory.IsChecked=false;
        HistoryKey.Clear();
        HistoryChoice.Visibility=KeyPanel.Visibility=Visibility.Collapsed;
        SelectedHistoryKey=null;
        PreservingHistory=false;
        PreviousFields.Visibility=Visibility.Visible;
        PreviousFields.IsEnabled=true;
        Fields.Visibility=PreviousSummary.Visibility=Visibility.Collapsed;
        Heading.Text=SetupText.Continue;
        Intro.Text=SetupText.ResumeHint;
        Apply.Content=simple?SetupText.CheckFile:SetupText.CheckImage;
        if(simple)
        {
            Intro.Text=SetupText.VerifyFirst;
            RetainFiles.Visibility=Visibility.Collapsed;
            ExtraFiles.Content=SetupText.ShowPaths;
        }
        Confirm.IsChecked=false;
        FullPath.Text="";
        CheckPreviousFields();
        Viewport.ScrollToTop();
        if(IsLoaded)FocusPrevious();
    }

    void FocusPrevious()
    {
        if(simple)
        {
            if(Original.Text.Length==0)ChoosePrevious.Focus();
            else if(Apply.IsEnabled)Apply.Focus();
            else if(ChooseReceipt.IsEnabled)ChooseReceipt.Focus();
            else Original.Focus();
            return;
        }
        if(Original.Text.Length==0)Original.Focus();
        else if(OriginalHash.Text.Length==0)OriginalHash.Focus();
        else Apply.Focus();
    }

    void PreviousEdited(object sender,RoutedEventArgs e)
    {
        if(!initialized || knownReceipt==null)return;
        previousRevision++;
        importedReceipt=null;
        if(ResumePlan!=null)
        {
            // This includes stale automation clients. A hidden text change
            // must revoke any earlier selection and consent.
            PickVersion();
        }
        if(sender==Original)OriginalHash.Text=knownReceipt(Original.Text)??"";
        CheckPreviousFields();
    }

    void CheckPreviousFields()
    {
        selection=null;
        Confirm.IsEnabled=false;
        string path=Original.Text,digest=OriginalHash.Text.Trim();
        bool remembered=knownReceipt?.Invoke(path) is {} prior &&
            string.Equals(prior,digest,StringComparison.OrdinalIgnoreCase);
        HashHint.Text=importedReceipt is {} receipt?
            SetupText.LoadedCheckpoint(receipt.Xid):
            remembered?SetupText.StoredDigest:
            SetupText.DigestHint;
        string? error=null;
        if(path.Length>0)
        {
            try
            {
                if(DiskFile(path))NativeVolumes.CheckDiskPath(path);
                else NativeImages.ValidateTargetPath(path);
            }
            catch(Exception ex){error=Display.Error(ex);}
        }
        ChooseReceipt.IsEnabled=!checking && path.Length>0 && error==null;
        if(simple)
        {
            bool loaded=importedReceipt is {} saved && saved.Sha256==digest;
            HashHint.Text=loaded?SetupText.VerifyLoaded:
                remembered?SetupText.SavedHere:
                SetupText.ChooseLast;
            Apply.IsEnabled=ChooseReceipt.IsEnabled && digest.Length==64 && (remembered || loaded);
            if(!checking)Status(error);
            return;
        }
        if(digest.Length>0 && (digest.Length!=64 || !digest.All(char.IsAsciiHexDigit)))
            error??=SetupText.DigestLength;
        Apply.IsEnabled=!checking && path.Length>0 && digest.Length==64 && error==null;
        if(!checking)Status(error);
    }

    void PreviousClick(object sender,RoutedEventArgs e)
    {
        if(!SelectingPrevious || checking)return;
        try
        {
            var picker=new OpenFileDialog{Title=simple?SetupText.OpenPrevious:SetupText.OpenFinal,CheckFileExists=true,
                Filter=SetupText.FinishedFilter,Multiselect=false,AddToRecent=false,DereferenceLinks=false};
            if(picker.ShowDialog(this)==true)Original.Text=picker.FileName;
        }
        catch(Exception ex){Status(Display.Error(ex));}
    }

    async void LoadReceiptClick(object sender,RoutedEventArgs e)
    {
        if(!SelectingPrevious || checking || closed || !ChooseReceipt.IsEnabled)return;
        try
        {
            string image=Original.Text;
            long version=previousRevision;
            var picker=new OpenFileDialog
            {
                Title=simple?SetupText.PickEditReceipt:SetupText.PickTrusted,CheckFileExists=true,Multiselect=false,
                AddToRecent=false,DereferenceLinks=false,Filter=SetupText.ReceiptFilter
            };
            if(picker.ShowDialog(this)!=true || closed)return;
            if(version!=previousRevision || image!=Original.Text)throw new IOException(SetupText.ReloadReceipt);
            await LoadVolumeReceipt(picker.FileName);
        }
        catch(Exception ex){Status(Display.Error(ex));}
    }

    internal async Task LoadVolumeReceipt(string path)
    {
        if(!SelectingPrevious || checking || closed || !ChooseReceipt.IsEnabled)return;
        string image=Original.Text;
        long revision=previousRevision;
        using var stop=new CancellationTokenSource();
        checkingSource=stop;
        checking=true;
        PreviousFields.IsEnabled=Apply.IsEnabled=false;
        Status(simple?SetupText.ReadingEdit:SetupText.ReadingReceipt);
        string? error=null;
        try
        {
            var receipt=await Task.Run(()=>NativeVolumeReceipt.Load(path,stop.Token),stop.Token);
            if(closed || stop.IsCancellationRequested)return;
            if(!SelectingPrevious || image!=Original.Text || previousRevision!=revision)
                throw new IOException(SetupText.SelectionChanged);
            if((receipt.Disk!=null)!=DiskFile(image))
                throw new IOException(SetupText.WrongType);
            if(knownReceipt?.Invoke(image) is {} known && !known.Equals(receipt.Sha256,StringComparison.OrdinalIgnoreCase) ||
                knownHistory?.Invoke(image,receipt.Sha256) is {} key && key!=receipt.HistoryKey)
                throw new IOException(SetupText.ReceiptMismatch);
            OriginalHash.Text=receipt.Sha256;
            if(image!=Original.Text || OriginalHash.Text!=receipt.Sha256)
                throw new IOException(SetupText.ImageChanged);
            importedReceipt=receipt;
        }
        catch(Exception ex)
        {
            // A refused selection cannot leave an earlier imported digest
            // armed. Do not overwrite a new selection made during the read.
            if(!closed && previousRevision==revision && image==Original.Text)
            {
                importedReceipt=null;
                OriginalHash.Clear();
            }
            error=Display.Error(ex);
        }
        finally
        {
            checkingSource=null;
            checking=false;
            if(!closed)
            {
                PreviousFields.IsEnabled=true;
                CheckPreviousFields();
                if(error!=null)Status(error);
            }
        }
    }

    void ReselectClick(object sender,RoutedEventArgs e)
    {
        if(checking || closed || ResumePlan==null)return;
        PickVersion();
    }

    async Task InspectSelected()
    {
        if(closed || !SelectingPrevious || checking || !Apply.IsEnabled)return;
        string path=Original.Text,sha=OriginalHash.Text.Trim();
        if(simple && importedReceipt?.Sha256!=sha &&
            !string.Equals(knownReceipt?.Invoke(path),sha,StringComparison.OrdinalIgnoreCase))
        {
            Apply.IsEnabled=false;
            Status(SetupText.ReselectReceipt);
            return;
        }
        long revision=previousRevision;
        var receipt=importedReceipt;
        using var stop=new CancellationTokenSource();
        checkingSource=stop;
        checking=true;
        PreviousFields.IsEnabled=Apply.IsEnabled=false;
        Status(SetupText.ReadingImage);
        string? error=null;
        try
        {
            var plan=await Task.Run(()=>DiskFile(path)?NativeVolumes.InspectPreviousDisk(path,sha,stop.Token):
                NativeVolumes.InspectPrevious(path,sha,stop.Token),stop.Token);
            if(closed || stop.IsCancellationRequested)return;
            if(!SelectingPrevious || revision!=previousRevision || !ReferenceEquals(receipt,importedReceipt) ||
                Original.Text!=path || OriginalHash.Text.Trim()!=sha ||
                plan.Image!=path || !sha.Equals(plan.Sha256,StringComparison.OrdinalIgnoreCase))
                throw new IOException(SetupText.FinalChanged);
            if(receipt!=null && !receipt.Matches(plan))
                throw new IOException(SetupText.IdentityMismatch);
            var size=Capacity.Items.Cast<SizeChoice>().Single(s=>s.MiB==plan.MiB);
            ResumePlan=plan;
            KeepHistory.IsChecked=false;
            HistoryKey.Text=!simple && plan.NeedsHistoryKey?receipt?.HistoryKey??knownHistory?.Invoke(plan.Image,plan.Sha256)??"":"";
            LabelInput.Text=plan.Label;
            LabelInput.IsReadOnly=true;
            Capacity.SelectedItem=size;
            Capacity.IsEnabled=false;
            PreviousFacts.Text=(simple?SetupText.Verified:SetupText.VerifiedCheckpoint(plan.Xid))+SetupText.FileCount(plan.Files)+
                SetupText.FolderCount(plan.Folders,Display.Size(plan.DataBytes));
            PreviousLocation.Text=plan.Image;
            PreviousLocation.ToolTip=plan.Image;
            PreviousFields.Visibility=Visibility.Collapsed;
            Fields.Visibility=PreviousSummary.Visibility=Visibility.Visible;
            DestinationLabel.Text=SetupText.NewVersionPath;
            DestinationHint.Text=plan.Disk!=null?SetupText.NewDiskName:
                SetupText.NewImageName;
            Heading.Text=SetupText.NextLocation;
            Intro.Text=SetupText.ReusedSettings;
            Apply.Content=SetupText.MountVersion;
            Confirm.IsChecked=false;
            Viewport.ScrollToTop();
        }
        catch(Exception ex)
        {
            if(!closed)
            {
                error=Display.Error(ex);
                PickVersion();
            }
        }
        finally
        {
            checkingSource=null;
            checking=false;
            if(!closed)
            {
                PreviousFields.IsEnabled=true;
                ValidateFields();
                if(error!=null)Status(error);
                if(ResumePlan!=null){if(simple)ChoosePath.Focus();else FullPath.Focus();}
            }
        }
    }
}
