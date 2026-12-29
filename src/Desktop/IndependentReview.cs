using System.Windows;
using System.Windows.Controls;
using Apfs.Export;
using Apfs.Reader;
using Microsoft.Win32;
namespace Apfs.Desktop;

public partial class MainWindow
{
    async Task OpenIndependent()
    {
        if(OverlayOpen || Review.Current is not {} shown || Current!=shown.Catalog)return;
        if(Review.Independent is {State:ReviewState.Preview}){Review.ToggleShown();return;}
        if(shown.Catalog.Faulted)
        {
            if(Review.LastBatch is {} last)Review.ShowIndependent(last);
            return;
        }
        var plan=await Work("准备独立线索","正在提取通过筛选且有清单大小的记录。",(ct,_)=>
            Task.Run(()=>CandidateReview.Preview(shown,cancel:ct),ct));
        if(Review.Current==shown && Current==shown.Catalog)Review.ShowIndependent(plan);
    }

    async Task ReadIndependent(DigestReview shown)
    {
        var chosen=Review.Chosen();
        if(chosen.Length==0)return;
        var original=shown;
        if(!shown.List.Pinned)
        {
            var box=DigestInput("可信清单的 SHA-256","",out var input);
            var choice=Ask("确认清单指纹","\uE72E",[
                Body("独立记录缺少原目录项。请用先前单独保存的清单摘要确认这份清单，避免误用错误的路径、大小或摘要。"),
                Facts(("已加载的清单",Review.Filename),("条目数",shown.Rows.Count.ToString("N0"))),
                Caption("可信清单的 SHA-256"),box,
                Body("如果没有独立保存的摘要，可以保留预检结果。请勿直接用现在计算的值作为依据。")
            ],[("cancel","取消"),("confirm","核对指纹")],true);
            var verify=(Button)ModalButtons.Children[1];
            verify.IsEnabled=false;
            input.TextChanged+=(_,_)=>verify.IsEnabled=input.Text.Trim() is {Length:64} digest && digest.All(char.IsAsciiHexDigit);
            input.Focus();
            if(await choice!="confirm" || shown.Catalog.Faulted)return;
            shown=shown.ConfirmList(input.Text.Trim());
        }
        if(Review.Current!=original || Current!=shown.Catalog)return;
        var plan=CandidateReview.Preview(shown,chosen);
        var fields=new List<UIElement>{
            Body("原始目录项缺失。只核对选中记录的文件正文，不会修改源盘或补造原路径。"),
            Facts(("清单指纹","已与提供的摘要核对"),("全部线索",$"{shown.Totals.Candidates:N0} 项"),
                ("本次选中",$"{plan.Rows.Count:N0} 项"),("读取量",$"每遍 {Display.Size(plan.Bytes)}，共两遍"),
                ("清单目录",shown.Folder.Path)),
            Body("另存时，两次读取和目标回读都要与旧摘要相符。文件会以编号保存在独立批次，扩展属性不会导出。"),
            Body("设备出现异响或反复掉线时，请停止读取。")};
        if(Review.LastBatch!=null)fields.Add(Body("本次结果会替换窗口中的上批结果。已保存的批次和报告不会改变。"));
        string? answer=await Ask("核对选中的独立记录","\uE9D5",fields,
            [("cancel","取消"),("save","核对并另存…"),("read","仅核对")],true);
        if(answer is not ("save" or "read") || shown.Catalog.Faulted)return;
        string? destination=null;
        if(answer=="save")
        {
            var picker=new OpenFolderDialog{Title="选择独立批次的保存位置",Multiselect=false,AddToRecent=false};
            if(picker.ShowDialog(this)!=true)return;
            destination=picker.FolderName;
        }
        if(Review.Current==original && Current==shown.Catalog)await RunIndependent(plan,destination);
    }

    internal async Task RunIndependent(CandidateReview plan,string? destination)
    {
        if(OverlayOpen || Current!=plan.Reference.Catalog || Current.Faulted)return;
        var source=Reader?.Device?.DiskNumber;
        var result=await Work(destination==null?"独立核对文件正文":"独立核对并另存","正在确认来源状态和选择范围。",(ct,p)=>
            Task.Run(()=>plan.Run(destination,source,p,ct),ct));
        if(Current!=plan.Reference.Catalog)return;
        Review.ShowIndependent(result);
        if(result.Batch is {} saved)lastCopy=saved;
        if(destination!=null || result.State==ReviewState.Stopped)await IndependentInformation(result,destination!=null);
    }

    async Task IndependentInformation(CandidateReview view,bool requestedOutput=false)
    {
        var reference=view.Reference;
        var fields=new List<UIElement>{
            Body("独立记录来自有缺口的目录。正文相符仅说明读出的字节与清单相符，不能据此确认原路径、拍摄时间或附加数据。"),
            Facts(("清单",Review.Filename),("指纹",reference.List.Pinned?"与提供的摘要一致":"尚未与可信摘要核对"),
                ("起始目录",reference.Folder.Path),("卷版本",reference.Catalog.Volume.Xid.ToString()),
                ("原清单",$"{reference.Rows.Count:N0} 项"),("独立线索",$"{reference.Totals.Candidates:N0} 项"),
                ("本次范围",$"{view.Rows.Count:N0} 项，每遍 {Display.Size(view.Bytes)}")),
            Facts(("正文相符",$"{view.Matches:N0} 项，{Display.Size(view.MatchingBytes)}"),
                ("与清单不同",$"{view.Mismatches:N0} 项"),("异常",$"{view.Errors:N0} 项"),("未完成",$"{view.Pending:N0} 项"))};
        if(view.StopReason!=null)fields.Insert(0,Body(view.StopReason));
        if(view.Batch is {} saved)
        {
            fields.Insert(0,Facts(("已另存",$"{saved.Verified:N0} 项，{Display.Size(saved.VerifiedBytes)}"),
                ("独立批次",saved.Folder),("记录 SHA-256",saved.ManifestSha256)));
            fields.Add(Body("可在首页选择“复核副本”检查独立批次。请另外保存记录的 SHA-256。"));
        }
        else if(requestedOutput)fields.Insert(0,Body("本批没有发布副本。"));
        var answer=await Ask(view.Batch==null?"独立核对范围":"独立批次结果","\uE946",fields,
            view.Batch==null?[("close","关闭")]:[("close","关闭"),("open","打开批次目录")],!view.AllMatched);
        if(answer=="open" && view.Batch!=null)OpenFolder(view.Batch.Folder);
    }

    async Task InspectIndependent(CandidateRow row)
    {
        var data=new List<UIElement>{
            Facts(("清单编号",row.Expected.Number.ToString()),("清单路径",row.Expected.Path),
                ("对象编号",row.Id.ToString()),("记录大小",$"{row.Length:N0} 字节"),("独立核对",row.Label),
                ("目录项","仍未定位")),
            Caption("清单 SHA-256"),ValueBox(row.Expected.Sha256)};
        if(row.Reason!=null)data.Insert(0,Body(row.Reason));
        if(row.First!=null){data.Add(Caption("首次读取"));data.Add(ValueBox(row.First));}
        if(row.Second!=null){data.Add(Caption("第二次读取"));data.Add(ValueBox(row.Second));}
        if(row.Readback!=null){data.Add(Caption("目标回读"));data.Add(ValueBox(row.Readback));}
        if(row.SavedName!=null)data.Add(Facts(("批次内文件","文件\\"+row.SavedName)));
        if(row.State==CandidateState.Pending)data.Add(Body("仅凭名称和大小无法判断内容。核对时会使用旧清单的摘要。"));
        await Ask("独立记录详情","\uE8A5",data,[("close","关闭")],row.State!=CandidateState.Match);
    }
}
