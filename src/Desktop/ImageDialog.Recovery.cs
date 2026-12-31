using System.IO;
using System.Windows;
using System.Windows.Automation;
using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class ImageDialog
{
    NativeRevisionReview? recovery;
    bool checkedAttempt;
    internal bool RecoverySaved {get;private set;}
    bool CanReview=>Preserving && !checkedAttempt && inputs!.Expected==null &&
        selectedCheck==null && Expected.Text.Length==0;
    bool Reviewed=>CanReview && recovery!=null;

    void ForgetRecovery()
    {
        if(recovery==null)return;
        recovery=null;
        ConfirmReview.IsChecked=false;
    }

    void ShowRecovery()
    {
        ReviewEdits.Visibility=CanReview?Visibility.Visible:Visibility.Collapsed;
        ReviewEdits.Content=Reviewed?SetupText.ReviewAgain:SetupText.ReviewEdits;
        ReviewHelp.Text=SetupText.RecoveryHint;
        ReviewHelp.Visibility=CanReview && !Reviewed?Visibility.Visible:Visibility.Collapsed;
        AutomationProperties.SetHelpText(ReviewEdits,ReviewHelp.Text);
        ReviewCard.Visibility=ConfirmReview.Visibility=Reviewed?Visibility.Visible:Visibility.Collapsed;
        if(Reviewed && recovery is {} plan)
        {
            ReviewSummary.Text=SetupText.ReviewSummary(plan.Files,plan.Folders,plan.Generation);
            ReviewSpace.Text=SetupText.ReviewSpace(DriveSpace.Format(plan.ImageBytes),
                DriveSpace.Format(plan.MinimumFreeBytes,required:true));
            Apply.Content=LocalDriveText.SaveReview;
        }
        else ReviewSummary.Text=ReviewSpace.Text="";
    }

    IProgress<ScanProgress> ImageProgress(CancellationTokenSource cancel)=>
        new Progress<ScanProgress>(p=>
        {
            if(active!=cancel || cancel.IsCancellationRequested)return;
            bool known=p.Total is >0;
            Meter.IsIndeterminate=!known;
            if(known)Meter.Value=Math.Clamp((double)p.Count/p.Total!.Value*100,0,100);
            string step=LocalDriveText.ImageStep(p.Step);
            Status(known?$"{step}  ·  {Meter.Value:N0}%":step);
        });

    async void ReviewClick(object sender,RoutedEventArgs e)=>await PreviewRecovery();

    internal async Task PreviewRecovery()
    {
        if(active!=null || Result!=null || !CanReview)return;
        using var cancel=new CancellationTokenSource();
        active=cancel;
        ForgetRecovery();
        ShowRecovery();
        Fields.IsEnabled=Apply.IsEnabled=false;
        Meter.Visibility=Visibility.Visible;
        Meter.IsIndeterminate=true;
        Back.Content=SetupText.CancelOperation;
        Status(SetupText.ReviewingEdits);
        Meter.BringIntoView();
        string? problem=null;
        var progress=ImageProgress(cancel);
        try
        {
            var plan=await Task.Run(()=>NativeImages.ReviewRevision(inputs!.Image,inputs.Workspace,
                cancel.Token,progress),cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            if(!CanReview)throw new InvalidDataException();
            recovery=plan;
            ConfirmReview.IsChecked=false;
            Identity.IsExpanded=false;
        }
        catch(OperationCanceledException){problem=SetupText.ExportCanceled;}
        catch(Exception){problem=SetupText.CannotReview;}
        finally
        {
            active=null;
            Fields.IsEnabled=Back.IsEnabled=true;
            Meter.Visibility=Visibility.Collapsed;
            Meter.IsIndeterminate=false;
            Back.Content=SetupText.Cancel;
            ValidateFields();
            if(problem!=null)
            {
                Status(problem,true);
                StatusLine.BringIntoView();
            }
            if(closeAfterCancel)Close();
            else if(Reviewed)
            {
                if(destination==null)FullPath.Focus();
                else ConfirmReview.Focus();
                ReviewCard.BringIntoView();
            }
        }
    }
}
