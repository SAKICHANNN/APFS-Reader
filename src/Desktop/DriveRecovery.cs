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
        if(preview)Say("已取消预览，没有创建恢复副本。");
        if(RecoverLog.IsVisible)RecoverLog.Focus();
    }

    void ConsentChanged(object sender,RoutedEventArgs e)=>
        RecoveryApply.IsEnabled=pendingRecovery!=null && RecoveryConsent.IsChecked==true;

    void ShowRecovery(RecoveryPlan plan,bool saved)
    {
        var result=plan.Preview;
        var request=plan.Source.Request;
        string source=request.Demo?"内置示例卷":Label(request.Images.Single());
        pendingRecovery=saved?null:plan;
        RecoveryConsent.IsChecked=false;
        RecoveryApply.IsEnabled=false;
        RecoveryApply.Visibility=RecoveryConsent.Visibility=saved?Visibility.Collapsed:Visibility.Visible;
        RecoveryBack.Content=saved?"完成":"取消";
        RecoveryTitle.Text=saved?"恢复副本已创建并核验":"预览恢复范围";
        RecoverySummary.Text=$"只保留到第 {result.Generation:N0} 次完整提交。副本不含末尾 {result.RecoveredTailBytes:N0} 字节未提交记录，"+
            "最近编辑可能缺失。请保留原镜像和原工作区。副本仍需原镜像，也可能包含旧内容。";
        RecoveryDetails.Text=string.Join(Environment.NewLine,
            $"原镜像    {source}",
            $"原工作区    {Label(plan.Workspace)}",
            $"{(saved?"恢复副本":"拟新建副本")}    {Label(plan.Destination)}",
            $"保留第 {result.Generation:N0} 次提交    舍去 {result.RecoveredTailBytes:N0} 字节未提交记录",
            $"原工作区 {result.SourceBytes:N0} 字节    副本 {result.TargetBytes:N0} 字节    已核对 {result.Blocks:N0} 个数据块",
            $"原工作区 SHA-256    {result.SourceSha256}",
            $"{(saved?"副本":"预计副本")} SHA-256    {result.TargetSha256}",
            "请同时保留原镜像和原工作区。副本可能含旧内容。仅凭日志不能排除整段回滚。");
        RecoveryDetails.Select(0,0);
        RecoveryDetails.ScrollToHome();
        LogActions.Visibility=Visibility.Collapsed;
        RecoveryPane.Visibility=Visibility.Visible;
        Say(saved?"副本已核验，仍选中原工作区。请核对最近编辑。":"尚未写入。请核对完整路径和恢复范围，再确认创建。");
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
            throw new IOException("请先选择单个原镜像或示例，再打开已有的工作区。");
        Say("正在核对原件、最后的完整提交和目标位置…");
        var progress=RecoveryProgress(cancel);
        var result=await Task.Run(()=>WorkspaceRecovery.Preview(source.Request,file,destination,cancel,progress),cancel);
        cancel.ThrowIfCancellationRequested();
        if(!RecoverySource(source,file))throw new IOException("选择已变化，请重新预览。");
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
            Say("正在重新核对原件并创建恢复副本…");
            var progress=RecoveryProgress(cancel);
            try
            {
                var result=await Task.Run(()=>WorkspaceRecovery.Recover(plan.Source.Request,plan.Workspace,
                    plan.Destination,plan.Preview.SourceSha256,cancel,progress),cancel);
                if(result!=plan.Preview)
                    throw new IOException("实际回执与预览不符。请保留原件，核对副本后再使用。");
                ShowRecovery(plan,true);
            }
            catch(OperationCanceledException)
            {
                ClearRecovery();
                Say("已取消恢复。请保留原工作区，不要使用 .partial 文件。",true);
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
