using System.IO;
using System.Windows;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class NewVolumeDialog
{
    bool CanEstimate=>simple && knownReceipt==null && !closed && !checking;

    void ShowEstimate(string message,bool problem=false)
    {
        Estimate.Text=message;
        Estimate.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
            problem?"Amber":"Muted");
        Estimate.Visibility=message.Length==0?Visibility.Collapsed:Visibility.Visible;
    }

    async void SuggestSizeClick(object sender,RoutedEventArgs e)
    {
        if(!CanEstimate)return;
        string[] files;
        try
        {
            if(FileSizeSelection.Pick(this) is not {} selection)return;
            files=selection;
        }
        catch(Exception error) when(FileSizeSelection.Unavailable(error))
        {
            if(CanEstimate)SetEstimate(null,SetupText.SizeReadError);
            return;
        }
        await EstimateFiles(files);
    }

    internal async Task EstimateFiles(string[] files,Func<string,long>? measure=null)
    {
        if(!CanEstimate || files.Length==0)return;
        if(files.Length>NativeVolumes.MaxEntries)
        {
            SetEstimate(null,Recommendation(null,files.Length));
            return;
        }
        measure??=FileSizeSelection.Length;
        using var stop=new CancellationTokenSource();
        checkingSource=stop;
        checking=true;
        Fields.IsEnabled=Apply.IsEnabled=false;
        Confirm.IsChecked=false;
        ShowEstimate(SetupText.Measuring);
        try
        {
            var pick=await Task.Run(()=>FileSizeSelection.Measure(files,measure,stop.Token),stop.Token);
            if(closed || stop.IsCancellationRequested)return;
            ShowRecommendation(pick);
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested){}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            if(!closed)SetEstimate(null,SetupText.SizeReadError);
        }
        finally
        {
            checkingSource=null;
            checking=false;
            if(!closed)
            {
                Fields.IsEnabled=true;
                ValidateFields();
                SuggestSize.Focus();
                Estimate.BringIntoView();
            }
        }
    }

    void ShowRecommendation(LocalCopyEstimate pick)
    {
        int? size=pick.FixedImageMiB;
        string text=pick.Limit is LocalCopyLimit.Name or LocalCopyLimit.Duplicate?
            LocalDriveText.Batch(pick,null):pick.NeedsGrowingNames?SetupText.FixedNames:
            Recommendation(size,pick.FileCount);
        SetEstimate(size,text,pick);
    }

    string Recommendation(int? size,int files)
    {
        if(size!=null)return SetupText.Suggested(files);
        if(files>NativeVolumes.MaxEntries)
            return SetupText.TooMany(NativeVolumes.MaxEntries)+(files<=LocalDrives.MaxEntries &&
                GrowingDrive.Visibility==Visibility.Visible?SetupText.GrowingCount:"");
        return SetupText.TooLarge(Space(NativeVolumes.MaxFileBytes(NativeVolumes.SizesMiB[^1])));
    }

    void SetEstimate(int? size,string message,LocalCopyEstimate? local=null)
    {
        // Even an unchanged suggestion cannot reuse an old confirmation.
        // If the selection is too large, require a new manual choice.
        Confirm.IsChecked=false;
        Capacity.SelectedItem=size==null?null:Capacity.Items.Cast<SizeChoice>().Single(s=>s.MiB==size);
        batch=local;
        if(local is {FitsDrive:true} && GrowingDrive.Visibility==Visibility.Visible &&
            (size==null || local.MinimumHostBytes<RequiredSpace(size.Value)))
            message+=SetupText.GrowingBudget(Space(local.MinimumHostBytes,true));
        ShowEstimate(message,size==null);
    }
}
