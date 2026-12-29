using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    sealed record RecoveryPlan(DriveChoice Source,string Workspace,string Destination,WorkspaceRecoveryResult Preview);
    RecoveryPlan? pendingRecovery;

    bool RecoverySource(DriveChoice choice,string file)=>
        ReferenceEquals(choice,Sources.SelectedItem) && !choice.Review && LocalChanges.IsChecked==true &&
        !createLog && logPath==file && choice.Request is {Device:null,Snapshot:null,Images.Length:<=1};

    void ClearRecovery()
    {
        pendingRecovery=null;
        RecoveryConsent.IsChecked=false;
        RecoveryApply.IsEnabled=false;
        RecoveryPane.Visibility=Visibility.Collapsed;
        RecoveryDetails.Clear();
        LogActions.Visibility=logPath!=null && !createLog?Visibility.Visible:Visibility.Collapsed;
    }

    void RecoveryDismiss(object sender,RoutedEventArgs e)
    {
        if(running!=null)return;
        bool preview=pendingRecovery!=null;
        ClearRecovery();
        UpdateAction();
        if(preview)Say(DriveText.PreviewCanceled);
        if(RecoverLog.IsVisible)RecoverLog.Focus();
    }

    void ConsentChanged(object sender,RoutedEventArgs e)=>
        RecoveryApply.IsEnabled=pendingRecovery!=null && RecoveryConsent.IsChecked==true;

    void ShowRecovery(RecoveryPlan plan,bool saved)
    {
        var result=plan.Preview;
        var request=plan.Source.Request;
        string source=request.Demo?DriveText.DemoTitle:Label(request.Images.Single());
        pendingRecovery=saved?null:plan;
        RecoveryConsent.IsChecked=false;
        RecoveryApply.IsEnabled=false;
        RecoveryApply.Visibility=RecoveryConsent.Visibility=saved?Visibility.Collapsed:Visibility.Visible;
        RecoveryBack.Content=saved?DriveText.Done:DriveText.Cancel;
        RecoveryTitle.Text=saved?DriveText.RecoveryVerified:DriveText.RecoveryPreview;
        RecoverySummary.Text=DriveText.RecoveryBoundary(result.Generation,result.RecoveredTailBytes)+
            DriveText.RecoveryWarning;
        RecoveryDetails.Text=string.Join(Environment.NewLine,
            DriveText.RecoveryImage(source),
            DriveText.RecoveryWorkspace(Label(plan.Workspace)),
            $"{(saved?DriveText.RecoveryCopy:DriveText.ProposedCopy)}    {Label(plan.Destination)}",
            DriveText.KeepCommit(result.Generation,result.RecoveredTailBytes),
            DriveText.CopySize(result.SourceBytes,result.TargetBytes,result.Blocks),
            DriveText.SourceDigest(result.SourceSha256),
            $"{(saved?DriveText.Copy:DriveText.ExpectedCopy)} SHA-256    {result.TargetSha256}",
            DriveText.RecoveryKeep);
        RecoveryDetails.Select(0,0);
        RecoveryDetails.ScrollToHome();
        LogActions.Visibility=Visibility.Collapsed;
        RecoveryPane.Visibility=Visibility.Visible;
        Say(saved?DriveText.RecoveryComplete:DriveText.RecoveryCheckPaths);
        if(IsVisible)Dispatcher.BeginInvoke(()=>
        {
            if(closing || !RecoveryPane.IsVisible)return;
            RecoveryDetails.Focus();
            RecoveryTitle.BringIntoView();
        });
    }

    IProgress<ScanProgress> RecoveryProgress(CancellationToken cancel)
    {
        var owner=running;
        return new Progress<ScanProgress>(p=>
        {
            if(owner==running && !cancel.IsCancellationRequested)
                Say($"{p.Step}  {p.Count:N0}"+(p.Total is {} total?$" / {total:N0}":""));
        });
    }

    // Input to this step is just a proposed destination. Only the separate
    // confirmation button can consume a successful, still-current preview.
    internal Task PreviewRecovery(string destination)=>Run(async cancel=>
    {
        ClearRecovery();
        if(Sources.SelectedItem is not DriveChoice source || logPath is not {} file || !RecoverySource(source,file))
            throw new IOException(DriveText.RecoveryNeedsSource);
        Say(DriveText.CheckingRecovery);
        var progress=RecoveryProgress(cancel);
        var result=await Task.Run(()=>WorkspaceRecovery.Preview(source.Request,file,destination,cancel,progress),cancel);
        cancel.ThrowIfCancellationRequested();
        if(!RecoverySource(source,file))throw new IOException(DriveText.PreviewChanged);
        ShowRecovery(new(source,file,destination,result),false);
    });

    async void RecoverClick(object sender,RoutedEventArgs e)
    {
        if(sender!=RecoveryApply || !RecoveryApply.IsEnabled || running!=null || closing ||
            RecoveryPane.Visibility!=Visibility.Visible || RecoveryConsent.IsChecked!=true ||
            pendingRecovery is not {} plan || !RecoverySource(plan.Source,plan.Workspace))return;
        pendingRecovery=null;
        RecoveryConsent.IsChecked=false;
        await Run(async cancel=>
        {
            Say(DriveText.CreatingRecovery);
            var progress=RecoveryProgress(cancel);
            try
            {
                var result=await Task.Run(()=>WorkspaceRecovery.Recover(plan.Source.Request,plan.Workspace,
                    plan.Destination,plan.Preview.SourceSha256,cancel,progress),cancel);
                if(result!=plan.Preview)
                    throw new IOException(DriveText.RecoveryMismatch);
                ShowRecovery(plan,true);
            }
            catch(OperationCanceledException)
            {
                ClearRecovery();
                Say(DriveText.RecoveryCanceled,true);
            }
            catch
            {
                ClearRecovery();
                throw;
            }
        });
    }

    void DriveThemeChanged(object? sender,PropertyChangedEventArgs e)
    {
        if(e.PropertyName==nameof(SystemParameters.HighContrast))RecoveryContrast(SystemParameters.HighContrast);
    }

    internal void RecoveryContrast(bool high)
    {
        DriveContrast(high);
        LocalSetup.Background=high?SystemColors.WindowBrush:new SolidColorBrush(Color.FromRgb(235,242,255));
        LocalHeading.Foreground=high?SystemColors.WindowTextBrush:new SolidColorBrush(Color.FromRgb(32,69,125));
        RecoveryPane.Background=high?SystemColors.WindowBrush:Brushes.White;
        RecoveryPane.BorderBrush=high?SystemColors.WindowTextBrush:(Brush)FindResource("Rule");
        RecoveryDetails.Background=high?SystemColors.WindowBrush:(Brush)FindResource("Paper");
        foreach(var text in new[]{LocalHint,LogHint,LogName,RecoveryTitle,RecoverySummary,ConsentLabel,ReceiptHint,InventoryWarning,ReceiptOwner})
            text.Foreground=high?SystemColors.WindowTextBrush:(Brush)FindResource(text==RecoverySummary?"Amber":
                text==RecoveryTitle || text==ConsentLabel?"Ink":"Muted");
        foreach(var c in new Control[]{NewLog,ExistingLog,CheckLog,CompactLog,RecoverLog,SaveImage,
            RecoveryDetails,RecoveryConsent,RecoveryApply,RecoveryBack,
            ExportReceipt,CopySaved,CopyKey,SavedDigest,SavedKey,HistoryRows})
        {
            if(high)c.Style=new Style(c.GetType());
            else if(c==RecoveryApply)c.Style=(Style)FindResource("Primary");
            else c.ClearValue(StyleProperty);
        }
    }
}
