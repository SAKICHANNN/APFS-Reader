using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Apfs.Core;
using Apfs.Reader;
using Microsoft.Win32;
using static Apfs.Desktop.DriveCenter;

namespace Apfs.Desktop;

public partial class HistoryDialog:Window
{
    sealed record Row(string Name,string Extension,string Parent,string Path,string Size)
    {
        public Visibility ParentVisible=>Parent.Length>1?Visibility.Visible:Visibility.Collapsed;
    }
    readonly ImageInputs inputs;
    readonly DriveRequest source;
    readonly Func<bool> matches;
    string? digest;
    bool launched,closeAfterCancel,closed;
    CancellationTokenSource? running;
    internal WorkspaceVersion? Selection {get;private set;}
    internal string? Result {get;private set;}
    internal long? LocalStep {get;private set;}
    internal bool Working=>running!=null;

    internal HistoryDialog(DriveRequest source,ImageInputs inputs,Func<bool> matches)
    {
        this.source=source;
        this.inputs=inputs;
        this.matches=matches;
        if(source.Demo || source.Device!=null || source.Snapshot!=null || source.NativeTarget!=null ||
            source.Images is not [var image] || inputs.Live!=null ||
            !inputs.Image.Equals(image,StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(HistoryText.Failed);
        if(inputs.ClosedLocal!=source.LocalDrive || inputs.ClosedLocal && (inputs.Expected==null ||
            source.Workspace!=inputs.Workspace || source.Letter!=null ||
            LocalDrives.StarterPath(inputs.Workspace)!=image))
            throw new ArgumentException(HistoryText.Failed);
        digest=inputs.Expected;
        InitializeComponent();
        if(inputs.ClosedLocal)
        {
            Save.Content=HistoryText.OpenReadOnly;
            System.Windows.Automation.AutomationProperties.SetAutomationId(Save,"OpenEarlierReadOnly");
        }
        var work=SystemParameters.WorkArea;
        Width=Math.Clamp(work.Width-40,MinWidth,Width);
        Height=Math.Clamp(work.Height-60,MinHeight,Height);
        FileName.Text=Label(Path.GetFileName(inputs.Workspace));
        FileName.ToolTip=Label(inputs.Workspace);
        Contrast(SystemParameters.HighContrast);
        SystemParameters.StaticPropertyChanged+=ColorsChanged;
        Closed+=(_,_)=>{closed=true;SystemParameters.StaticPropertyChanged-=ColorsChanged;};
    }

    void ColorsChanged(object? sender,PropertyChangedEventArgs e)
    {
        if(e.PropertyName==nameof(SystemParameters.HighContrast))Contrast(SystemParameters.HighContrast);
    }

    internal void Contrast(bool high)
    {
        var ink=SystemColors.WindowTextBrush;
        Resources["Surface"]=high?SystemColors.WindowBrush:System.Windows.Media.Brushes.White;
        Resources["Sheet"]=high?SystemColors.WindowBrush:FindResource("Paper");
        Resources["Strong"]=high?ink:FindResource("Ink");
        Resources["Faint"]=high?ink:FindResource("Muted");
        Resources["Link"]=high?SystemColors.HotTrackBrush:FindResource("Accent");
        Resources["Warning"]=high?ink:FindResource("Amber");
        Resources["Line"]=high?ink:FindResource("Rule");
        var button=new Style(typeof(Button));
        button.Setters.Add(new Setter(Control.MinHeightProperty,37d));
        Resources["PlainAction"]=high?button:FindResource(typeof(Button));
        Resources["MainAction"]=high?button:FindResource("Primary");
        foreach(var box in new[]{Number,Details,SavedPath})box.Style=high?new Style(typeof(TextBox)):(Style)FindResource(typeof(TextBox));
    }

    async void Opened(object sender,EventArgs e)
    {
        if(!launched)await Preview();
    }

    void ShowVersion(WorkspaceVersion version)
    {
        bool saved=Result!=null;
        Selection=version;
        Boundary.Text=saved?HistoryText.Saved:HistoryText.EarlierTitle(version.CurrentGeneration-version.Generation);
        Location.Text=HistoryText.Range(version.Generation,version.CurrentGeneration);
        Cost.Text=inputs.ClosedLocal?HistoryText.InExplorer:HistoryText.Saving(Display.Size(version.TargetBytes));
        var changes=version.Changes!;
        Highlights.Text=HistoryText.Examples(changes.Count);
        var paths=new List<string>
        {
            HistoryText.Image+"    "+Label(inputs.Image),
            HistoryText.Workspace+"    "+Label(inputs.Workspace)
        };
        if(Result is {} path)paths.Add(HistoryText.Copy+"    "+Label(path));
        var rows=new List<Row>();
        foreach(var example in new[]{changes.First,changes.Second,changes.Third})
        {
            if(example==null)continue;
            string full=Label(example.Path);
            string size=example.Bytes is long n?Display.Size(n):HistoryText.Folder;
            string name=Path.GetFileName(full),extension=Path.GetExtension(name);
            if(!example.Bytes.HasValue || extension.Length>12 || extension.Length==name.Length)extension="";
            rows.Add(new(name[..^extension.Length],extension,Path.GetDirectoryName(full)??"",full,size));
            paths.Add(full+"    "+size);
        }
        Rows.ItemsSource=rows;
        paths.Add(HistoryText.Workspace+" SHA-256    "+version.SourceSha256);
        paths.Add((saved?HistoryText.Copy:HistoryText.ViewName)+" SHA-256    "+version.TargetSha256);
        Details.Text=string.Join(Environment.NewLine,paths);
        Details.ScrollToHome();
        Review.Visibility=More.Visibility=Visibility.Visible;
        Jump.IsExpanded=false;
        RangeHint.Text=HistoryText.Choose(version.CurrentGeneration-1);
        Number.Text=version.Generation.ToString(CultureInfo.InvariantCulture);
        Earlier.IsEnabled=version.Generation>1;
        Later.IsEnabled=version.Generation<version.CurrentGeneration-1;
        Paging.Visibility=Jump.Visibility=version.CurrentGeneration>2 && !saved?Visibility.Visible:Visibility.Collapsed;
        SavedPath.Visibility=saved?Visibility.Visible:Visibility.Collapsed;
        SavedPath.Text=Result==null?"":Label(Result);
        Advice.Text=inputs.ClosedLocal?HistoryText.CheckFiles:saved?HistoryText.UseCopy:HistoryText.AboutSteps;
        Notice.Text=inputs.ClosedLocal?HistoryText.LocalCopy:HistoryText.Keep;
        Notice.Visibility=saved?Visibility.Collapsed:Visibility.Visible;
        if(saved)Save.Visibility=Visibility.Collapsed;
    }

    void Availability()
    {
        bool idle=running==null && !closed && Result==null;
        bool ready=idle && Selection!=null;
        bool valid=TryStep(out long n);
        Visit.IsEnabled=ready && valid && n!=Selection!.Generation;
        Save.IsEnabled=ready && (!Jump.IsExpanded || valid && n==Selection!.Generation);
    }

    bool TryStep(out long n)=>long.TryParse(Number.Text,NumberStyles.None,CultureInfo.InvariantCulture,out n) &&
        n>0 && n<Selection?.CurrentGeneration;

    void NumberChanged(object sender,TextChangedEventArgs e)
    {
        if(IsInitialized)Availability();
    }
    void JumpOpened(object sender,RoutedEventArgs e)
    {
        Availability();
        if(IsVisible){Number.Focus();Number.SelectAll();}
    }
    void JumpClosed(object sender,RoutedEventArgs e)
    {
        if(Selection!=null)Number.Text=Selection.Generation.ToString(CultureInfo.InvariantCulture);
        Availability();
    }

    async void Move(object sender,RoutedEventArgs e)
    {
        if(Selection==null || running!=null || Result!=null)return;
        long step=Selection.Generation+(sender==Earlier?-1:1);
        if(step>=1 && step<Selection.CurrentGeneration)await Preview(step);
    }
    async void NumberKey(object sender,KeyEventArgs e)
    {
        if(e.Key!=Key.Enter)return;
        e.Handled=true;
        if(Visit.IsEnabled && TryStep(out long value))await Preview(value);
    }
    async void Go(object sender,RoutedEventArgs e)
    {
        if(Visit.IsEnabled && TryStep(out long value))await Preview(value);
    }

    async void RetryClick(object sender,RoutedEventArgs e)=>await Preview();

    async void PickName(object sender,RoutedEventArgs e)
    {
        if(!Save.IsEnabled || closed || running!=null || Selection is not {} version || Result!=null)return;
        if(inputs.ClosedLocal)
        {
            if(!matches() || !version.SourceSha256.Equals(inputs.Expected,StringComparison.OrdinalIgnoreCase))
            {
                Failure(HistoryText.Changed,retry:false);
                return;
            }
            LocalStep=version.Generation;
            Close();
            return;
        }
        try
        {
            var picker=new SaveFileDialog
            {
                Title=HistoryText.SaveTitle,FileName=HistoryText.Name(version.Generation),CreateTestFile=false,
                CreatePrompt=false,OverwritePrompt=false,AddExtension=true,DefaultExt=".apfswork",
                Filter=DriveText.WorkspaceFilter,AddToRecent=false,DereferenceLinks=false
            };
            if(picker.ShowDialog(this)==true && version==Selection)await SaveTo(picker.FileName);
        }
        catch(Exception error){Failure(HistoryText.NotSaved,error);}
    }

    internal Task Preview(long? generation=null)=>Run(generation,null);
    internal Task SaveTo(string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        if(inputs.ClosedLocal || !Save.IsEnabled || Selection==null)return Task.CompletedTask;
        return Run(Selection.Generation,destination);
    }

    void Failure(string message,Exception? error=null,bool retry=true)
    {
        Selection=null;
        Review.Visibility=Visibility.Collapsed;
        More.Visibility=error==null?Visibility.Collapsed:Visibility.Visible;
        Details.Text=error==null?"":Label(error.Message);
        More.Header=HistoryText.Reason;
        Notice.Text=message;
        Notice.Visibility=Visibility.Visible;
        Cost.Text="";
        Retry.Visibility=retry?Visibility.Visible:Visibility.Collapsed;
        Availability();
        Viewport.ScrollToTop();
    }

    async Task Run(long? generation,string? destination)
    {
        if(running!=null || closed || Result!=null)return;
        bool writing=destination!=null;
        launched=true;
        var reviewed=Selection;
        if(!matches() || writing && (reviewed==null || reviewed.SourceSha256!=digest))
        {
            Failure(HistoryText.Changed,retry:false);
            return;
        }
        using var owner=new CancellationTokenSource();
        running=owner;
        Selection=null;
        Save.IsEnabled=false;
        Review.Visibility=More.Visibility=Retry.Visibility=Visibility.Collapsed;
        Details.Clear();
        More.Header=HistoryText.Details;
        More.IsExpanded=false;
        Busy.Visibility=Notice.Visibility=Visibility.Visible;
        string message=writing?HistoryText.Starting:HistoryText.Verify;
        Notice.Text=message;
        Back.Content=HistoryText.Cancel;
        Viewport.ScrollToTop();
        Cost.Text="";
        var progress=new Progress<ScanProgress>(p=>
        {
            if(running!=owner || owner.IsCancellationRequested)return;
            Notice.Text=p.Total is >0 && p.Count>=0 && p.Count<=p.Total?
                $"{message}   {(double)p.Count/p.Total.Value:P0}":message;
        });
        try
        {
            var result=await Task.Run(()=>inputs.ClosedLocal?
                WorkspaceHistory.PreviewLocal(inputs.Workspace,inputs.Expected!,generation,owner.Token,progress):
                destination==null?
                WorkspaceHistory.Preview(source,inputs.Workspace,generation,owner.Token,progress):
                WorkspaceHistory.SaveAs(source,inputs.Workspace,destination,reviewed!,owner.Token,progress),
                owner.Token);
            if(!writing)
            {
                owner.Token.ThrowIfCancellationRequested();
                if(!matches() || digest!=null && !digest.Equals(result.SourceSha256,StringComparison.OrdinalIgnoreCase))
                {
                    Failure(HistoryText.Changed,retry:false);
                    return;
                }
            }
            else
            {
                // Cancellation can't take back a successful non-replacing rename.
                Result=destination;
                closeAfterCancel=false;
            }
            digest=result.SourceSha256;
            ShowVersion(result);
        }
        catch(OperationCanceledException) when(owner.IsCancellationRequested)
        {
            Failure(writing?HistoryText.CopyCancelled:HistoryText.Cancelled);
        }
        catch(WorkspaceHistoryUnavailable error)
        {
            closeAfterCancel=false;
            Failure(error.Interrupted?HistoryText.Interrupted:HistoryText.None,retry:false);
        }
        catch(Exception error)
        {
            closeAfterCancel=false;
            Failure(writing?HistoryText.NotSaved:HistoryText.Failed,error);
        }
        finally
        {
            running=null;
            Busy.Visibility=Visibility.Collapsed;
            Back.IsEnabled=true;
            Back.Content=HistoryText.Close;
            Availability();
            if(closeAfterCancel)Close();
        }
    }

    void Stop()
    {
        if(running==null){Close();return;}
        running.Cancel();
        Back.IsEnabled=false;
        Notice.Text=HistoryText.Stopping;
    }
    void BackClick(object sender,RoutedEventArgs e)=>Stop();
    void KeyPressed(object sender,KeyEventArgs e)
    {
        if(e.Key!=Key.Escape)return;
        e.Handled=true;
        Stop();
    }
    void BeforeClose(object? sender,CancelEventArgs e)
    {
        if(running==null)return;
        closeAfterCancel=true;
        e.Cancel=true;
        Stop();
    }
}
