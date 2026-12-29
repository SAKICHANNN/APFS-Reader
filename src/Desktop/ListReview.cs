using System.IO;
using System.Windows;
using System.Windows.Controls;
using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

public partial class MainWindow
{
    void SetupReview()
    {
        Review.BackButton.Click+=(_,_)=>CloseReview();
        Review.InfoButton.Click+=async (_,_)=>await Protect(ReviewInformation);
        Review.SaveButton.Click+=async (_,_)=>await Protect(PickReportDestination);
        Review.CandidateButton.Click+=async (_,_)=>await Protect(OpenIndependent);
        Review.SwitchButton.Click+=NewReview;
        Review.ReadButton.Click+=async (_,_)=>await Protect(ReadList);
        Review.InspectButton.Click+=async (_,_)=>await Protect(InspectReference);
        Review.Inspect+=async ()=>await Protect(InspectReference);
    }
    void CloseReview(bool clear=false)
    {
        if(!clear && Review.Independent!=null){Review.BackToList();return;}
        if(clear)
        {
            Review.Clear();ReviewButton.Content=BrowserText.Manifest;ReviewButton.IsEnabled=true;
        }
        if(Review.Visibility==Visibility.Collapsed)return;
        Review.Visibility=Visibility.Collapsed;
        Workspace.IsEnabled=SideRail.IsEnabled=true;
        if(!clear)ReviewButton.Focus();
    }
    void ShowReview()
    {
        if(Current==null || Review.Current?.Catalog!=Current)return;
        Notification.Visibility=Visibility.Collapsed;autoHide.Stop();
        ReviewButton.Content=BrowserText.HashResults;
        Workspace.IsEnabled=SideRail.IsEnabled=false;
        Review.Visibility=Visibility.Visible;
        Review.UpdateAvailability();
        Review.BackButton.Focus();
    }
    void OpenReview(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen || Current==null)return;
        if(Review.Current?.Catalog==Current)ShowReview();
        else NewReview(sender,e);
    }
    async void NewReview(object sender,RoutedEventArgs e)
    {
        if(Review.Independent!=null)
        {
            if(!OverlayOpen && Review.LastBatch is {} last)Review.ShowIndependent(last);
            return;
        }
        if(OverlayOpen || Current is not { } catalog || Reader?.Failed!=false || here==null)return;
        await Protect(async ()=>
        {
            var root=Selected is [var row] && row.Entry.IsFolder?row.Entry:Whole?catalog.Root:here;
            var picker=new OpenFileDialog{Title="选择 SHA-256 清单或迁移记录",Multiselect=false,
                Filter="核对清单|*.sha256;*.sha256sum;SHA256SUMS;*.txt;*.json|所有文件|*.*",
                CheckFileExists=true,DereferenceLinks=false,AddToRecent=false};
            if(picker.ShowDialog(this)==true)await LoadReferenceList(root,picker.FileName);
        });
    }
    internal async Task LoadReferenceList(Entry root,string filename)
    {
        if(Current is not { } catalog || Reader?.Failed!=false)return;
        var hash=DigestInput("清单 SHA-256，可选","",out var expected);
        string? choice=await Ask("核对清单路径","\uE9D5",[
            Body("请确认起始目录与清单一致。按清单中保存的相对路径逐级查找，严格区分大小写。"),
            Facts(("清单文件",filename),("卷",catalog.Volume.Name),("起始目录",root.Path),("目录状态",catalog.Quality)),
            Caption("清单文件的 SHA-256（可选）"),hash,
            Body("可填入之前单独保存的清单摘要。预检只检查路径和已知大小，不读取文件正文。")
        ],[("cancel","取消"),("check","预检目录")],catalog.NeedsAttention);
        if(choice!="check" || catalog.Faulted)return;
        string digest=expected.Text.Trim();
        var preview=await Work("预检清单","正在检查格式和卷内目录。",(ct,_)=>Task.Run(()=>
            DigestReview.Preview(catalog,root,DigestList.Open(filename,digest==""?null:digest,ct),ct),ct));
        if(Current!=catalog || catalog.Faulted)return;
        Review.Bind(preview,filename);
        ShowReview();
    }
    async Task ReadList()
    {
        if(OverlayOpen || Review.Current is not { } shown || Current!=shown.Catalog || shown.Catalog.Faulted)return;
        if(Review.Independent!=null){await ReadIndependent(shown);return;}
        var t=shown.Totals;
        if(t.Eligible==0)return;
        var twice=new CheckBox{Content="对每个文件再读一遍，检查两次读取是否一致",IsChecked=false,
            VerticalContentAlignment=VerticalAlignment.Center,Margin=new Thickness(0,10,0,10)};
        var data=new List<UIElement>{
            Body("仅读取清单中已定位、大小符合已知记录的文件正文。不会修改源盘。"),
            Facts(("起始目录",shown.Folder.Path),("目录状态",shown.Catalog.Quality),
                ("清单指纹",shown.List.Pinned?"与提供的摘要一致":"未提供独立摘要"),
                ("可核对",$"{t.Eligible:N0} 项  ·  每遍 {Display.Size(t.EligibleBytes)}"),
                ("不读取正文",$"{t.Count-t.Eligible:N0} 项")),
            twice,
            Body("复读会增加一倍读取量。设备反复掉线或出现异响时，请停止读取。")};
        if(shown.State!=ReviewState.Preview)
            data.Insert(0,Body("本次将重新检查清单中的全部可读项目，在窗口内替换上次结果。"));
        if(shown.Catalog.NeedsAttention)data.Insert(0,Body(Display.Risk(shown.Catalog)));
        var answer=await Ask("确认核对范围","\uE9D5",data,[("cancel","取消"),("start","开始核对")],shown.Catalog.NeedsAttention);
        if(answer!="start" || shown.Catalog.Faulted)return;
        bool repeat=twice.IsChecked==true;
        var result=await Work("核对文件内容","正在确认来源状态。",(ct,p)=>Task.Run(()=>
        {
            var plan=shown.State==ReviewState.Preview?shown:
                DigestReview.Preview(shown.Catalog,shown.Folder,shown.List,ct);
            return plan.Verify(repeat,p,ct);
        },ct));
        if(Current!=shown.Catalog)return;
        Review.Bind(result,Review.Filename);
        ShowReview();
    }
    async Task PickReportDestination()
    {
        if(OverlayOpen || Review.Current is not { } v)return;
        var independent=Review.Independent;
        var answer=await Ask("导出核对报告","\uE74E",[
            Body(independent==null?$"报告包含全部 {v.Totals.Count:N0} 项的路径、大小、核对状态和摘要，不受当前筛选条件影响。":
                $"这份独立报告包含本批 {independent.Rows.Count:N0} 项的清单路径、大小、对象号和摘要，不受筛选或选择影响。原目录项仍缺失。"),
            Body("将新建一份 UTF-8 JSONL 文件，回读检查后再保存。报告可能包含个人信息，请选择可信的本地位置。"),
            Body("报告不包含文件正文，不能用来代替源文件或副本。")
        ],[("cancel","取消"),("save","选择文件夹")]);
        if(answer!="save")return;
        var picker=new OpenFolderDialog{Title="选择保存报告的本地文件夹",Multiselect=false,AddToRecent=false};
        if(picker.ShowDialog(this)==true)await SaveReport(v,picker.FolderName,independent);
    }
    internal async Task<SavedReport> SaveReport(DigestReview review,string folder,CandidateReview? independent=null)
    {
        var source=Reader?.Device?.DiskNumber;
        var report=await Work("保存核对报告","正在检查目标位置。",(ct,p)=>
            Task.Run(()=>independent==null?ReviewReport.Save(review,folder,source,p,ct):
                ReviewReport.Save(independent,folder,source,p,ct),ct));
        await ShowSavedReport(report,"清单项目");
        return report;
    }
    async Task ShowSavedReport(SavedReport report,string countLabel)
    {
        var answer=await Ask("报告已保存并回读","\uE73E",[
            Facts(("文件",report.Path),(countLabel,report.Items.ToString("N0")),("大小",Display.Size(report.Length)),
                ("报告 SHA-256",report.Sha256)),
            Body("回读一致指这份报告已完整写入。文件核对结果以报告内每一项的状态为准。")
        ],[("close","关闭"),("digest","复制报告摘要")]);
        if(answer=="digest"){Clipboard.SetText(report.Sha256);Toast("报告摘要已复制。");}
    }
    async Task ReviewInformation()
    {
        if(OverlayOpen || Review.Current is not { } v)return;
        if(Review.Independent is {} independent){await IndependentInformation(independent);return;}
        var t=v.Totals;
        var data=new List<UIElement>{
            Facts(("清单",Review.Filename),("清单格式",v.List.Label),
                ("清单指纹",v.List.Pinned?"与提供的摘要一致":"未与独立保存的摘要对照"),("SHA-256",v.List.Sha256),
                ("起始目录",v.Folder.Path),("卷 UUID",v.Catalog.Volume.Uuid.ToString()),
                ("卷版本",v.Catalog.Volume.Xid.ToString()),("快照",v.Catalog.Snapshot?.Name??"未选择"),
                ("核对方式",v.State==ReviewState.Preview?"仅预检目录":v.Repeated?"对照旧摘要并复读":"单次读取对照旧摘要")),
            Caption("核对明细"),
            Facts(("未找到路径",t.Missing.ToString("N0")),("不可直接读取",t.Unavailable.ToString("N0")),
                ("大小不同",t.SizeMismatch.ToString("N0")),("摘要不同",t.Mismatches.ToString("N0")),
                ("复读不一致",t.Unstable.ToString("N0")),("读取失败",t.ReadErrors.ToString("N0")),
                ("未核对内容",t.Pending.ToString("N0")),("摘要一致",t.Matches.ToString("N0"))),
            Body("大小带 * 的项目仅显示清单中的数值。缺失记录可能由目录不完整、名称变化或起始目录不匹配引起。"),
            Body("只核对清单中列出的文件正文。不会核对附加数据，也不判断清单之外的文件。")
        };
        if(v.List.ChangedNames>0)data.Insert(1,Body($"有 {v.List.ChangedNames:N0} 项的保存路径和原始路径不同，已按保存路径核对。"));
        if(t.Candidates>0)data.Insert(1,Body($"未找到路径的项目里有 {t.Candidates:N0} 条独立线索，约 {Display.Size(t.CandidateBytes)}。普通核对不会读取这些内容。"));
        if(v.Catalog.DetachedSummary.BudgetExceeded)data.Insert(1,Body("此卷超出独立线索的内存预算，本次未生成线索。"));
        if(v.StopReason!=null)data.Insert(0,Body(v.StopReason));
        if(v.Catalog.NeedsAttention)data.Insert(0,Body(Display.Risk(v.Catalog)));
        await Ask("清单信息","\uE946",data,[("close","关闭")],v.State==ReviewState.Stopped);
    }
    async Task InspectReference()
    {
        if(OverlayOpen || Review.Current is not { } v || Review.Selected is not { } item)return;
        if(Review.Highlighted is {} independent){await InspectIndependent(independent);return;}
        var file=item.File;
        var data=new List<UIElement>{
            Facts(("序号",item.Expected.Number.ToString()),("保存路径",item.Expected.Path),
                ("卷内路径",file?.Path??"未定位"),("核对结果",item.Label),
                ("清单大小",item.Expected.Length is long n?$"{n:N0} 字节":"未提供"),
                ("目录大小",file is {Kind:EntryKind.File}?$"{file.Length:N0} 字节":"未知")),
            Caption("清单 SHA-256"),ValueBox(item.Expected.Sha256)
        };
        if(item.First!=null){data.Add(Caption("本次读取"));data.Add(ValueBox(item.First));}
        if(item.Second!=null){data.Add(Caption("复读结果"));data.Add(ValueBox(item.Second));}
        if(item.Reason!=null)data.Insert(1,Body(item.Reason));
        if(item.Outcome==DigestOutcome.Mismatch)data.Add(Body("请核实来源版本和清单。摘要不同无法单独确定原因。"));
        bool locate=file?.Parent!=null && !v.Catalog.Faulted;
        var action=await Ask("逐项详情","\uE8A5",data,locate?[("close","关闭"),("locate","在目录中显示")]:[("close","关闭")],item.Issue);
        if(action=="locate" && file?.Parent is { } parent && !v.Catalog.Faulted)
        {
            CloseReview();await Go(parent);
            var selected=Listing.Items.OfType<FileRow>().FirstOrDefault(r=>r.Entry==file);
            if(selected!=null){Listing.SelectedItem=selected;Listing.ScrollIntoView(selected);Listing.Focus();}
        }
    }
}
