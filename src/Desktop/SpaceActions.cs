using System.Windows;
using System.Windows.Controls;
using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class MainWindow
{
    static readonly string[] Types=["全部类型","照片与 RAW","视频","音频","文档","文件夹","不可读项","名称已转换","目录有缺口","多个路径","链接数不同","名称与归属"];
    static readonly string[] WithConflicts=[.. Types,"分配冲突"];
    void ApplyTypes(Catalog c)
    {
        var list=c.SpaceReview is {BlockedFiles:>0} or {BlockedAttributes:>0} ||
            c.IndexProtection is {BlockedFiles:>0} or {BlockedAttributes:>0}?WithConflicts:Types;
        if(ReferenceEquals(TypeFilter.ItemsSource,list))return;
        int prior=Math.Max(0,TypeFilter.SelectedIndex);
        suppress=true;
        TypeFilter.ItemsSource=list;
        TypeFilter.SelectedIndex=prior<list.Length?prior:0;
        suppress=false;
    }

    void ShowSpaceAction(Session s,VolumePanel pane,Catalog catalog)
    {
        var action=pane.CheckButton;
        var title=pane.CheckTitle;
        var hint=pane.CheckDetail;
        var plan=catalog.Space?.Plan;
        if(plan is not ({Supported:true} or {CanTryWithinBudget:true}))
        {
            title.Text="无法核对分配表";
            hint.Text=plan?.Unavailable??"未找到此检查点的分配表。";
            action.Visibility=Visibility.Collapsed;
            return;
        }
        var prior=catalog.SpaceReview;
        bool conflicts=prior is {BlockedFiles:>0} or {BlockedAttributes:>0};
        bool mounted=s.Mount?.IsMounted==true;
        if(prior==null && plan.CanTryWithinBudget)
        {
            title.Text="可限额核对分配表";
            hint.Text="先计算所需位图。管理数据超过 512 MiB 时停止。";
            action.Content="限额核对…";
        }
        else if(prior==null)
        {
            title.Text="分配表尚未核对";
            hint.Text=$"最多额外读取 {Display.Size(plan.MaximumBytes)} 管理数据";
        }
        else
        {
            title.Text=prior.Consistent?"分配记录相符":prior.Complete?"分配记录存在差异":"核对未完成";
            title.Foreground=Brush(prior.Consistent?"#047861":"#945113");
            hint.Text=prior.Failure??(prior.FreeIndexBlocks>0?
                $"索引引用的 {prior.FreeIndexBlocks:N0} 个块标为空闲"+(prior.BlockedStreams>0?$"，另有 {prior.BlockedStreams:N0} 个数据流已拦截":""):
                prior.BlockedStreams>0?$"已拦截 {prior.BlockedStreams:N0} 个有冲突的数据流":
                $"已对照 {prior.ComparedStreams:N0} 个数据流，未核对文件内容");
            action.Content=conflicts?"查看冲突项":plan.CanTryWithinBudget?"限额核对…":"再次核对…";
        }
        if(s.Failed || mounted && !conflicts)
        {
            if(!s.Failed)hint.Text="请先卸载本程序的盘符，再核对分配表。";
            action.Visibility=Visibility.Collapsed;
            return;
        }
        action.Click+=(_,_)=>Answer(conflicts?"conflicts":"check");
    }

    async Task ReviewAllocation(Session s)
    {
        if(s.Catalog is not {} cat || cat.Space?.Plan is not {} plan ||
            !plan.Supported && !plan.CanTryWithinBudget)return;
        bool trial=plan.CanTryWithinBudget;
        var fields=new List<UIElement>
        {
            Facts(("卷",cat.Volume.Name),("检查点",cat.Space.Checkpoint.ToString()),
                  ("范围",$"{plan.Chunks:N0} 个块组"),("管理数据上限",trial?"512 MiB":Display.Size(plan.MaximumBytes))),
            Body("将只读核对容器空闲量、索引引用的块、本卷文件区段和来源稳定性。文件内容需另行核对。"),
            Body("若位图把文件使用的块标为空闲，本次视图将停止提供相应数据流。换卷或重新打开来源后需重新核对。")
        };
        if(trial)
            fields.Insert(1,Body($"若每个块组都有位图，核对需读取 {Display.Size(plan.MaximumBytes)}。"+
                "先核对索引，按实际位图数量计算。若合计超过 512 MiB，将在读取块组位图前停止，保留当前结果。"));
        if(cat.Snapshot!=null || cat.Historical)
            fields.Add(Body("此处以所选容器检查点为准，不能据此确认历史文件仍为原来的内容。"));
        if(Review.Current!=null)
            fields.Add(Body("如分配表未通过核对，当前清单结果会关闭。已另存的报告不受影响。"));
        if(Differences.Current!=null)
            fields.Add(Body("重新核对分配表后需重新进行版本对照。若要保留本次对照记录，请先保存报告。"));
        if(Local.Current!=null)fields.Add(Body("分配表核对后会关闭本地副本核对结果，请先保存需要的报告。"));
        if(await Ask(trial?"限额核对分配表":"核对分配表","\uE9D5",fields,[("cancel","取消"),("start","开始核对")])!="start" ||
            closed || Reader!=s || s.Failed || s.Catalog!=cat || s.Mount!=null)return;
        SpaceReview review;
        try
        {
            review=await Work("正在核对分配表","核对检查点与管理区域",
                (ct,updates)=>Task.Run(()=>trial?s.CheckSpaceWithinBudget(ct,updates):s.CheckSpace(ct,updates),ct));
        }
        catch(SpaceBudgetExceededException e)when(trial)
        {
            if(closed || Reader!=s || s.Failed || s.Catalog!=cat)return;
            await Ask("已达核对上限","\uE946",[
                Facts(("管理数据上限","512 MiB"),("所需总量",Display.Size(e.RequiredBytes)),("实际读取",Display.Size(e.MetadataBytes))),
                Body("已在读取块组位图前停止。此次没有得出分配表核对结果，原有读取限制保持不变。"),
                Body("可以继续浏览。判断文件内容是否完整，请用可信的原件或摘要核对。")]);
            return;
        }
        if(closed || Reader!=s || s.Failed)return;
        if(!review.Consistent)CloseReview(true);
        CloseLocal(true);
        CloseDifferences(true);
        ApplyTypes(cat);
        UpdateMount();
        await RelistAsync();
    }
}
