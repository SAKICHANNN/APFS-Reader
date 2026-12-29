using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Apfs.Export;
using Apfs.Reader;
using Microsoft.Win32;
namespace Apfs.Desktop;

public partial class MainWindow
{
    // Use a folder, not the current row number, while editing the batch order.
    sealed class CoverageScope {internal string? Folder;}

    async Task<(PreviousBatch[] Inputs,BatchCoverage Preview)?> PrepareCoverage(
        IReadOnlyList<PreviousBatch> start,Func<string,string[]>? chooseMore,string? baselineFolder)
    {
        // Stage edits independently. Do not replace the last result, baseline or
        // destination paths until every selected receipt passed the new preview.
        var scope=new CoverageScope{Folder=baselineFolder};
        var inputs=start.ToArray();
        while(!closed)
        {
            var selected=await ChooseBatches(null,inputs,chooseMore??AddBatchFolders,scope);
            if(selected==null)return null;
            inputs=selected;
            int? baseline=scope.Folder==null?null:Array.FindIndex(inputs,x=>x.Folder==scope.Folder)+1;
            BatchCoverage preview;
            try
            {
                preview=await Work("预检批次记录","正在核对批次与卷版本。未读取副本正文。",
                    (ct,p)=>Task.Run(()=>BatchCoverage.Preview(inputs,baseline,ct,p),ct));
            }
            catch(OperationCanceledException){return null;}
            catch(Exception ex)
            {
                if(await Ask("未能合并记录","\uE7BA",[
                    Body(Display.Error(ex)),Body("请确认批次来自同一个卷版本，记录摘要与输入次序对应。独立核对的副本请用「复核单批」。")],
                    [("close","关闭"),("back","返回列表")],true)!="back")return null;
                continue;
            }
            return (inputs,preview);
        }
        return null;
    }

    internal async Task<BatchCoverage?> ReviewBatches(IReadOnlyList<PreviousBatch> start,
        Func<string,string[]>? chooseMore=null,Func<string?>? reportLocation=null)
    {
        var selection=await PrepareCoverage(start,chooseMore,null);
        while(!closed && selection is {} active)
        {
            var (inputs,preview)=active;
            var panel=new CoveragePanel();
            var report=preview;
            void Submit(string key)
            {
                if(ReferenceEquals(ModalWorkspace.Content,panel))Answer(key);
            }
            panel.ShowEntry+=()=>Submit("details");
            panel.ShowBatches+=()=>Submit("history");
            panel.Show(report);
            try
            {
                while(!closed)
                {
                    string? choice=await CoverageResults(panel,report);
                    if(choice=="edit")
                    {
                        var baseline=preview.Baseline is int n?inputs[n-1].Folder:null;
                        var edited=await PrepareCoverage(inputs,chooseMore,baseline);
                        if(edited==null)continue;
                        selection=edited;
                        break;
                    }
                    if(choice=="details" && panel.Selected is {} row)
                    {
                        await CoverageRowDetails(row,inputs);
                        continue;
                    }
                    if(choice=="history")
                    {
                        await CoverageBatchDetails(report,inputs);
                        continue;
                    }
                    if(choice=="save")
                    {
                        await Protect(async ()=>
                        {
                            string? location;
                            if(reportLocation!=null)location=reportLocation();
                            else
                            {
                                var picker=new OpenFolderDialog{Title="选择批次以外的报告保存位置",
                                    Multiselect=false,DereferenceLinks=false,AddToRecent=false};
                                location=picker.ShowDialog(this)==true?picker.FolderName:null;
                            }
                            if(location!=null)
                            {
                                var saved=await Work("保存多批复核报告","报告包含当前范围的全部路径、候选与核对状态。",
                                    (ct,p)=>Task.Run(()=>report.Save(location,p,ct),ct));
                                await ShowSavedReport(saved,"列出路径");
                            }
                        });
                        continue;
                    }
                    if(choice=="verify" && report.State==ReviewState.Preview && preview.Totals.Pending>0)
                    {
                        if(await ConfirmCoverageRead(preview) is {} read)
                        {
                            // Verify returns the partial evidence on cancellation.
                            // Never turn a stopped run into a fresh green preview.
                            report=await Work("核对本地副本","先重新确认批次目录和核对记录，再逐项读取。",
                                (ct,p)=>Task.Run(()=>preview.Verify(read.repeat,ct,p,read.all)));
                            panel.Show(report);
                        }
                        continue;
                    }
                    return report;
                }
            }
            finally{panel.Release();}
        }
        return null;
    }

    internal static string CoverageTitle(BatchCoverage report)=>report.State switch
    {
        ReviewState.Preview=>"多批复核 · 记录预检",
        ReviewState.Cancelled=>"已取消，复核未完成",
        ReviewState.Stopped=>"已停止，复核未完成",
        _ when report.Totals.Count==0=>"未列出可核对的路径",
        _ when !report.AllListedCovered=>"部分路径没有匹配副本",
        _ when report.HasWarnings=>"列出路径已匹配，仍有提示",
        _=>"列出路径均已匹配"
    };

    async Task<string?> CoverageResults(CoveragePanel panel,BatchCoverage report)
    {
        bool preview=report.State==ReviewState.Preview;
        bool warn=report.HasWarnings || !preview && !report.AllListedCovered;
        bool verify=preview && report.Totals.Pending>0;
        var actions=new List<(string,string)>{("close","关闭"),("edit","调整批次"),("save",preview?"保存预检…":"保存报告…")};
        if(verify)actions.Add(("verify","复核副本…"));
        double width=Card.MaxWidth,height=Card.MaxHeight;
        var align=Card.VerticalAlignment;
        try
        {
            Card.MaxWidth=1040;Card.MaxHeight=725;Card.VerticalAlignment=VerticalAlignment.Stretch;
            var prompt=Ask(CoverageTitle(report),warn?"\uE7BA":preview?"\uE9D5":"\uE73E",[],
                actions.ToArray(),warn,panel,verify?"verify":"save");
            foreach(Button b in ModalButtons.Children)
                if(b.Content as string is "保存报告…" or "保存预检…")
                    b.ToolTip="保存本范围的全部记录和候选，不受显示筛选影响。不会作为复制记录使用。";
            return await prompt;
        }
        finally
        {
            Card.MaxWidth=width;Card.MaxHeight=height;Card.VerticalAlignment=align;
        }
    }

    async Task<(bool repeat,bool all)?> ConfirmCoverageRead(BatchCoverage plan)
    {
        var t=plan.Totals;
        static CheckBox Mode(string text,string id)
        {
            var box=new CheckBox{Content=text,VerticalContentAlignment=VerticalAlignment.Center,
                Margin=new Thickness(1,6,0,8)};
            AutomationProperties.SetAutomationId(box,id);
            return box;
        }
        var every=Mode("检查全部可用候选，包括重复副本","CoverageAll");
        var twice=Mode("每个文件都完整读取两次","CoverageRepeat");
        var cost=Body("");
        void Cost()
        {
            decimal high=(decimal)t.CandidateBytes*(twice.IsChecked==true?2:1)+t.RecheckBytesUpperBound;
            cost.Text=$"含收尾复查，最多读取约 {Display.Size(high)} 副本数据。"+
                (every.IsChecked==true?"每份可用副本都会单独核对。":"按列表顺序采用第一份相符的副本，后续重复项不读。");
        }
        every.Checked+=(_,_)=>Cost();every.Unchecked+=(_,_)=>Cost();
        twice.Checked+=(_,_)=>Cost();twice.Unchecked+=(_,_)=>Cost();
        Cost();
        bool warn=plan.HasWarnings;
        var fields=new List<UIElement>{
            Body("复核整个预检范围，搜索和筛选只影响显示。不会打开原盘、自动寻找旧批次或覆盖副本。"),
            Facts(("批次范围",plan.Baseline is int b?$"以第 {b} 批列出的路径为准":"所有已选记录中的路径"),
                  ("等待复核",$"{t.Pending:N0} 项，含文件夹和附加数据"),
                  ("暂不采用",$"{t.Conflicts:N0} 项记录冲突  ·  {t.NoRecord:N0} 项无可用记录")),
            every,twice,cost};
        if(plan.Batches.Any(b=>!b.Pinned))fields.Add(Body("有批次未提供独立保存的摘要。即使副本与记录相符，也无法确认这些记录本身有无变动。"));
        fields.Add(Body("核对文件大小与 SHA-256，文件夹仅检查是否存在。逐项复查无法保证所有文件在同一时刻都有效。"));
        if(await Ask("确认复核范围","\uE9D5",fields,[("back","返回"),("start","开始复核")],warn)!="start")
            return null;
        return (twice.IsChecked==true,every.IsChecked==true);
    }
}
