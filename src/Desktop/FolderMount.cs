using Apfs.Export;
using Apfs.Reader;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Apfs.Desktop;

public partial class MainWindow
{
    // A confirmed choice contains only the optional stream policy. The
    // destination and its lifetime are controlled entirely by the session.
    internal async Task<bool?> FolderChoice(string volume,string? warning)
    {
        var fields=new List<UIElement>
        {
            Facts((VolumeText.FolderVolume,DirectoryIndex.Label(volume))),
            Body(VolumeText.FolderCopy),
            Body(VolumeText.FolderLifetime)
        };
        if(warning!=null)fields.Add(Body(warning));
        var streams=ResourceOption(false);
        streams.Content=VolumeText.FolderForks;
        var options=new Expander
        {
            Header=VolumeText.FolderAdvanced,IsExpanded=false,Margin=new Thickness(0,6,0,0),
            HorizontalContentAlignment=HorizontalAlignment.Stretch,
            Content=new StackPanel{Margin=new Thickness(18,1,2,2),Children={streams,Body(ForkNote)}}
        };
        AutomationProperties.SetName(options,VolumeText.FolderAdvanced);
        AutomationProperties.SetAutomationId(options,"FolderAdvanced");
        fields.Add(options);
        var answer=await Ask(VolumeText.AsFolder,warning==null?"\uE8B7":"\uE7BA",fields,
            [("cancel",VolumeText.Cancel),("open",VolumeText.FolderProceed)],warning!=null,
            primaryAnswer:warning==null?"open":"cancel");
        return answer=="open"?streams.IsChecked==true:null;
    }

    async void AttachFolder(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen || Reader is not {Catalog:{} catalog,Failed:false,Mount:null} session)return;
        await Protect(async ()=>
        {
            bool acknowledge=catalog.NeedsAttention || catalog.Stats.PathsToReview>0;
            bool? streams=await FolderChoice(catalog.Volume.Name,acknowledge?Display.Risk(catalog):null);
            if(!streams.HasValue || closed || closing || Reader!=session || session.Catalog!=catalog ||
                session.Failed || session.Mount!=null)return;
            try
            {
                var mounted=await Work(VolumeText.FolderOpening,VolumeText.FolderChecking,
                    (_,_)=>Task.Run(()=>session.AttachFolder(acknowledge,streams.Value)),false);
                bool Ready()=>!closed && !closing && Reader==session && session.Catalog==catalog &&
                    !session.Failed && session.Mount==mounted && mounted.Ready && mounted.UsesFolder;
                if(!Ready())return;
                await Task.Run(mounted.Check);
                if(!Ready())return;
                try{OpenFolder(mounted.Root);}
                catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    Toast(VolumeText.FolderOpenRetry);
                    return;
                }
                Toast(VolumeText.FolderOpened+(streams.Value?VolumeText.ForkEnabled:""));
            }
            finally{if(!closed && Reader==session)UpdateMount();}
        });
    }
}
