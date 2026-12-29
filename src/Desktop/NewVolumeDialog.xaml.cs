using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

public partial class NewVolumeDialog:Window
{
    sealed record SizeChoice(int MiB,long Bytes,bool Simple)
    {
        public override string ToString()=>Simple?Space(Bytes):MiB>=1024 && MiB%1024==0?$"{MiB/1024} GiB":$"{MiB} MiB";
    }
    sealed record Selection(string Target,string Label,char Drive,int MiB,bool Continue,string? HistoryKey,bool Disk);

    static readonly UTF8Encoding Strict=new(false,true);
    readonly Action<string,int> preflight;
    readonly List<SizeChoice> sizes=[];
    Selection? selection;
    internal bool CreateDisk {get;private set;}
    bool initialized,checking,closed;
    internal string Destination {get;private set;}="";
    internal string VolumeLabel {get;private set;}="";
    internal int SizeMiB {get;private set;}
    internal char Letter {get;private set;}

    // capacity returns usable bytes for a size in MiB. The only filesystem
    // checks (including the injected flat image preflight) must never create or mount.
    readonly HashSet<char> excluded;
    internal NewVolumeDialog(char? preferred,Func<int,long> capacity,Action<string,int> preflight,
        IReadOnlySet<char>? unverified=null,bool simple=false)
    {
        excluded=unverified==null?[]:new(unverified);
        ArgumentNullException.ThrowIfNull(capacity);
        this.preflight=preflight??throw new ArgumentNullException(nameof(preflight));
        this.simple=simple;
        InitializeComponent();
        if(simple)SimpleLabels();
        else DiskMode.Visibility=Visibility.Visible;
        var work=SystemParameters.WorkArea;
        MinWidth=Math.Min(MinWidth,Math.Max(430,work.Width-18));
        MinHeight=Math.Min(MinHeight,Math.Max(340,work.Height-18));
        Width=Math.Clamp(work.Width-52,MinWidth,Math.Max(MinWidth,Width));
        Height=Math.Clamp(work.Height-65,MinHeight,Math.Max(MinHeight,Height));
        foreach(int mib in NativeVolumes.SizesMiB)
        {
            long bytes=capacity(mib);
            if(bytes<=0 || bytes%4096!=0 || bytes>((long)mib<<20))
                throw new InvalidDataException(SetupText.SpaceUnknown);
            sizes.Add(new SizeChoice(mib,bytes,simple));
        }
        // A new drive needs room for the first filename. On resume the
        // source supplies its full capacity and actual remaining space.
        Capacity.ItemsSource=simple?sizes.Select(s=>s with{Bytes=NativeVolumes.MaxFileBytes(s.MiB)}).ToArray():sizes;
        if(simple)Capacity.SelectedItem=Capacity.Items.Cast<SizeChoice>().Single(c=>c.MiB==512);
        else Capacity.SelectedIndex=1;
        RefreshLetters(preferred,initial:true);
        Colors();
        Loaded+=(_,_)=>{if(SelectingPrevious)FocusPrevious();else if(simple)ChoosePath.Focus();else FullPath.Focus();};
        Closed+=(_,_)=>checkingSource?.Cancel();
        Closed+=(_,_)=>{closed=true;SystemParameters.StaticPropertyChanged-=SystemChanged;};
        initialized=true;
        ValidateFields();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        SystemParameters.StaticPropertyChanged+=SystemChanged;
        Colors();
    }

    void SystemChanged(object? sender,PropertyChangedEventArgs e)
    {
        if(e.PropertyName==nameof(SystemParameters.HighContrast) && !closed)Colors();
    }

    void Colors()=>ApplyContrast(SystemParameters.HighContrast);

    internal void ApplyContrast(bool high)
    {
        // The application templates contain fixed colours. In high contrast
        // let the system draw input, focus, disabled and selection states.
        foreach(string key in new[]{"Ink","Muted","Amber","Accent","Rule","Paper"})
        {
            if(high)Resources[key]=key=="Paper"?SystemColors.WindowBrush:SystemColors.WindowTextBrush;
            else Resources.Remove(key);
        }
        Resources["Sheet"]=high?SystemColors.WindowBrush:Brushes.White;
        Resources["IconTile"]=high?SystemColors.WindowBrush:new SolidColorBrush(Color.FromRgb(227,237,255));
        foreach(var control in new Control[]{FullPath,ChoosePath,LabelInput,Letters,Capacity,BasePath,WorkspacePath,Back,Apply,
            ChoosePrevious,ChooseReceipt,Original,OriginalHash,PreviousLocation,Reselect,KeepHistory,HistoryKey,DiskMode})
        {
            if(high)control.Style=new Style(control.GetType());
            else if(control==Apply)control.Style=(Style)FindResource("Primary");
            else control.ClearValue(StyleProperty);
        }
        ExtraFiles.Style=SuggestSize.Style=GrowingDrive.Style=high?new Style(typeof(Button)):(Style)FindResource("Flat");
        foreach(var combo in new[]{Letters,Capacity})
            combo.ItemContainerStyle=high?new Style(typeof(ComboBoxItem)):null;
    }

    char? ChosenLetter=>Letters.SelectedItem is string {Length:2} text?text[0]:null;
    void LettersOpened(object? sender,EventArgs e)=>RefreshLetters(ChosenLetter,initial:false);
    void RefreshLetters(char? preferred,bool initial)
    {
        var choices=DriveLetters.Choices().Where(c=>!excluded.Contains(c)).Select(c=>c+":").ToArray();
        if(Letters.ItemsSource is string[] old && choices.SequenceEqual(old))return;
        Letters.ItemsSource=choices;
        Letters.SelectedIndex=preferred is char c?Array.IndexOf(choices,char.ToUpperInvariant(c)+":"):
            initial && choices.Length>0?0:-1;
    }

    void Edited(object sender,RoutedEventArgs e)
    {
        if(!initialized)return;
        if(sender==Capacity){batch=null;ShowEstimate("");}
        Confirm.IsChecked=false;
        ValidateFields();
    }

    void Consent(object sender,RoutedEventArgs e)
    {
        if(initialized && !SelectingPrevious)Apply.IsEnabled=!checking && selection!=null && Confirm.IsChecked==true;
    }

    bool SavingDisk=>ResumePlan?.Disk!=null || !simple && knownReceipt==null && DiskMode.IsChecked==true;
    void DiskModeChanged(object sender,RoutedEventArgs e)
    {
        if(!initialized || simple || knownReceipt!=null)return;
        var size=Capacity.SelectedItem as SizeChoice;
        Capacity.ItemsSource=SavingDisk?sizes.Where(s=>NativeVolumes.DiskSizesMiB.Contains(s.MiB)).ToList():sizes;
        Capacity.SelectedItem=size!=null && Capacity.Items.Contains(size)?size:null;
        SpaceCaption.Text=SavingDisk?SetupText.PartitionCapacity:SetupText.ImageCapacity;
        AutomationProperties.SetName(Capacity,SpaceCaption.Text);
        DestinationHint.Text=SavingDisk?
            SetupText.DiskDestination:
            SetupText.ImageDestination;
        Edited(sender,e);
    }
    long RequiredSpace(int mib)=>SavingDisk && NativeVolumes.DiskSizesMiB.Contains(mib)?
        NativeVolumes.MinimumDiskFreeBytes(mib):NativeVolumes.MinimumFreeBytes(mib,Continuing);
    void CheckPath(string path)
    {
        if(Continuing){NativeVolumes.CheckContinuationPaths(path);return;}
        // Syntax only. The longer derived name also bounds the .apfswork
        // component and path. Do not resolve, normalize or probe typed paths.
        if(SavingDisk)NativeVolumes.CheckDiskPath(path);
        else NativeImages.ValidateTargetPath(path);
        try{NativeImages.ValidateTargetPath(path+".base.apfs");}
        catch(IOException ex)
        {
            throw new IOException(SetupText.BaseSuffix,ex);
        }
    }

    static bool ValidLabel(string label)
    {
        if(string.IsNullOrWhiteSpace(label) || label.Length>255 || label!=label.Trim() ||
            WindowsNames.HasDisplayControl(label) || label.AsSpan().ContainsAny('/','\\',':'))return false;
        try{return Strict.GetByteCount(label)<=255;}
        catch(EncoderFallbackException){return false;}
    }

    string? SparseHint(int mib)
    {
        if(SavingDisk && mib>=192)
            return (mib>=4096?SetupText.BaseAndFinal:SetupText.FinalOnly)+SetupText.Sparse;
        if(mib is 16384 or 65536)
            return (Continuing?SetupText.FinalOnly:SetupText.BaseAndFinal)+SetupText.Sparse;
        return mib==4096 && !Continuing?SetupText.SparseBase:null;
    }

    void ShowSpace(SizeChoice? size)
    {
        if(simple || size==null)
        {
            SizeHint.Text=simple?SpaceSummary(size):SetupText.SelectSize;
            SpaceDetails.Visibility=Visibility.Collapsed;
            SpaceDetails.IsExpanded=false;
            SpaceCalculation.Text="";
        }
        else
        {
            // File and folder names consume one page each. The empty drive
            // must fit the first filename as well as the advertised payload.
            long needed=RequiredSpace(size.MiB);
            string minimum=DriveSpace.Binary(needed,required:true);
            string? sparse=SparseHint(size.MiB);
            bool experimental=size.MiB==65536 || SavingDisk && size.MiB>=4096;
            SizeHint.Text=(ResumePlan is {} plan?
                SetupText.RemainingSpace(DriveSpace.Binary(plan.RemainingBytes),minimum):
                SetupText.FileLimit(DriveSpace.Binary(size.Bytes-4096),minimum))+
                (sparse!=null?"\n"+SetupText.FolderHint.TrimStart():"")+(experimental?SetupText.LargeImageHint:"");
            SpaceCalculation.Text=(ResumePlan is {} source?
                SetupText.SpaceAfter(Continuing?SetupText.Continuation:SetupText.Import,
                    DriveSpace.Binary(source.RemainingBytes),source.RemainingBytes/4096):
                SetupText.Usable(DriveSpace.Binary(size.Bytes),size.Bytes/4096))+
                SetupText.EntryCost+SetupText.Required(Math.Ceiling(needed/(1024d*1024)))+
                (sparse??SetupText.Growth);
            SpaceDetails.Visibility=Visibility.Visible;
        }
        AutomationProperties.SetHelpText(Capacity,SizeHint.Text);
    }

    void ValidateFields()
    {
        if(SelectingPrevious){CheckPreviousFields();return;}
        selection=null;
        string path=FullPath.Text,label=LabelInput.Text;
        var size=Capacity.SelectedItem as SizeChoice;
        ShowSpace(size);
        string? error=null;
        if(path.Length!=0)
        {
            try{CheckPath(path);}
            catch(Exception ex){error=Display.Error(ex);}
        }
        if(SavingDisk && (size==null || !NativeVolumes.DiskSizesMiB.Contains(size.MiB)))
            error??=SetupText.ChoosePartition;
        if(ResumePlan is {} prior)
        {
            string? historyError=ConfigureHistory(prior);
            error??=historyError;
            if(prior.MiB!=size?.MiB || prior.Label!=label)
                error??=SetupText.CapacityChanged;
            if(prior.Image.Equals(path,StringComparison.OrdinalIgnoreCase) ||
                prior.Image.Equals(NativeVolumes.BasePath(path),StringComparison.OrdinalIgnoreCase))
                error??=SetupText.OriginalPath;
        }
        string stem=error==null && path.Length!=0?path:SetupText.DestinationPath;
        BasePath.Text=Continuing?ResumePlan!.Image:stem+".base.apfs";
        WorkspacePath.Text=stem+".apfswork";
        if(!ValidLabel(label))
            error??=simple?SetupText.ShortName:SetupText.VolumeNameRule;
        if(ChosenLetter==null)error??=Letters.Items.Count==0?SetupText.NoLetter:
            SetupText.SelectLetter;
        if(error==null && path.Length!=0 && size!=null && ChosenLetter is char drive)
            selection=new(path,label,drive,size.MiB,Continuing,ChosenKey,SavingDisk);
        Confirm.IsEnabled=selection!=null;
        Apply.IsEnabled=!checking && selection!=null && Confirm.IsChecked==true;
        Status(error);
    }

    void Status(string? error)
    {
        StatusLine.SetResourceReference(TextBlock.ForegroundProperty,checking?"Muted":"Amber");
        StatusLine.Text=DriveCenter.Label(error??"");
        StatusLine.Visibility=string.IsNullOrEmpty(error)?Visibility.Collapsed:Visibility.Visible;
        Notice.ScrollToTop();
    }

    void ChooseClick(object sender,RoutedEventArgs e)
    {
        if(checking)return;
        try
        {
            var picker=new SaveFileDialog
            {
                AddToRecent=false,DereferenceLinks=false,CreateTestFile=false,CreatePrompt=false,
                OverwritePrompt=false,AddExtension=true,DefaultExt=SavingDisk?".img":".apfs",
                Filter=SavingDisk?SetupText.DiskFilter:SetupText.ImageFilter,
                FileName=SavingDisk?(ResumePlan!=null?SetupText.RevisionDisk:SetupText.LocalDisk):ResumePlan!=null?SetupText.RevisionImage:simple?SetupText.MyFiles:SetupText.WritableImage,
                Title=simple?SetupText.SaveDrive:SetupText.SaveFinal
            };
            if(picker.ShowDialog(this)==true)SetDestination(picker.FileName);
        }
        catch(Exception ex)
        {
            FullPath.Text="";
            Status(Display.Error(ex));
        }
    }

    internal void SetDestination(string path)
    {
        if(checking || closed)throw new InvalidOperationException();
        FullPath.Text=path;
        CheckPath(path);
    }

    async void ApplyClick(object sender,RoutedEventArgs e)
    {
        if(SelectingPrevious){await InspectSelected();return;}
        if(checking || !Apply.IsEnabled || Confirm.IsChecked!=true || selection is not {} choice)return;
        var prior=ResumePlan;
        checking=true;
        Fields.IsEnabled=Apply.IsEnabled=false;
        Status(simple?SetupText.CheckingPath:choice.Continue?SetupText.CheckingPair:SetupText.CheckingThree);
        try
        {
            static void RequireFree(char drive)
            {
                if(!DriveLetters.Free(drive))throw new IOException(SetupText.LetterBusy(drive));
            }
            RequireFree(choice.Drive);
            await Task.Run(()=>
            {
                if(choice.Continue)NativeVolumes.PreviewContinuation(prior!,choice.Target,choice.HistoryKey);
                else if(prior!=null)NativeVolumes.PreviewResume(prior,choice.Target);
                else if(choice.Disk)NativeVolumes.PreviewDisk(choice.Target,choice.MiB);
                else preflight(choice.Target,choice.MiB);
            });
            if(closed)return;
            RequireFree(choice.Drive);
            if(prior!=ResumePlan || choice!=selection || Confirm.IsChecked!=true)throw new IOException(SetupText.Changed);
            PreservingHistory=choice.Continue;
            SelectedHistoryKey=choice.HistoryKey;
            CreateDisk=choice.Disk && prior==null;
            Destination=choice.Target;
            VolumeLabel=choice.Label;
            SizeMiB=choice.MiB;
            Letter=choice.Drive;
            DialogResult=true;
        }
        catch(Exception ex)
        {
            if(closed)return;
            checking=false;
            Fields.IsEnabled=true;
            Confirm.IsChecked=false;
            RefreshLetters(choice.Drive,initial:false);
            if(SelectingPrevious)CheckPreviousFields();
            Status(Display.Error(ex));
        }
    }

    void BackClick(object sender,RoutedEventArgs e)=>Close();
    void Shortcuts(object sender,KeyEventArgs e)
    {
        if(Capacity.IsDropDownOpen || Letters.IsDropDownOpen)return;
        if(e.Key==Key.Escape){e.Handled=true;Close();}
        else if(e.Key==Key.L && Keyboard.Modifiers==ModifierKeys.Control && !checking)
        {
            e.Handled=true;
            var field=SelectingPrevious?Original:FullPath;
            field.Focus();
            field.SelectAll();
        }
    }
}
