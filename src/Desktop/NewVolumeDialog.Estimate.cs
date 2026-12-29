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
            SetEstimate(null,SetupText.TooMany(NativeVolumes.MaxEntries));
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
            int? size=await Task.Run(()=>
            {
                var lengths=new long[files.Length];
                for(int i=0;i<files.Length;i++)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    lengths[i]=measure(files[i]);
                }
                return NativeVolumes.MinimumImageMiB(lengths);
            },stop.Token);
            if(closed || stop.IsCancellationRequested)return;
            SetEstimate(size,size==null?
                SetupText.TooLarge(Space(NativeVolumes.MaxFileBytes(NativeVolumes.SizesMiB[^1]))):
                SetupText.Suggested(files.Length));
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

    void SetEstimate(int? size,string message)
    {
        // Even an unchanged suggestion cannot reuse an old confirmation.
        // If the selection is too large, require a new manual choice.
        Confirm.IsChecked=false;
        Capacity.SelectedItem=size==null?null:Capacity.Items.Cast<SizeChoice>().Single(s=>s.MiB==size);
        ShowEstimate(message,size==null);
    }
}
