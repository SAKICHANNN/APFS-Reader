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
        Title=Heading.Text=SetupText.NewLocal;
        Intro.Text=SetupText.LocalHint;
        DestinationLabel.Text=SetupText.SaveLocation;
        DestinationHint.Text=SetupText.NewDestination;
        LabelCaption.Text=SetupText.DriveName;
        LabelInput.Text=SetupText.MyFilesLabel;
        LetterCaption.Text=SetupText.ShownAs;
        SpaceCaption.Text=SetupText.UsableSpace;
        AutomationProperties.SetName(Capacity,SpaceCaption.Text);
        AutomationProperties.SetName(FullPath,DestinationLabel.Text);
        AutomationProperties.SetName(LabelInput,LabelCaption.Text);
        AutomationProperties.SetName(Letters,SetupText.LetterHint);
        RetainFiles.Visibility=Visibility.Collapsed;
        ExtraFiles.Visibility=SuggestSize.Visibility=Visibility.Visible;
        PriorTitle.Text=SetupText.PreviousDrive;
        PriorGuide.Text=SetupText.PreviousHint;
        ChoosePrevious.Content=SetupText.SelectFile;
        AutomationProperties.SetName(Original,SetupText.PreviousDrive);
        ReceiptTitle.Text=SetupText.EditReceipt;
        HashBox.Visibility=Visibility.Collapsed;
        OriginalHash.IsReadOnly=true;
        ChooseReceipt.Content=SetupText.ChooseReceipt;
        ChooseReceipt.ToolTip=SetupText.ReceiptGuide;
        SaveAdviceTitle.Text=SetupText.NoReceipt;
        SaveAdvice.Text=SetupText.NoReceiptHint;
        RetainTitle.Text=SetupText.KeepBoth;
        Limitations.Text=SetupText.FinishGuide;
        ConsentText.Text=SetupText.KeepOriginal;
        AutomationProperties.SetName(Confirm,ConsentText.Text);
        Apply.Content=SetupText.CreateOpen;
    }

    string? SimpleCopy()
    {
        // Editing here always creates an independent copy. It never reuses
        // a volume identity or silently switches to the history workflow.
        HistoryChoice.Visibility=KeyPanel.Visibility=Visibility.Collapsed;
        KeepHistory.IsEnabled=false;
        SpaceCaption.Text=SetupText.TotalSpace;
        Heading.Text=SetupText.SaveVersion;
        Intro.Text=SetupText.CurrentOnly;
        Apply.Content=SetupText.OpenVersion;
        return KeepHistory.IsChecked==true || HistoryKey.Text.Length!=0?
            SetupText.ModeChanged:null;
    }

    void ExtraFilesClick(object sender,RoutedEventArgs e)
    {
        if(!simple || checking || closed)return;
        bool opening=RetainFiles.Visibility!=Visibility.Visible;
        RetainFiles.Visibility=opening?Visibility.Visible:Visibility.Collapsed;
        ExtraFiles.Content=opening?SetupText.HidePaths:SetupText.ShowPaths;
        if(opening)RetainFiles.BringIntoView();
    }

    string SpaceSummary(SizeChoice? size)
    {
        if(size==null)return SetupText.SelectSpace;
        string needed=Space(RequiredSpace(size.MiB),true);
        string budget=ResumePlan is {} plan?
            SetupText.SpaceLeft(Space(plan.RemainingBytes))+SetupText.StorageBudget(needed):
            SetupText.NewBudget(needed);
        return budget+
            (size.MiB is 4096 or 16384?SetupText.FolderHint:"");
    }
}
