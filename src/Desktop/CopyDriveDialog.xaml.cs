using Apfs.Core;
using Apfs.Reader;
using Microsoft.Win32;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Automation;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Apfs.Desktop;

// Checks run on regular files only. Starting the worker is a separate
// action owned by the caller after a positive dialog result.
public partial class CopyDriveDialog:Window
{
    readonly Func<string,string?> previous;
    readonly HashSet<Guid> open;
    readonly bool runtime;
    string? source;
    CancellationTokenSource? checking;
    bool leaving;
    bool Disk=>source?.EndsWith(".img",StringComparison.OrdinalIgnoreCase)==true;
    string Extension=>Disk?".img":".apfs";
    internal NativeCopyPlan? Plan {get;private set;}
    internal char? SelectedLetter=>Letter.SelectedItem is string {Length:2} text?text[0]:null;

    internal CopyDriveDialog(string? image,IEnumerable<char> options,char? prefer,IEnumerable<Guid> volumes,
        Func<string,string?> previous,bool runtime)
    {
        this.previous=previous;
        this.runtime=runtime;
        open=[..volumes];
        InitializeComponent();
        var work=SystemParameters.WorkArea;
        Height=Math.Clamp(work.Height-60,MinHeight,Height);
        Width=Math.Clamp(work.Width-60,MinWidth,Width);
        var letters=options.Where(ch=>ch is >='D' and <='Z').Distinct().Select(ch=>ch+":").ToArray();
        Letter.ItemsSource=letters;
        if(prefer.HasValue)Letter.SelectedItem=prefer.Value+":";
        if(!prefer.HasValue && letters.Length!=0)Letter.SelectedIndex=0;
        SetSource(image);
        Loaded+=(_,_)=>{if(source==null)PickSource.Focus();else PickTarget.Focus();};
    }

    // Keep both the root and the last part of the folder visible. The
    // complete path is available to assistive technology and on hover.
    static void ShowLocation(TextBlock name,TextBlock folder,string? path,string hint)
    {
        string full=path==null?"":DriveCenter.Label(path);
        string parent=Path.GetDirectoryName(full)??"";
        var elements=new StringInfo(parent);
        folder.Text=elements.LengthInTextElements<=32?parent:
            Path.GetPathRoot(parent)+"…"+elements.SubstringByTextElements(elements.LengthInTextElements-26);
        folder.Visibility=parent==""?Visibility.Collapsed:Visibility.Visible;
        folder.ToolTip=parent.Length==0?null:parent;
        name.Text=path==null?hint:Path.GetFileName(full);
        name.ToolTip=path==null?null:full;
        AutomationProperties.SetHelpText(name,full);
        AutomationProperties.SetHelpText(folder,parent);
    }

    void ClearChoice()
    {
        Plan=null;
        Apply.IsEnabled=false;
        Ready.Visibility=Folder.Visibility=Visibility.Collapsed;
        Volume.Text=Needed.Text=Available.Text=Folder.Text="";
        Limits.Visibility=Visibility.Visible;
        ShowLocation(TargetName,Folder,null,DriveText.CopyTargetHint);
        Volume.ToolTip=null;
        Warning.Text=Disk?DriveText.CopyDiskPrivacy:DriveText.CopyPrivacy;
        Message("");
    }

    internal void SetSource(string? image)
    {
        if(checking!=null || leaving)return;
        source=image;
        ClearChoice();
        ShowLocation(SourceName,SourceFolder,image,DriveText.CopySourceHint);
        PickTarget.IsEnabled=image!=null;
    }

    internal static OpenFileDialog SourcePicker()=>new()
    {
        AddToRecent=false,DereferenceLinks=false,CheckFileExists=true,Multiselect=false,
        AddExtension=false,Filter=DriveText.CopyFilter,Title=DriveText.CopySource
    };

    internal SaveFileDialog TargetPicker()=>new()
    {
        AddToRecent=false,DereferenceLinks=false,CheckPathExists=true,CreateTestFile=false,
        CreatePrompt=false,OverwritePrompt=false,AddExtension=true,DefaultExt=Extension,
        FileName=Path.GetFileNameWithoutExtension(source)+DriveText.CopySuffix+Extension,
        Filter=Disk?SetupText.DiskFilter:SetupText.ImageFilter,Title=DriveText.CopyTarget
    };

    void SourceClick(object sender,RoutedEventArgs e)
    {
        if(checking!=null || leaving)return;
        try
        {
            var picker=SourcePicker();
            if(picker.ShowDialog(this)==true)
            {
                SetSource(picker.FileName);
                PickTarget.Focus();
            }
        }
        catch(Exception ex){SetSource(null);Message(Display.Error(ex));}
    }

    async void TargetClick(object sender,RoutedEventArgs e)
    {
        if(checking!=null || leaving || source==null)return;
        try
        {
            var picker=TargetPicker();
            if(picker.ShowDialog(this)==true)await CheckDestination(picker.FileName);
        }
        catch(Exception ex){ClearChoice();Message(Display.Error(ex));}
    }

    void Message(string text,bool error=true)
    {
        if(error)AutomationProperties.SetLiveSetting(StatusLine,AutomationLiveSetting.Polite);
        StatusLine.Text=DriveCenter.Label(text);
        StatusLine.SetResourceReference(TextBlock.ForegroundProperty,error?"Amber":"Muted");
        StatusLine.Visibility=text.Length>0?Visibility.Visible:Visibility.Collapsed;
    }

    // Progress can arrive after a cancellation, a failure or a new choice.
    // Only the current scan owns this UI, and finishing its byte count does
    // not mean the destination or volume is usable.
    void ShowScan(CancellationTokenSource owner,ScanProgress update)
    {
        if(leaving || checking!=owner || owner.IsCancellationRequested ||
            update.Total is not long total || total<=0 || update.Count<0 || update.Count>total)return;
        if(update.Count==total)
        {
            Busy.IsIndeterminate=true;
            Message(DriveText.CopyDestination,false);
        }
        else
        {
            int percent=(int)(100m*update.Count/total);
            if(!Busy.IsIndeterminate && Busy.Value>=percent)return;
            Busy.IsIndeterminate=false;
            Message(DriveText.CopyScan(percent,DriveSpace.Format(update.Count),DriveSpace.Format(total,true)),false);
            Busy.Value=percent;
        }
    }

    internal async Task CheckDestination(string destination)
    {
        if(source is not {} image || leaving || checking!=null)return;
        ClearChoice();
        using var attempt=new CancellationTokenSource();
        checking=attempt;
        Busy.IsIndeterminate=true;
        Busy.Value=0;
        Busy.Visibility=Visibility.Visible;
        AutomationProperties.SetLiveSetting(StatusLine,AutomationLiveSetting.Off);
        Letter.IsEnabled=Choices.IsEnabled=false;
        Message(DriveText.CopyChecking,false);
        try
        {
            ShowLocation(TargetName,Folder,destination,DriveText.CopyTargetHint);
            if(!destination.EndsWith(Extension,StringComparison.OrdinalIgnoreCase))
            {
                Message(DriveText.CopyExtension(Extension));
                return;
            }
            string? expected=previous(image);
            var progress=new Progress<ScanProgress>(update=>ShowScan(attempt,update));
            var plan=await Task.Run(()=>NativeVolumes.PreviewCopy(image,destination,
                cancel:attempt.Token,progress:progress),attempt.Token);
            attempt.Token.ThrowIfCancellationRequested();
            if(leaving || source!=image)return;
            if(expected!=null && !plan.SourceSha256.Equals(expected,StringComparison.OrdinalIgnoreCase))
            {
                Message(DriveText.CopyChanged);
                return;
            }
            if(open.Contains(plan.VolumeId))
            {
                Message(DriveText.CopyBusy);
                return;
            }
            Volume.Text=DriveText.CopyReady+"   ·   "+DriveCenter.Label(plan.VolumeName);
            Volume.ToolTip=Volume.Text;
            Needed.Text=DriveSpace.Format(plan.MinimumFreeBytes,true);
            Available.Text=DriveSpace.Format(plan.EditBytes);
            if(plan.UsesSparseStorage)
                Warning.Text+=" "+DriveText.CopyTransfer(DriveSpace.Format(plan.ImageBytes,true));
            Limits.Visibility=Visibility.Collapsed;
            Ready.Visibility=Visibility.Visible;
            Plan=plan;
        }
        catch(OperationCanceledException) when(attempt.IsCancellationRequested){ }
        catch(Exception ex) when(ex is InvalidDataException or NotSupportedException)
        {
            Message(DriveText.CopyUnavailable);
        }
        catch(Exception ex){Message(Display.Error(ex));}
        finally
        {
            checking=null;
            Busy.Visibility=Visibility.Collapsed;
            AutomationProperties.SetLiveSetting(StatusLine,AutomationLiveSetting.Polite);
            Letter.IsEnabled=Choices.IsEnabled=true;
            if(leaving)Close();
            else if(Plan!=null)CheckAction();
        }
    }

    void CheckAction()
    {
        Apply.IsEnabled=!leaving && runtime && Plan!=null && checking==null && SelectedLetter.HasValue;
        if(Plan!=null)Message(!runtime?DriveText.WinFspMissing:SelectedLetter==null?DriveText.SelectLetter:"");
    }

    void LetterChanged(object sender,SelectionChangedEventArgs e)=>CheckAction();
    void ApplyClick(object sender,RoutedEventArgs e)
    {
        CheckAction();
        if(Apply.IsEnabled)DialogResult=true;
    }
    void BeforeClose(object? sender,CancelEventArgs e)
    {
        if(DialogResult!=true)Plan=null;
        leaving=true;
        Apply.IsEnabled=false;
        if(checking==null)return;
        e.Cancel=true;
        Back.IsEnabled=false;
        checking.Cancel();
    }
    void BackClick(object sender,RoutedEventArgs e)=>Close();
    void Shortcut(object sender,KeyEventArgs e)
    {
        if(e.Key!=Key.Escape)return;
        e.Handled=true;
        Close();
    }
}
