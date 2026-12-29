using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Apfs.Core;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

internal sealed record LocalDrivePlan(string Workspace,string? Label,string? Expected,bool Remember=false)
{
    internal bool Create=>Label!=null;
}

public partial class LocalDriveDialog:Window
{
    readonly bool resume;
    readonly Func<string,string?> known;
    readonly Func<string,LocalDriveSpace> preview;
    LocalDriveSpace? room;
    CancellationTokenSource? operation;
    internal ComputerCheckOperations CheckOps {get;init;}=ComputerCheckOperations.Local;
    bool initialized,closed,invalidCheck,fromComputer;
    internal ImageInputs? ViewSource {get;private set;}
    internal ImageInputs? HistorySource {get;private set;}
    internal ImageInputs? CopySource {get;private set;}
    long revision;
    string? selectedCheck,checkName;
    internal LocalDrivePlan? Plan {get;private set;}
    internal bool FixedImage {get;private set;}

    internal LocalDriveDialog(bool resume,Func<string,string?> known,string workspace="",Func<string,LocalDriveSpace>? preview=null,
        bool starter=false,bool selected=false)
    {
        this.resume=resume;
        this.known=known;
        this.preview=preview??LocalDrives.CheckSpace;
        InitializeComponent();
        var work=SystemParameters.WorkArea;
        MinWidth=Math.Min(MinWidth,Math.Max(400,work.Width-18));
        MinHeight=Math.Min(MinHeight,Math.Max(320,work.Height-18));
        Width=Math.Clamp(work.Width-52,MinWidth,Math.Max(MinWidth,Width));
        Height=Math.Clamp(work.Height-65,MinHeight,Math.Max(MinHeight,starter?804:resume?768:728));
        Title=Heading.Text=resume?LocalDriveText.Resume:SetupText.NewLocal;
        Intro.Text=LocalDriveText.Intro(resume);
        MeasureSection.Visibility=SpaceButton.Visibility=resume?Visibility.Collapsed:Visibility.Visible;
        NameField.Visibility=resume?Visibility.Collapsed:Visibility.Visible;
        CheckField.Visibility=resume?Visibility.Visible:Visibility.Collapsed;
        LabelInput.Text=SetupText.MyFilesLabel;
        LabelCaption.Text=SetupText.DriveName;
        Destination.Text=LocalDriveText.Destination(resume);
        Pick.Content=LocalDriveText.Pick(resume);
        PathHint.Text=LocalDriveText.PathHint(resume);
        Fixed.Content=LocalDriveText.Alternative(resume);
        Apply.Content=resume?LocalDriveText.Open:SetupText.CreateOpen;
        AutomationProperties.SetName(FullPath,Destination.Text);
        AutomationProperties.SetName(LabelInput,LabelCaption.Text);
        if(resume)FullPath.Text=workspace;
        if(resume && (starter || selected))
        {
            // Keep the choice bound to the original file picker selection.
            FullPath.IsReadOnly=true;
            Pick.Visibility=Visibility.Collapsed;
            if(starter)
            {
                Title=Heading.Text=LocalDriveText.StarterTitle;
                Intro.Text=LocalDriveText.StarterIntro;
                PathHint.Text=LocalDriveText.StarterHint;
                Fixed.Content=LocalDriveText.OnlyImage;
                AutomationProperties.SetAutomationId(Fixed,"StarterReadOnly");
                Fields.Children.Remove(Fixed);
                Fields.Children.Insert(Fields.Children.IndexOf(CheckField),Fixed);
            }
            else
            {
                Intro.Text=LocalDriveText.WorkspaceIntro;
                Fixed.Visibility=Visibility.Collapsed;
            }
        }
        Loaded+=(_,_)=>{if(ReadyForCheck)PickCheck.Focus();else if(FullPath.IsReadOnly)Confirm.Focus();else Pick.Focus();};
        Closed+=(_,_)=>{
            closed=true;
            operation?.Cancel();
            SystemParameters.StaticPropertyChanged-=SystemChanged;
        };
        initialized=true;
        ApplyContrast(SystemParameters.HighContrast);
        Refresh();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        SystemParameters.StaticPropertyChanged+=SystemChanged;
        ApplyContrast(SystemParameters.HighContrast);
    }

    void SystemChanged(object? sender,PropertyChangedEventArgs e)
    {
        if(!closed && e.PropertyName==nameof(SystemParameters.HighContrast))ApplyContrast(SystemParameters.HighContrast);
    }

    internal void ApplyContrast(bool high)
    {
        foreach(string key in new[]{"Ink","Muted","Amber","Accent","Rule","Paper"})
        {
            if(high)Resources[key]=key=="Paper"?SystemColors.WindowBrush:SystemColors.WindowTextBrush;
            else Resources.Remove(key);
        }
        Resources["Sheet"]=high?SystemColors.WindowBrush:Brushes.White;
        Resources["IconTile"]=high?SystemColors.WindowBrush:new SolidColorBrush(Color.FromRgb(227,237,255));
        foreach(var c in new Control[]{FullPath,LabelInput,Pick,SpaceButton,MeasureFiles,ResetBatch,UseComputer,PickCheck,ViewOnly,EarlierVersions,CopyImage,Fixed,Confirm,KeepHere,Apply,Back})
        {
            if(high)c.Style=new Style(c.GetType());
            else if(c==Apply || c==Fixed || c==SpaceButton || c==MeasureFiles || c==ResetBatch || c==CopyImage || c==EarlierVersions || c==ViewOnly)c.Style=(Style)FindResource(c==Apply?"Primary":"Flat");
            else c.ClearValue(StyleProperty);
        }
    }

    void Edited(object sender,RoutedEventArgs e)
    {
        if(!initialized || closed)return;
        revision++;
        room=null;
        invalidCheck=fromComputer=false;
        KeepHere.IsChecked=false;
        selectedCheck=checkName=null;
        Confirm.IsChecked=false;
        Refresh();
    }

    void Consent(object sender,RoutedEventArgs e)
    {
        if(initialized && !closed)Refresh();
    }

    void Say(string message="",bool warning=false)
    {
        Status.SetResourceReference(TextBlock.ForegroundProperty,warning?"Amber":"Muted");
        Status.Text=message;
        Status.Visibility=message.Length==0?Visibility.Collapsed:Visibility.Visible;
    }

    string? Companion()
    {
        if(FullPath.Text.Length==0)return null;
        try{return LocalDrives.StarterPath(FullPath.Text);}
        catch(Exception e) when(e is IOException or ArgumentException or InvalidDataException or NotSupportedException)
        {return null;}
    }

    string? NameWarning()
    {
        if(resume)return null;
        string label=LabelInput.Text;
        if(string.IsNullOrWhiteSpace(label) || label!=label.Trim() || WindowsNames.HasDisplayControl(label) ||
            label.AsSpan().ContainsAny('/','\\',':') || Encoding.UTF8.GetByteCount(label)>255)
            return SetupText.NameHint;
        return null;
    }

    bool ReadyForCheck=>resume && operation==null && !closed && Companion()!=null && known(FullPath.Text)==null;

    internal LocalDrivePlan? Selection()
    {
        if(!initialized || closed || invalidCheck || operation!=null || Confirm.IsChecked!=true ||
            Companion()==null || NameWarning()!=null)return null;
        string workspace=FullPath.Text;
        if(!resume)return room is {CanCreate:false} || EstimateProblem?null:
            new(workspace,LabelInput.Text,null,KeepHere.IsChecked==true);
        string? digest=known(workspace)??selectedCheck;
        if(digest is not {Length:64} || !digest.All(char.IsAsciiHexDigit) || digest.All(c=>c=='0'))return null;
        return new(workspace,null,digest,KeepHere.IsChecked==true);
    }

    internal ImageInputs? CopySelection()
    {
        if(!resume || closed || operation!=null || invalidCheck || Companion() is not {} starter)return null;
        string file=FullPath.Text;
        string? expected=known(file)??selectedCheck;
        if(expected!=null && (expected.Length!=64 || !expected.All(char.IsAsciiHexDigit) ||
            expected.All(c=>c=='0')))return null;
        return new(starter,file,expected,ClosedLocal:true);
    }

    void ViewClick(object sender,RoutedEventArgs e)
    {
        if(CopySelection() is not {} source)return;
        ViewSource=source;
        DialogResult=true;
    }

    void HistoryClick(object sender,RoutedEventArgs e)
    {
        if(CopySelection() is not {Expected:not null} source)return;
        HistorySource=source;
        DialogResult=true;
    }

    void CopyClick(object sender,RoutedEventArgs e)
    {
        if(CopySelection() is not {} source)return;
        CopySource=source;
        DialogResult=true;
    }

    void Refresh()
    {
        if(closed)return;
        string? starter=Companion();
        SpaceButton.IsEnabled=!resume && starter!=null && operation==null;
        ShowBatch();
        SpaceSummary.Text=room is {CanCreate:true}?LocalDriveText.Available(room):"";
        SpaceSummary.Visibility=SpaceSummary.Text.Length==0?Visibility.Collapsed:Visibility.Visible;
        SpaceSummary.SetResourceReference(TextBlock.ForegroundProperty,"Ink");
        Pair.Visibility=starter==null?Visibility.Collapsed:Visibility.Visible;
        ChangesName.Text=starter==null?"":DriveCenter.Label(Path.GetFileName(FullPath.Text));
        StarterName.Text=starter==null?"":DriveCenter.Label(Path.GetFileName(starter));
        UseComputer.IsEnabled=PickCheck.IsEnabled=ReadyForCheck;
        KeepHere.IsEnabled=starter!=null && !invalidCheck && (!resume || known(FullPath.Text)!=null || selectedCheck!=null);
        var copy=CopySelection();
        ViewOnly.IsEnabled=CopyImage.IsEnabled=copy!=null;
        EarlierVersions.IsEnabled=copy?.Expected!=null;
        CopyImage.Content=copy?.Expected!=null?LocalDriveText.CopyChecked:LocalDriveText.CopyReview;
        CheckHint.Text=resume && starter!=null && known(FullPath.Text)!=null?LocalDriveText.Known:
            fromComputer?LocalDriveText.FromComputer:checkName==null?LocalDriveText.CheckHint:LocalDriveText.CheckSelected(checkName);
        Apply.IsEnabled=Selection()!=null;
        if(operation==null)Say(room is {CanCreate:false}?LocalDriveText.Available(room):
            FullPath.Text.Length!=0 && starter==null?
            LocalDriveText.PathProblem:NameWarning()??(EstimateProblem?LocalDriveText.BatchWarning(batch,room):""),true);
    }

    async void PickClick(object sender,RoutedEventArgs e)
    {
        if(operation!=null || closed || FullPath.IsReadOnly)return;
        try
        {
            FileDialog dialog=resume?new OpenFileDialog{CheckFileExists=true,Multiselect=false}:
                new SaveFileDialog{AddExtension=true,DefaultExt=".apfswork",OverwritePrompt=false,CreatePrompt=false,
                    CreateTestFile=false,FileName=SetupText.MyFilesLabel+".apfswork"};
            dialog.Title=LocalDriveText.PickTitle(resume);
            dialog.DereferenceLinks=false;
            dialog.AddToRecent=false;
            dialog.Filter=resume?LocalDriveText.PairFilter:LocalDriveText.Filter;
            if(dialog.ShowDialog(this)==true && !closed)
            {
                FullPath.Text=resume?DriveCenter.MatchingWorkspace(dialog.FileName)??dialog.FileName:dialog.FileName;
                if(!resume)await CheckLocation();
            }
        }
        catch(Exception){Say(LocalDriveText.PathProblem,true);}
    }

    async void CheckClick(object sender,RoutedEventArgs e)
    {
        if(!ReadyForCheck)return;
        try
        {
            var picker=new OpenFileDialog{CheckFileExists=true,Multiselect=false,AddToRecent=false,
                DereferenceLinks=false,Title=LocalDriveText.CheckTitle,Filter=LocalDriveText.RecordFilter};
            if(picker.ShowDialog(this)==true)await LoadCheck(picker.FileName);
        }
        catch(Exception){Say(LocalDriveText.CheckProblem,true);}
    }

    async void ComputerClick(object sender,RoutedEventArgs e)=>await LoadCheck(null);

    internal async Task LoadCheck(string? path)
    {
        if(!ReadyForCheck)return;
        long started=++revision;
        string workspace=FullPath.Text;
        fromComputer=false;
        Confirm.IsChecked=KeepHere.IsChecked=false;
        selectedCheck=checkName=null;
        using var cancel=new CancellationTokenSource();
        operation=cancel;
        Fields.IsEnabled=false;
        Refresh();
        Say(LocalDriveText.Reading);
        bool failed=false,missing=false;
        try
        {
            var record=await Task.Run(()=>path==null?CheckOps.Read(workspace,cancel.Token):
                ImageWorkspaceReceipt.Load(path,cancel.Token),cancel.Token);
            if(record==null){failed=missing=true;return;}
            if(!closed && started==revision)
            {
                invalidCheck=false;
                selectedCheck=record.WorkspaceSha256;
                fromComputer=path==null;
                checkName=path==null?null:DriveCenter.Label(Path.GetFileName(path));
            }
        }
        catch(Exception){failed=true;}
        finally
        {
            operation=null;
            if(!closed)
            {
                Fields.IsEnabled=true;
                if(failed && started==revision)invalidCheck=true;
                Refresh();
                if(failed && started==revision)Say(path!=null?LocalDriveText.CheckProblem:
                    missing?LocalDriveText.MissingHere:LocalDriveText.ComputerProblem,true);
            }
        }
    }

    async void SpaceClick(object sender,RoutedEventArgs e)=>await CheckLocation();

    internal async Task<bool> CheckLocation()
    {
        if(closed || resume || operation!=null || Companion()==null)return false;
        string path=FullPath.Text;
        long started=revision;
        using var cancel=new CancellationTokenSource();
        operation=cancel;
        Fields.IsEnabled=Apply.IsEnabled=false;
        room=null;
        Refresh();
        Say(LocalDriveText.Checking);
        LocalDriveSpace? result=null;
        try{result=await Task.Run(()=>preview(path),cancel.Token);}
        catch(Exception){result=null;}
        finally
        {
            operation=null;
            if(!closed)
            {
                Fields.IsEnabled=true;
                if(started==revision)
                {
                    room=result;
                    if(room is not {CanCreate:true} || EstimateProblem)Confirm.IsChecked=false;
                }
                Refresh();
                if(started==revision && room==null)Say(LocalDriveText.Problem,true);
            }
        }
        return !closed && started==revision && room is {CanCreate:true};
    }

    // Always recheck on Create. A number previously shown alongside
    // the location cannot authorize opening or creating either file.
    internal async Task<LocalDrivePlan?> CheckSelection()
    {
        if(Selection() is not {} plan)return null;
        if(!plan.Create)return plan;
        return await CheckLocation() && Selection()==plan?plan:null;
    }

    async void ApplyClick(object sender,RoutedEventArgs e)
    {
        if(await CheckSelection() is not {} selection || closed)return;
        Plan=selection;
        DialogResult=true;
    }

    void FixedClick(object sender,RoutedEventArgs e)
    {
        if(closed || operation!=null)return;
        FixedImage=true;
        DialogResult=true;
    }
}
