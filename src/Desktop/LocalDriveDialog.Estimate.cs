using System.IO;
using System.Windows;
using System.Windows.Controls;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class LocalDriveDialog
{
    LocalCopyEstimate? batch;
    bool unreadable;
    bool MayMeasure=>!closed && !resume && operation==null;
    bool Shortfall=>batch!=null && (!batch.FitsDrive || room!=null && !batch.HasRoom(room));
    bool EstimateProblem=>unreadable || Shortfall;

    void ShowBatch()
    {
        if(resume)return;
        bool problem=EstimateProblem;
        string text=unreadable?SetupText.SizeReadError:batch==null?"":LocalDriveText.Batch(batch,room);
        BatchNote.Text=text;
        BatchNote.Visibility=ResetBatch.Visibility=text.Length==0?Visibility.Collapsed:Visibility.Visible;
        BatchNote.SetResourceReference(TextBlock.ForegroundProperty,problem?"Amber":"Ink");
        Confirm.IsEnabled=!problem;
    }

    // The dialog retains totals only. A different host folder can reuse
    // the estimate, never a free-space observation or the old confirmation.
    internal void SetBatch(LocalCopyEstimate? result,bool failed=false)
    {
        if(!MayMeasure)return;
        batch=result;
        unreadable=failed;
        Confirm.IsChecked=false;
        Refresh();
    }

    void ClearBatch(object sender,RoutedEventArgs e)
    {
        if(!MayMeasure)return;
        SetBatch(null);
        MeasureFiles.Focus();
    }

    async void EstimateClick(object sender,RoutedEventArgs e)
    {
        if(!MayMeasure)return;
        try
        {
            if(FileSizeSelection.Pick(this) is {} files)await EstimateFiles(files);
        }
        catch(Exception error) when(FileSizeSelection.Unavailable(error)){SetBatch(null,true);}
    }

    internal async Task EstimateFiles(string[] paths,Func<string,long>? measure=null)
    {
        if(!MayMeasure || paths.Length==0)return;
        if(paths.Length>LocalDrives.MaxEntries)
        {
            SetBatch(new(paths.Length,LocalCopyLimit.Items));
            return;
        }
        measure??=FileSizeSelection.Length;
        long started=revision;
        using var cancel=new CancellationTokenSource();
        operation=cancel;
        batch=null;
        unreadable=false;
        Confirm.IsChecked=false;
        Fields.IsEnabled=Apply.IsEnabled=false;
        Refresh();
        Say(SetupText.Measuring);
        LocalCopyEstimate? result=null;
        try
        {
            result=await Task.Run(()=>
            {
                var files=new (string Name,long Bytes)[paths.Length];
                for(int i=0;i<paths.Length;i++)
                {
                    cancel.Token.ThrowIfCancellationRequested();
                    files[i]=(Path.GetFileName(paths[i]),measure(paths[i]));
                }
                cancel.Token.ThrowIfCancellationRequested();
                return LocalDrives.EstimateCopy(files);
            },cancel.Token);
        }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested){}
        catch(Exception error) when(FileSizeSelection.Unavailable(error)){}
        finally
        {
            operation=null;
            if(!closed)
            {
                Fields.IsEnabled=true;
                if(started==revision)SetBatch(result,result==null);
                else Refresh();
            }
        }
        if(closed || started!=revision)return;
        if(result is {FitsDrive:true} && Companion()!=null)await CheckLocation();
        if(closed || started!=revision)return;
        MeasureFiles.Focus();
        BatchNote.BringIntoView();
    }
}
