using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace Apfs.Desktop;

public partial class MainWindow
{
    Task<string?>? pairQuestion;
    void DismissStalePair()
    {
        if(question!=null && question.Task==pairQuestion)Answer(null);
    }
    static string PairDescription(VersionComparison pair)
    {
        List<string> messages=[];
        if(pair.Reference.Historical || pair.Current.Historical)
            messages.Add("历史检查点的数据块可能已被复用，请另行核对原件。");
        if((pair.Reference.Protection??pair.Current.Protection) is {} guard)
            messages.Add($"已拦截与较新索引或管理区重叠的 {guard.BlockedStreams:N0} 个数据流。");
        if(pair.Reference.Partial || pair.Current.Partial)messages.Add("目录或分配信息有缺口，部分项目可能不可读。");
        else if(pair.Diff.Totals.WithWarnings>0)messages.Add($"有 {pair.Diff.Totals.WithWarnings:N0} 条路径含风险提醒。");
        if(pair.CurrentStats.PathsToReview>0)messages.Add("当前版  "+Display.IdentitySummary(pair.CurrentStats));
        if(pair.ReferenceStats.PathsToReview>0)messages.Add("对照版  "+Display.IdentitySummary(pair.ReferenceStats));
        if(messages.Count==0)messages.Add("两个盘都只读，正文是否相同需单独核对。");
        return string.Join("",messages);
    }

    void UpdatePairButton(Session session,bool failed,bool mounted)
    {
        var button=Differences.PairButton;
        var m=session.Mount;
        bool both=m is {Ready:true,Reference:not null} && m.Comparison==Differences.Current;
        button.IsEnabled=!failed && (both || !mounted && MountRuntime.Version!=null);
        button.Content=both?$"双盘 {m!.Letter}: / {m.Reference!.Letter}:…":"并排挂载…";
        button.ToolTip=failed?"已停止读取":both?"打开资源管理器、查看两侧读取量或一起卸载":
            mounted?"请先卸载当前单盘，再同时挂载两个版本":MountRuntime.Version==null?
            "需要安装 WinFsp，用本窗口对照和复核不受影响":"用两个只读盘符同时查看这两个版本";
        if(!both || failed)return;
        Differences.Hint.Text=$"当前 {m!.Letter}:    对照 {m.Reference!.Letter}:    两盘一起卸载。"+PairDescription(m.Comparison!);
        Differences.Hint.ToolTip=Differences.Hint.Text;
        Differences.StateTitle.Text="双盘只读";
    }

    async Task MountPair()
    {
        if(OverlayOpen || Reader is not {Failed:false} session || Differences.Current is not {} pair)return;
        if(session.Mount!=null)
        {
            if(session.Mount is {Ready:true,Reference:not null} existing && existing.Comparison==pair)
                await ManagePair(existing);
            return;
        }
        var free=DriveLetters.Choices().Select(c=>c+":").ToArray();
        if(free.Length<2)
        {
            await Ask("需要两个空闲盘符","\uE946",[Body("请腾出两个可用盘符后重试。也可以返回目录，只挂载一个版本。")]);
            return;
        }
        var preferred=LetterChoice.SelectedItem as string;
        ComboBox Choose(string name,string label,int index)
        {
            var picker=new ComboBox{Name=name,ItemsSource=free,SelectedIndex=index,Width=84,VerticalAlignment=VerticalAlignment.Center};
            AutomationProperties.SetName(picker,label);
            return picker;
        }
        int first=Math.Max(0,Array.IndexOf(free,preferred));
        var left=Choose("CurrentLetter","当前版盘符",first);
        var right=Choose("ReferenceLetter","对照版盘符",first==0?1:0);
        Border DriveChoice(string label,VersionPoint view,ComboBox picker,bool current)
        {
            var row=new DockPanel();
            DockPanel.SetDock(picker,Dock.Right);
            row.Children.Add(picker);
            var detail=new StackPanel{Margin=new(0,0,12,0)};
            detail.Children.Add(new TextBlock{Text=label,Foreground=Brush(current?"#1C55AB":"#6142A3"),
                FontWeight=FontWeights.SemiBold,FontSize=13});
            var value=new TextBlock{Text=view.Label,TextWrapping=TextWrapping.Wrap,Margin=new(0,3,0,0),
                FontSize=15,FontWeight=FontWeights.Medium,Foreground=Brush("#1E324E")};
            if(view.Snapshot!=null)value.ToolTip="检查点 "+view.Checkpoint+" · "+view.SnapshotName;
            detail.Children.Add(value);
            row.Children.Add(detail);
            return new Border{Child=row,CornerRadius=new(9),Padding=new(15,11,15,11),
                Background=Brush(current?"#F0F6FF":"#F6F3FD"),Margin=new(0,2,0,7)};
        }
        var status=Body("");
        var streams=ResourceOption(true);
        var decision=Ask("并排挂载两个版本",pair.Limited?"\uE7BA":"\uE8CE",[
            Body(PairDescription(pair)),DriveChoice("当前版",pair.Current,left,true),
            DriveChoice("对照版",pair.Reference,right,false),status,streams,Body(ForkNote)],
            [("cancel","取消"),("mount","挂载两个只读盘")],pair.Limited);
        pairQuestion=decision;
        var submit=ModalButtons.Children.OfType<Button>().Last();
        void Validate(object? sender,SelectionChangedEventArgs? e)
        {
            bool valid=left.SelectedIndex>=0 && right.SelectedIndex>=0 && left.SelectedIndex!=right.SelectedIndex;
            submit.IsEnabled=valid && !session.Failed;
            status.Text=!valid?"两个版本需要不同的盘符。":"两盘共享同一来源。任一盘停止时，另一个也会卸载。";
            status.Foreground=Brush(valid?"#526883":"#9E490E");
        }
        left.SelectionChanged+=Validate;right.SelectionChanged+=Validate;
        Validate(null,null);
        if(await decision!="mount" || closed || Reader!=session || session.Failed || Differences.Current!=pair ||
            left.SelectedItem is not string a || right.SelectedItem is not string b)return;
        bool resources=streams.IsChecked==true;
        MountedVolumes group;
        try
        {
            group=await Work("正在挂载 "+a+" 和 "+b,"正在分别核对两个盘符、来源和只读属性。任一步失败都将撤回本次挂载。",
                (_,_)=>Task.Run(()=>session.AttachBoth(pair,a[0],b[0],true,resources)),false);
        }
        finally{UpdateMount();}
        if(Reader==session && session.Mount==group && group.Ready)await ManagePair(group);
    }

    async Task ManagePair(MountedVolumes group)
    {
        if(Reader?.Mount!=group || group is not {Ready:true,Reference:{} reference,Comparison:{} pair})return;
        static string Stats(DriveMount drive)=>$"{Display.Size(drive.Counters.BytesRead)} 已读，拒读 {drive.Counters.DeniedDataRequests:N0} 次，异常 {drive.Counters.Errors:N0} 次";
        var decision=Ask("双盘已只读挂载","\uE8CE",[
            Facts(("当前版 "+group.Letter+":",pair.Current.Label),("当前读取",Stats(group.Current)),
                ("对照版 "+reference.Letter+":",pair.Reference.Label),("对照读取",Stats(reference))),
            Body(PairDescription(pair)),Body(StreamSummary(group)),Body("选择盘符即可在资源管理器中打开。两个盘符会一起卸载。")],
            [("back","返回"),("stop","卸载双盘…"),("other","打开 "+reference.Letter+":"),("main","打开 "+group.Letter+":")]);
        pairQuestion=decision;
        string? action=await decision;
        if(Reader?.Mount!=group || !group.Ready || closed)return;
        if(action=="stop"){await AskToDetach(group);return;}
        if(action is not ("main" or "other"))return;
        await Task.Run(group.Check);
        if(Reader?.Mount==group && group.Ready)OpenFolder(action=="main"?group.Root:reference.Root);
    }

    Task RevealReference(MountedVolumes mount,VersionComparison pair,string path)
    {
        var session=Reader;
        bool Active()=>!closed && !closing && !OverlayOpen && Reader==session && session?.Failed==false &&
            session.Mount==mount && mount.Ready && Differences.Current==pair &&
            !Review.IsVisible && !Local.IsVisible && !Differences.IsVisible && !Offline.IsVisible;
        return addressQuery.Run(Address,ct=>
        {
            var hit=AddressQuery.Resolve(path,mode=>pair.FindReferenceEntry(path,mode,ct),e=>e.Path,ct);
            VersionRow? row=null;
            if(hit.Item?.Parent!=null)
            {
                int n=0;
                foreach(var candidate in pair.Diff.Rows)
                {
                    if((n++&255)==0)ct.ThrowIfCancellationRequested();
                    if(candidate.Reference==hit.Item){row=candidate;break;}
                }
            }
            ct.ThrowIfCancellationRequested();
            if(hit.Item!=null)mount.Check();
            return (hit,row);
        },Active,async result=>
        {
            var (hit,row)=result;
            if(hit.Item==null || (hit.Item.Parent!=null && row==null))
            {Address.SelectAll();Toast(hit.Problem??"对照版中找不到这个路径。");return;}
            ShowDifferences();
            Differences.SelectReference(row);
            var task=Differences.PendingFilter;
            await task;
            if(closed || Reader?.Mount!=mount || !mount.Ready || Differences.Current!=pair ||
                !Differences.IsVisible || Differences.PendingFilter!=task || OverlayOpen)return;
            if(hit.Ambiguous)Toast(AddressQuery.Notice);
            if(row!=null && Differences.Selected==row)Differences.Entries.Focus();
        },Toast,lifetime.Token);
    }
}
