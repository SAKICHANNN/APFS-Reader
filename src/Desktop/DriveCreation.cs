using System.Windows;
using Apfs.Reader;

namespace Apfs.Desktop;

// Only creation choices live for the duration of this interaction.
// Location fields are kept separate and never inferred across formats.
internal sealed record DriveDraft(string Label,LocalCopyEstimate? Files);

public partial class DriveCenter
{
    internal (LocalDrivePlan? Local,NewVolumeDialog? Image) ChooseNewDrive(Func<Window,bool?> show)
    {
        bool home=Everyday;
        DriveDraft? draft=null;
        string workspace="",image="";
        bool Available()=>home==Everyday && !closing && running==null && pendingRecovery==null;
        while(Available())
        {
            if(home)
            {
                var local=LocalDialog(false);
                if(draft!=null)local.RestoreCreation(workspace,draft);
                if(show(local)!=true || !Available())return default;
                if(!local.FixedImage)return local.Plan is {Create:true} plan?(plan,null):default;
                workspace=local.FullPath.Text;
                draft=local.Choices;
            }
            var fixedSize=new NewVolumeDialog(home?null:SelectedLetter(),NativeVolumes.CapacityBytes,
                NativeVolumes.Preview,unverified,simple:home){Owner=this};
            if(draft!=null)fixedSize.OfferGrowingDrive(image,draft);
            bool accepted=show(fixedSize)==true;
            if(!Available())return default;
            if(accepted)
                return !fixedSize.UseGrowing && fixedSize.Destination.Length!=0?(null,fixedSize):default;
            if(!home || !fixedSize.UseGrowing)return default;
            image=fixedSize.FullPath.Text;
            draft=fixedSize.Choices;
        }
        return default;
    }
}

public partial class LocalDriveDialog
{
    internal DriveDraft Choices=>new(LabelInput.Text,batch);

    internal void RestoreCreation(string workspace,DriveDraft draft)
    {
        if(!MayMeasure || IsLoaded)throw new InvalidOperationException();
        LabelInput.Text=draft.Label;
        FullPath.Text=workspace;
        KeepHere.IsChecked=false;
        SetBatch(draft.Files);
    }
}

public partial class NewVolumeDialog
{
    LocalCopyEstimate? batch;
    internal bool UseGrowing {get;private set;}
    internal DriveDraft Choices=>new(LabelInput.Text,batch);

    internal void OfferGrowingDrive(string image,DriveDraft draft)
    {
        if(!CanEstimate || IsLoaded)throw new InvalidOperationException();
        Title=Heading.Text=SetupText.FixedTitle;
        Intro.Text=SetupText.FixedGuide;
        GrowingDrive.Visibility=Visibility.Visible;
        LabelInput.Text=draft.Label;
        FullPath.Text=image;
        Confirm.IsChecked=false;
        if(draft.Files is {} pick)ShowRecommendation(pick);
    }

    void GrowingClick(object sender,RoutedEventArgs e)
    {
        if(!CanEstimate || GrowingDrive.Visibility!=Visibility.Visible)return;
        Confirm.IsChecked=false;
        UseGrowing=true;
        DialogResult=false;
    }
}
