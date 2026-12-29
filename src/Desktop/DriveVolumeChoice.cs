using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Apfs.Reader;

namespace Apfs.Desktop;

internal sealed record HomeVolume(int Index,string Title,string Summary,string? Reason,string? Button=null)
{
    public bool Available=>Reason==null;
    public string ButtonLabel=>Available?Button??DriveText.Open:DriveText.Unavailable;
    public string Action=>Available?DriveText.SourceAction(ButtonLabel,Title,Summary):DriveText.VolumeAction(Title,Reason);
    public string Id=>"OpenVolume"+Index;
    internal static HomeVolume[] Describe(IReadOnlyList<ReadOnlyVolume> volumes)
    {
        var names=volumes.Select(v=>DriveCenter.Label(v.Name).Trim() is {Length:>0} name?name:DriveText.Untitled).ToArray();
        var duplicates=names.GroupBy(s=>s.Normalize(),StringComparer.OrdinalIgnoreCase).Where(g=>g.Count()>1)
            .Select(g=>g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool manyPartitions=volumes.Select(v=>v.Partition).Distinct().Skip(1).Any();
        return volumes.Select((v,i)=>
        {
            var problem=DriveText.Restriction(v);
            string detail=problem??DriveText.Counts(v.Files,v.Folders);
            if(manyPartitions)detail+=DriveText.PartitionSuffix+v.Partition;
            if(duplicates.Contains(names[i].Normalize()))
                detail+=DriveText.DuplicateName(i+1,v.Volume.ToString("N")[^8..]);
            return new HomeVolume(i,names[i],detail,problem);
        }).ToArray();
    }
}

public partial class DriveCenter
{
    TaskCompletionSource<int?>? selection;

    // The callback normally arrives on an IPC pool thread. No message pump,
    // second physical open or default consent is needed while it is pending.
    internal Task<int?> ChooseVolume(IReadOnlyList<ReadOnlyVolume> offers,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if(offers.Count==1)return Task.FromResult<int?>(0);
        if(offers.Count<2)throw new IOException(DriveText.NoVolumes);
        return Dispatcher.InvokeAsync(()=>PresentVolumes(offers,cancel),
            DispatcherPriority.Normal,cancel).Task.Unwrap();
    }

    Task<int?> PresentVolumes(IReadOnlyList<ReadOnlyVolume> offers,CancellationToken cancel)=>
        PresentChoices(HomeVolume.Describe(offers),null,cancel);

    async Task<int?> PresentChoices(HomeVolume[] choices,string? reusePrompt,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if(selection!=null || !Everyday || running==null || closing)
            throw new IOException(DriveText.WindowChanged);
        var pending=new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        selection=pending;
        try
        {
            VolumeRows.ItemsSource=choices;
            Scroll.Visibility=Visibility.Collapsed;
            Volumes.Visibility=Visibility.Visible;
            Busy.Visibility=Visibility.Collapsed;
            Volumes.ScrollToTop();
            bool any=choices.Any(c=>c.Available);
            VolumePrompt.Text=reusePrompt??(any?DriveText.PickVolume:
                DriveText.VolumeBlocked);
            Say(reusePrompt!=null?DriveText.CancelNote:any?DriveText.VolumeNote:DriveText.NoEligible,!any);
            Cancel.Focus();
            int? selected=await pending.Task.WaitAsync(cancel);
            cancel.ThrowIfCancellationRequested();
            if(selected is not int index || (uint)index>=(uint)choices.Length || !choices[index].Available)
                throw new IOException(DriveText.ConfirmSelection);
            Say(reusePrompt==null?DriveText.ReadingVolume:DriveText.RecheckLetters);
            return index;
        }
        finally
        {
            selection=null;
            Volumes.Visibility=Visibility.Collapsed;
            VolumeRows.ItemsSource=null;
            Scroll.Visibility=Visibility.Visible;
            if(running!=null)Busy.Visibility=Visibility.Visible;
        }
    }

    void ChooseVolumeClick(object sender,RoutedEventArgs e)
    {
        if(sender is Button{DataContext:HomeVolume row})
        {
            // Ignore a button retained from a previous list or double click.
            if(selection==null || !row.Available || (uint)row.Index>=(uint)VolumeRows.Items.Count ||
                !ReferenceEquals(row,VolumeRows.Items[row.Index]))return;
            selection.TrySetResult(row.Index);
        }
    }
}
