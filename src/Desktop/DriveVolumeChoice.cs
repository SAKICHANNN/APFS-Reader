using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Apfs.Reader;

namespace Apfs.Desktop;

internal sealed record HomeVolume(int Index,string Title,string Summary,string? Reason,string? Button=null)
{
    public bool Available=>Reason==null;
    public string ButtonLabel=>Available?Button??"打开":"不可用";
    public string Action=>Available?$"{ButtonLabel} {Title}，{Summary}":$"{Title}，{Reason}";
    public string Id=>"OpenVolume"+Index;
    internal static HomeVolume[] Describe(IReadOnlyList<ReadOnlyVolume> volumes)
    {
        var names=volumes.Select(v=>DriveCenter.Label(v.Name).Trim() is {Length:>0} name?name:"未命名").ToArray();
        var duplicates=names.GroupBy(s=>s.Normalize(),StringComparer.OrdinalIgnoreCase).Where(g=>g.Count()>1)
            .Select(g=>g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool manyPartitions=volumes.Select(v=>v.Partition).Distinct().Skip(1).Any();
        return volumes.Select((v,i)=>
        {
            string detail=v.Problem??$"{v.Files:N0} 个文件  ·  {v.Folders:N0} 个文件夹";
            if(manyPartitions)detail+="  ·  分区 "+v.Partition;
            if(duplicates.Contains(names[i].Normalize()))
                detail+=$"  ·  同名卷 {i+1}（标识末 {v.Volume.ToString("N")[^8..]}）";
            return new HomeVolume(i,names[i],detail,v.Problem);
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
        if(offers.Count<2)throw new IOException("未找到可打开的卷。请用「浏览与核对」查看。");
        return Dispatcher.InvokeAsync(()=>PresentVolumes(offers,cancel),
            DispatcherPriority.Normal,cancel).Task.Unwrap();
    }

    Task<int?> PresentVolumes(IReadOnlyList<ReadOnlyVolume> offers,CancellationToken cancel)=>
        PresentChoices(HomeVolume.Describe(offers),null,cancel);

    async Task<int?> PresentChoices(HomeVolume[] choices,string? reusePrompt,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if(selection!=null || !Everyday || running==null || closing)
            throw new IOException("窗口状态已变化。请重新选择硬盘。");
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
            VolumePrompt.Text=reusePrompt??(any?"这块磁盘分为几部分。请选择要查看的内容，原件保持只读。":
                "这些卷暂时都无法打开。请查看下方说明，点「取消」返回。");
            Say(reusePrompt!=null?"取消会保留当前连接。":any?"请按名称选择。取消后不会打开新的盘符。":"没有可打开的卷。",!any);
            Cancel.Focus();
            int? selected=await pending.Task.WaitAsync(cancel);
            cancel.ThrowIfCancellationRequested();
            if(selected is not int index || (uint)index>=(uint)choices.Length || !choices[index].Available)
                throw new IOException("还未确认要打开的卷，请重新选择。");
            Say(reusePrompt==null?"正在读取所选内容…":"正在重新核对盘符…");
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
