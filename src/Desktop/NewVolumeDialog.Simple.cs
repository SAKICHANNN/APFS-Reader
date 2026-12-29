using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class NewVolumeDialog
{
    // Both entrances use the same selection, file preflight, explicit
    // confirmation and drive worker. Only the labels and defaults differ.
    readonly bool simple;

    static string Space(long bytes,bool required=false)
    {
        // Match binary Windows capacity units. Round available space down,
        // and the local free space requirement up, never the reverse.
        long scale=bytes>=1L<<30?1L<<30:bytes>=1L<<20?1L<<20:1024;
        string unit=scale==(1L<<30)?"GB":scale==(1L<<20)?"MB":"KB";
        decimal value=100m*bytes/scale;
        return $"{(required?decimal.Ceiling(value):decimal.Floor(value))/100m:0.##} {unit}";
    }

    void SimpleLabels()
    {
        Title=Heading.Text="新建本机盘";
        Intro.Text="像用普通硬盘一样保存文件。所有改动都留在这台电脑上。";
        DestinationLabel.Text="保存位置";
        DestinationHint.Text="选择电脑上的新文件。不会覆盖已有文件。";
        LabelCaption.Text="磁盘名称";
        LabelInput.Text="我的文件";
        LetterCaption.Text="显示为";
        SpaceCaption.Text="文件可用空间";
        AutomationProperties.SetName(Capacity,SpaceCaption.Text);
        AutomationProperties.SetName(FullPath,DestinationLabel.Text);
        AutomationProperties.SetName(LabelInput,LabelCaption.Text);
        AutomationProperties.SetName(Letters,"已自动选择空闲盘符，也可自行更改");
        RetainFiles.Visibility=Visibility.Collapsed;
        ExtraFiles.Visibility=Visibility.Visible;
        PriorTitle.Text="上次保存的磁盘文件";
        PriorGuide.Text="选择用本程序保存的磁盘文件。上次保存在这个窗口中的版本可直接核对。";
        ChoosePrevious.Content="选择文件";
        AutomationProperties.SetName(Original,"上次保存的磁盘文件");
        ReceiptTitle.Text="编辑凭证";
        HashBox.Visibility=Visibility.Collapsed;
        OriginalHash.IsReadOnly=true;
        ChooseReceipt.Content="选择凭证";
        ChooseReceipt.ToolTip="选择自己上次另存的 .apfsreceipt 文件。";
        SaveAdviceTitle.Text="没有凭证也能查看文件";
        SaveAdvice.Text="返回首页点「打开镜像」，即可查看和复制文件。请只使用上次亲自保存的凭证。";
        RetainTitle.Text="请保留这两个辅助文件";
        Limitations.Text="编辑完请关闭文件，点「卸载并保存」。请保留同目录的两个辅助文件。磁盘文件里可能仍有删除前的内容。";
        ConsentText.Text="我会保留原件，不在这里存放唯一副本。";
        AutomationProperties.SetName(Confirm,ConsentText.Text);
        Apply.Content="创建并打开";
    }

    string? SimpleCopy()
    {
        // Editing here always creates an independent copy. It never reuses
        // a volume identity or silently switches to the history workflow.
        HistoryChoice.Visibility=KeyPanel.Visibility=Visibility.Collapsed;
        KeepHistory.IsEnabled=false;
        SpaceCaption.Text="总文件空间";
        Heading.Text="另存新版本";
        Intro.Text="仅复制当前文件和文件夹。旧版和它的历史记录留在原文件中。";
        Apply.Content="打开新版本";
        return KeepHistory.IsChecked==true || HistoryKey.Text.Length!=0?
            "所选编辑方式已改变，请重新选择磁盘文件。":null;
    }

    void ExtraFilesClick(object sender,RoutedEventArgs e)
    {
        if(!simple || checking || closed)return;
        bool opening=RetainFiles.Visibility!=Visibility.Visible;
        RetainFiles.Visibility=opening?Visibility.Visible:Visibility.Collapsed;
        ExtraFiles.Content=opening?"收起辅助文件路径":"查看辅助文件路径";
        if(opening)RetainFiles.BringIntoView();
    }

    string SpaceSummary(SizeChoice? size)
    {
        if(size==null)return "请选择需要的文件空间。";
        string needed=Space(RequiredSpace(size.MiB),true);
        string remaining=ResumePlan is {} plan?$"还可放约 {Space(plan.RemainingBytes)} 的文件。":"";
        return remaining+$"电脑至少需要 {needed} 可用空间。文件越多、修改越频繁，占用越大。"+
            (size.MiB is 4096 or 16384?" 请选择未启用压缩或加密的文件夹。":"");
    }
}
