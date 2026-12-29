using System.Windows;
using System.Windows.Controls;
using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class MainWindow
{
    readonly string[] Types=[VolumeText.AllTypes,VolumeText.Photos,VolumeText.Video,VolumeText.Audio,VolumeText.Documents,VolumeText.Folders,VolumeText.Unreadable,VolumeText.Renamed,VolumeText.Gaps,VolumeText.Paths,VolumeText.Links,VolumeText.Identity];
    string[]? conflictTypes;
    string[] WithConflicts=>conflictTypes??=[.. Types,VolumeText.Conflicts];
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
            title.Text=VolumeText.CannotVerify;
            hint.Text=plan?.Unavailable??VolumeText.MapMissing;
            action.Visibility=Visibility.Collapsed;
            return;
        }
        var prior=catalog.SpaceReview;
        bool conflicts=prior is {BlockedFiles:>0} or {BlockedAttributes:>0};
        bool mounted=s.Mount?.IsMounted==true;
        if(prior==null && plan.CanTryWithinBudget)
        {
            title.Text=VolumeText.BoundedCheck;
            hint.Text=VolumeText.BudgetInfo;
            action.Content=VolumeText.Bounded;
        }
        else if(prior==null)
        {
            title.Text=VolumeText.NotChecked;
            hint.Text=VolumeText.ExtraRead(Display.Size(plan.MaximumBytes));
        }
        else
        {
            title.Text=prior.Consistent?VolumeText.MapPassed:prior.Complete?VolumeText.MapFailed:VolumeText.CheckIncomplete;
            title.Foreground=Brush(prior.Consistent?"#047861":"#945113");
            hint.Text=prior.Failure??(prior.FreeIndexBlocks>0?
                VolumeText.FreeBlocks(prior.FreeIndexBlocks)+(prior.BlockedStreams>0?VolumeText.ExtraBlocked(prior.BlockedStreams):""):
                prior.BlockedStreams>0?VolumeText.Blocked(prior.BlockedStreams):
                VolumeText.Compared(prior.ComparedStreams));
            action.Content=conflicts?VolumeText.SeeConflict:plan.CanTryWithinBudget?VolumeText.Bounded:VolumeText.Recheck;
        }
        if(s.Failed || mounted && !conflicts)
        {
            if(!s.Failed)hint.Text=VolumeText.EjectBeforeCheck;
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
            Facts((VolumeText.Volume,cat.Volume.Name),(VolumeText.Checkpoint,cat.Space.Checkpoint.ToString()),
                  (VolumeText.Coverage,VolumeText.Chunks(plan.Chunks)),(VolumeText.Limit,trial?"512 MiB":Display.Size(plan.MaximumBytes))),
            Body(VolumeText.MapScope),
            Body(VolumeText.MapAction)
        };
        if(trial)
            fields.Insert(1,Body(VolumeText.Maximum(Display.Size(plan.MaximumBytes))+
                VolumeText.BudgetPolicy));
        if(cat.Snapshot!=null || cat.Historical)
            fields.Add(Body(VolumeText.CheckpointScope));
        if(Review.Current!=null)
            fields.Add(Body(VolumeText.MapClose));
        if(Differences.Current!=null)
            fields.Add(Body(VolumeText.SaveComparison));
        if(Local.Current!=null)fields.Add(Body(VolumeText.SaveLocal));
        if(await Ask(trial?VolumeText.CheckLimited:VolumeText.Check,"\uE9D5",fields,[("cancel",VolumeText.Cancel),("start",VolumeText.Begin)])!="start" ||
            closed || Reader!=s || s.Failed || s.Catalog!=cat || s.Mount!=null)return;
        SpaceReview review;
        try
        {
            review=await Work(VolumeText.Checking,VolumeText.CheckMetadata,
                (ct,updates)=>Task.Run(()=>trial?s.CheckSpaceWithinBudget(ct,updates):s.CheckSpace(ct,updates),ct));
        }
        catch(SpaceBudgetExceededException e)when(trial)
        {
            if(closed || Reader!=s || s.Failed || s.Catalog!=cat)return;
            await Ask(VolumeText.LimitReached,"\uE946",[
                Facts((VolumeText.Limit,"512 MiB"),(VolumeText.Required,Display.Size(e.RequiredBytes)),(VolumeText.ReadAmount,Display.Size(e.MetadataBytes))),
                Body(VolumeText.OverBudget),
                Body(VolumeText.ContinueBrowse)]);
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
