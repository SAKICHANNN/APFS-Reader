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
        Message("");
    }

    internal void SetSource(string? image)
    {
        if(checking!=null || leaving)return;
        ClearChoice();
        source=image;
        ShowLocation(SourceName,SourceFolder,image,DriveText.CopySourceHint);
        PickTarget.IsEnabled=image!=null;
    }

    void SourceClick(object sender,RoutedEventArgs e)
    {
        if(checking!=null || leaving)return;
        try
        {
            var picker=new OpenFileDialog
            {
                AddToRecent=false,DereferenceLinks=false,CheckFileExists=true,Multiselect=false,
                DefaultExt=".apfs",Filter=SetupText.ImageFilter,Title=DriveText.CopySource
            };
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
            var picker=new SaveFileDialog
            {
                AddToRecent=false,DereferenceLinks=false,CheckPathExists=true,CreateTestFile=false,
                CreatePrompt=false,OverwritePrompt=false,AddExtension=true,DefaultExt=".apfs",
                FileName=Path.GetFileNameWithoutExtension(source)+DriveText.CopySuffix,
                Filter=SetupText.ImageFilter,Title=DriveText.CopyTarget
            };
            if(picker.ShowDialog(this)==true)await CheckDestination(picker.FileName);
        }
        catch(Exception ex){ClearChoice();Message(Display.Error(ex));}
    }

    void Message(string text,bool error=true)
    {
        StatusLine.Text=DriveCenter.Label(text);
        StatusLine.SetResourceReference(TextBlock.ForegroundProperty,error?"Amber":"Muted");
        StatusLine.Visibility=text.Length>0?Visibility.Visible:Visibility.Collapsed;
    }

    internal async Task CheckDestination(string destination)
    {
        if(source is not {} image || leaving || checking!=null)return;
        ClearChoice();
        using var attempt=new CancellationTokenSource();
        checking=attempt;
        Busy.Visibility=Visibility.Visible;
        Letter.IsEnabled=Choices.IsEnabled=false;
        Message(DriveText.CopyChecking,false);
        try
        {
            ShowLocation(TargetName,Folder,destination,DriveText.CopyTargetHint);
            string? expected=previous(image);
            var plan=await Task.Run(()=>NativeVolumes.PreviewCopy(image,destination,cancel:attempt.Token),attempt.Token);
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
