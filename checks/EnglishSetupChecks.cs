using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Detached WPF trees. Do not open a picker, drive host or device helper.
    static async Task EnglishSetup()
    {
        UiLanguage.Start(["--lang","en"],CultureInfo.CurrentUICulture);
        async Task Render(Window dialog,ScrollViewer view,Button apply,string name,
            double width,double height,bool end=false)
        {
            var root=(FrameworkElement)dialog.Content;
            var size=new Size(width,height);
            void Layout()
            {
                root.Measure(size);
                root.Arrange(new Rect(size));
                root.UpdateLayout();
            }
            Layout();
            if(end)view.ScrollToEnd();else view.ScrollToTop();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Layout();
            var at=apply.TranslatePoint(new(),root);
            Need(!dialog.IsVisible && PresentationSource.FromVisual(root)==null &&
                view.ScrollableWidth==0 && view.ViewportHeight>=60 && apply.Focusable &&
                KeyboardNavigation.GetIsTabStop(apply) && at.X>=0 && at.X+apply.ActualWidth<=width+1 &&
                at.Y>=0 && at.Y+apply.ActualHeight<=height+1,"reachable controls "+name);
            await CenterSnap(dialog,"en-"+name);
        }

        int attempts=0;
        const string label="我的文件";
        var create=new NewVolumeDialog(null,NativeVolumes.CapacityBytes,(_,_)=>attempts++,simple:true);
        try
        {
            Need(create.Apply.Content as string=="Create and open" && create.LabelInput.Text=="My files" &&
                !create.Apply.IsEnabled && create.ConsentText.Text.Contains("only copy"),"new drive safety");
            create.LabelInput.Text=label;
            await Render(create,create.Viewport,create.Apply,"new-local",596,600);
            Need(create.LabelInput.Text==label && create.Capacity.Items.Count==NativeVolumes.SizesMiB.Count,
                "preserve name and size choices");
            await Render(create,create.Viewport,create.Apply,"new-local-short",412,314,true);
        }
        finally{create.Close();}
        var resume=new NewVolumeDialog(null,NativeVolumes.CapacityBytes,(_,_)=>attempts++,simple:true);
        try
        {
            resume.ContinueFrom("",_=>null);
            Need(resume.Apply.Content as string=="Verify file" && !resume.Apply.IsEnabled &&
                resume.ChooseReceipt.Content as string=="Choose receipt","verify before a new version");
            await Render(resume,resume.Viewport,resume.Apply,"resume",471,433);
        }
        finally{resume.Close();}

        var disk=new Target(8,2,"Archive · "+label,"USB",512,4_000_000_000_000,1048576,2_000_000_000_000,
            Guid.NewGuid(),Guid.NewGuid());
        var volume=new DeviceVolume(disk.PartitionId,Guid.NewGuid(),23,Guid.NewGuid(),20,label);
        var api=new DeviceDialogOperations(61_035_264,
            (_,_)=>{attempts++;throw new InvalidOperationException();},
            (_,_,_,_)=>{attempts++;throw new InvalidOperationException();},
            (_,_,_,_)=>{attempts++;throw new InvalidOperationException();},
            (_,_,_,_)=>{attempts++;throw new InvalidOperationException();});
        foreach(bool guide in new[]{true,false})
        {
            var local=new DeviceWorkspaceDialog(disk,'T',volume,_=>attempts++,api,guided:guide);
            try
            {
                Need(local.Instructions.Text.Contains("2 TB") && local.Instructions.Text.Contains("4 TB") &&
                    local.Instructions.Text.Contains("hours") && local.Volumes.SelectedItem!.ToString()!.Contains(label) &&
                    !local.Apply.IsEnabled && local.Acknowledge.IsChecked!=true,"full read warning before consent");
                if(guide)
                {
                    Need(AutomationProperties.GetName(local.Acknowledge).Contains("long read") &&
                        local.Apply.Content as string=="Verify disk","guided device verification");
                    await Render(local,local.Viewport,local.Apply,"device",660,700);
                    await Render(local,local.Viewport,local.Apply,"device-short",464,350,true);
                    local.GuideMode.SelectedIndex=1;
                    Need(local.Apply.Content as string=="Open and edit" && !local.Apply.IsEnabled &&
                        local.Instructions.Text.Contains("receipt"),"receipt required to resume");
                    await Render(local,local.Viewport,local.Apply,"device-resume",494,430,true);
                }
                else
                {
                    Need(local.Source.Text.Contains("Disk 8 · Partition 2"),"advanced device source");
                    await Render(local,local.Viewport,local.Apply,"device-advanced",494,430);
                }
            }
            finally{local.Close();}
        }
        var blank=new ImageDialog();
        try
        {
            Need(!blank.Apply.IsEnabled && blank.Safety.Text.Contains("No disk will be formatted"),"blank image safety");
            await Render(blank,blank.Viewport,blank.Apply,"blank",464,365);
            foreach(var item in blank.Capacity.Items)
            {
                blank.Capacity.SelectedItem=item;
                Need(blank.SizeHint.Text.Contains(item.ToString()!) && blank.SizeHint.Text.Contains("128 MiB"),
                    "capacity and required space use consistent units");
            }
        }
        finally{blank.Close();}
        var export=new ImageDialog(new ImageInputs(label+".apfs",label+".apfswork"));
        try
        {
            Need(!export.Apply.IsEnabled && export.HashHint.Text.Contains("workspace SHA-256") &&
                export.Journal.Text.EndsWith(label+".apfswork"),"keep original and verify the right file");
            await Render(export,export.Viewport,export.Apply,"export",464,365,true);
        }
        finally{export.Close();}
        Need(attempts==0,"rendering cannot trigger a drive or receipt operation");
        Console.WriteLine("PASS  English setup, long-read warnings, no implicit consent, local filenames and compact dialogs");
    }
}
