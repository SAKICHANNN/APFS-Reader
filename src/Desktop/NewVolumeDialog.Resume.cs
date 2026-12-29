using System.IO;
using System.Windows;
using System.Windows.Controls;
using Apfs.Core;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

public partial class NewVolumeDialog
{
    // Previous and destination are separate steps. A pending read can
    // never accept the destination or launch the background host.
    internal NativeResumePlan? ResumePlan {get;private set;}
    Func<string,string?>? knownReceipt;
    NativeVolumeReceipt? importedReceipt;
    long previousRevision;
    Func<string,string,string?>? knownHistory;
    internal bool PreservingHistory {get;private set;}
    internal string? SelectedHistoryKey {get;private set;}
    bool Continuing=>ResumePlan!=null && KeepHistory.IsChecked==true;
    string? ChosenKey=>Continuing && ResumePlan!.NeedsHistoryKey?HistoryKey.Text.Trim():null;

    void HistoryEdited(object sender,RoutedEventArgs e)
    {
        if(!initialized || ResumePlan==null)return;
        Confirm.IsChecked=false;
        ValidateFields();
    }

    string? ConfigureHistory(NativeResumePlan prior)
    {
        if(simple)return SimpleCopy();
        bool possible=prior.CanReplayHistory || prior.NeedsHistoryKey;
        bool enabled=Continuing;
        KeepHistory.IsEnabled=possible;
        HistoryChoice.Visibility=Visibility.Visible;
        KeyPanel.Visibility=enabled && prior.NeedsHistoryKey?Visibility.Visible:Visibility.Collapsed;
        HistoryHint.Text=!possible?"此容量或版本只能另存为独立新卷。":enabled?
            "保留文件编号和近期检查点。新旧镜像共享卷标识，请勿同时挂载。":
            "默认创建独立新卷，只带入最新版本的普通文件和文件夹。";
        KeyHint.Text=ChosenKey is {Length:>0} loaded && loaded==importedReceipt?.HistoryKey?
            "已填入所选回执中的凭据。挂载前还会核对镜像中的历史记录。":
            ChosenKey is {Length:>0} key && key==knownHistory?.Invoke(prior.Image,prior.Sha256)?
            "已填入本窗口卸载这一版时保存的凭据。":
            enabled && prior.CanContinueWith(ChosenKey)?"凭据和摘要相符。挂载前还会核对镜像中的历史记录。":
            "粘贴上次卸载回执中的 208 个字符。没有凭据时可取消勾选，另存为独立新卷。";
        OriginCaption.Text=enabled?"原件":"底本";
        RetainTitle.Text=enabled?"请保留原件和这次的工作区":"卸载后仍保留以下两个文件";
        ConsentText.Text=enabled?"我会保留原件、安全卸载，并避免同时挂载新旧镜像。":
            "我了解实验限制，会保留原件并安全卸载。";
        System.Windows.Automation.AutomationProperties.SetName(Confirm,ConsentText.Text);
        System.Windows.Automation.AutomationProperties.SetName(BasePath,enabled?"来源镜像路径":"底本路径");
        Heading.Text=enabled?"接续原卷":"选择新版本位置";
        Apply.Content=enabled?"接续并挂载":"挂载新版本";
        Intro.Text=enabled?"原件保持只读。安全卸载后，改动将保存到另一份 APFS 镜像。":
            "卷名和容量沿用上一版。新盘安全卸载后生成独立镜像。";
        if(!enabled)return null;
        if(!possible)return "该版本不支持接续。";
        if(!prior.CanContinueWith(ChosenKey))
            return string.IsNullOrEmpty(ChosenKey)?"请提供上次卸载时另存的接续凭据。":"接续凭据与已核对的镜像不匹配。";
        return null;
    }
    CancellationTokenSource? checkingSource;
    internal bool CheckingPrevious=>checkingSource!=null;
    bool SelectingPrevious=>knownReceipt!=null && ResumePlan==null;
    static bool DiskFile(string path)=>path.EndsWith(".img",StringComparison.OrdinalIgnoreCase);

    internal void ContinueFrom(string path,Func<string,string?> known,Func<string,string,string?>? history=null)
    {
        if(closed || checking || IsLoaded || knownReceipt!=null)throw new InvalidOperationException();
        knownReceipt=known??throw new ArgumentNullException(nameof(known));
        DiskMode.Visibility=Visibility.Collapsed;
        DiskMode.IsChecked=false;
        Capacity.ItemsSource=sizes;
        knownHistory=history;
        Title=simple?"继续编辑本机盘":"继续编辑 APFS 镜像";
        if(!simple)Height=Math.Min(Math.Max(MinHeight,SystemParameters.WorkArea.Height-55),745);
        Original.Text=path;
        PickVersion();
    }

    void PickVersion()
    {
        ResumePlan=null;
        KeepHistory.IsChecked=false;
        HistoryKey.Clear();
        HistoryChoice.Visibility=KeyPanel.Visibility=Visibility.Collapsed;
        SelectedHistoryKey=null;
        PreservingHistory=false;
        PreviousFields.Visibility=Visibility.Visible;
        PreviousFields.IsEnabled=true;
        Fields.Visibility=PreviousSummary.Visibility=Visibility.Collapsed;
        Heading.Text="继续编辑";
        Intro.Text="原镜像保持只读。修改将保存到另一个文件。";
        Apply.Content=simple?"核对文件":"核对镜像";
        if(simple)
        {
            Intro.Text="先核对原文件，再选择新版本的保存位置。原文件不会改变。";
            RetainFiles.Visibility=Visibility.Collapsed;
            ExtraFiles.Content="查看辅助文件路径";
        }
        Confirm.IsChecked=false;
        FullPath.Text="";
        CheckPreviousFields();
        Viewport.ScrollToTop();
        if(IsLoaded)FocusPrevious();
    }

    void FocusPrevious()
    {
        if(simple)
        {
            if(Original.Text.Length==0)ChoosePrevious.Focus();
            else if(Apply.IsEnabled)Apply.Focus();
            else if(ChooseReceipt.IsEnabled)ChooseReceipt.Focus();
            else Original.Focus();
            return;
        }
        if(Original.Text.Length==0)Original.Focus();
        else if(OriginalHash.Text.Length==0)OriginalHash.Focus();
        else Apply.Focus();
    }

    void PreviousEdited(object sender,RoutedEventArgs e)
    {
        if(!initialized || knownReceipt==null)return;
        previousRevision++;
        importedReceipt=null;
        if(ResumePlan!=null)
        {
            // This includes stale automation clients. A hidden text change
            // must revoke any earlier selection and consent.
            PickVersion();
        }
        if(sender==Original)OriginalHash.Text=knownReceipt(Original.Text)??"";
        CheckPreviousFields();
    }

    void CheckPreviousFields()
    {
        selection=null;
        Confirm.IsEnabled=false;
        string path=Original.Text,digest=OriginalHash.Text.Trim();
        bool remembered=knownReceipt?.Invoke(path) is {} prior &&
            string.Equals(prior,digest,StringComparison.OrdinalIgnoreCase);
        HashHint.Text=importedReceipt is {} receipt?
            $"已载入检查点 {receipt.Xid} 的回执。请确认回执来源可信，再核对镜像。":
            remembered?"已填入本窗口卸载该镜像时记录的摘要。":
            "粘贴上次卸载时另存的 64 位十六进制摘要。请勿用刚从待核对文件计算出的值。";
        string? error=null;
        if(path.Length>0)
        {
            try
            {
                if(DiskFile(path))NativeVolumes.CheckDiskPath(path);
                else NativeImages.ValidateTargetPath(path);
            }
            catch(Exception ex){error=Display.Error(ex);}
        }
        ChooseReceipt.IsEnabled=!checking && path.Length>0 && error==null;
        if(simple)
        {
            bool loaded=importedReceipt is {} saved && saved.Sha256==digest;
            HashHint.Text=loaded?"已载入凭证。点「核对文件」检查内容是否与上次保存时一致。":
                remembered?"这个窗口保留了上次的记录，可以直接核对。":
                "选择上次另存的 .apfsreceipt 文件。它能帮助确认磁盘文件没有改变。";
            Apply.IsEnabled=ChooseReceipt.IsEnabled && digest.Length==64 && (remembered || loaded);
            if(!checking)Status(error);
            return;
        }
        if(digest.Length>0 && (digest.Length!=64 || !digest.All(char.IsAsciiHexDigit)))
            error??="请输入完整的 SHA-256，共 64 位十六进制字符。";
        Apply.IsEnabled=!checking && path.Length>0 && digest.Length==64 && error==null;
        if(!checking)Status(error);
    }

    void PreviousClick(object sender,RoutedEventArgs e)
    {
        if(!SelectingPrevious || checking)return;
        try
        {
            var picker=new OpenFileDialog{Title=simple?"选择上次保存的磁盘文件":"选择安全卸载后生成的镜像",CheckFileExists=true,
                Filter="APFS 成品镜像|*.apfs;*.img",Multiselect=false,AddToRecent=false,DereferenceLinks=false};
            if(picker.ShowDialog(this)==true)Original.Text=picker.FileName;
        }
        catch(Exception ex){Status(Display.Error(ex));}
    }

    async void LoadReceiptClick(object sender,RoutedEventArgs e)
    {
        if(!SelectingPrevious || checking || closed || !ChooseReceipt.IsEnabled)return;
        try
        {
            string image=Original.Text;
            long version=previousRevision;
            var picker=new OpenFileDialog
            {
                Title=simple?"选择上次自己保存的编辑凭证":"选择先前独立保存且来源可信的镜像回执",CheckFileExists=true,Multiselect=false,
                AddToRecent=false,DereferenceLinks=false,Filter="APFS 镜像回执|*.apfsreceipt"
            };
            if(picker.ShowDialog(this)!=true || closed)return;
            if(version!=previousRevision || image!=Original.Text)throw new IOException("选择已变化，请重新载入回执。");
            await LoadVolumeReceipt(picker.FileName);
        }
        catch(Exception ex){Status(Display.Error(ex));}
    }

    internal async Task LoadVolumeReceipt(string path)
    {
        if(!SelectingPrevious || checking || closed || !ChooseReceipt.IsEnabled)return;
        string image=Original.Text;
        long revision=previousRevision;
        using var stop=new CancellationTokenSource();
        checkingSource=stop;
        checking=true;
        PreviousFields.IsEnabled=Apply.IsEnabled=false;
        Status(simple?"正在读取编辑凭证…":"正在读取回执…");
        string? error=null;
        try
        {
            var receipt=await Task.Run(()=>NativeVolumeReceipt.Load(path,stop.Token),stop.Token);
            if(closed || stop.IsCancellationRequested)return;
            if(!SelectingPrevious || image!=Original.Text || previousRevision!=revision)
                throw new IOException("所选镜像或摘要已变化，请重新载入回执。");
            if((receipt.Disk!=null)!=DiskFile(image))
                throw new IOException("凭证对应的磁盘文件类型不同。请重新选择对应版本的凭证。");
            if(knownReceipt?.Invoke(image) is {} known && !known.Equals(receipt.Sha256,StringComparison.OrdinalIgnoreCase) ||
                knownHistory?.Invoke(image,receipt.Sha256) is {} key && key!=receipt.HistoryKey)
                throw new IOException("回执与本窗口的卸载记录不符。请核对所选版本。");
            OriginalHash.Text=receipt.Sha256;
            if(image!=Original.Text || OriginalHash.Text!=receipt.Sha256)
                throw new IOException("镜像选择已变化，请重新载入回执。");
            importedReceipt=receipt;
        }
        catch(Exception ex)
        {
            // A refused selection cannot leave an earlier imported digest
            // armed. Do not overwrite a new selection made during the read.
            if(!closed && previousRevision==revision && image==Original.Text)
            {
                importedReceipt=null;
                OriginalHash.Clear();
            }
            error=Display.Error(ex);
        }
        finally
        {
            checkingSource=null;
            checking=false;
            if(!closed)
            {
                PreviousFields.IsEnabled=true;
                CheckPreviousFields();
                if(error!=null)Status(error);
            }
        }
    }

    void ReselectClick(object sender,RoutedEventArgs e)
    {
        if(checking || closed || ResumePlan==null)return;
        PickVersion();
    }

    async Task InspectSelected()
    {
        if(closed || !SelectingPrevious || checking || !Apply.IsEnabled)return;
        string path=Original.Text,sha=OriginalHash.Text.Trim();
        if(simple && importedReceipt?.Sha256!=sha &&
            !string.Equals(knownReceipt?.Invoke(path),sha,StringComparison.OrdinalIgnoreCase))
        {
            Apply.IsEnabled=false;
            Status("请重新选择编辑凭证。");
            return;
        }
        long revision=previousRevision;
        var receipt=importedReceipt;
        using var stop=new CancellationTokenSource();
        checkingSource=stop;
        checking=true;
        PreviousFields.IsEnabled=Apply.IsEnabled=false;
        Status("正在读取整个镜像，核对最新版本和文件内容…");
        string? error=null;
        try
        {
            var plan=await Task.Run(()=>DiskFile(path)?NativeVolumes.InspectPreviousDisk(path,sha,stop.Token):
                NativeVolumes.InspectPrevious(path,sha,stop.Token),stop.Token);
            if(closed || stop.IsCancellationRequested)return;
            if(!SelectingPrevious || revision!=previousRevision || !ReferenceEquals(receipt,importedReceipt) ||
                Original.Text!=path || OriginalHash.Text.Trim()!=sha ||
                plan.Image!=path || !sha.Equals(plan.Sha256,StringComparison.OrdinalIgnoreCase))
                throw new IOException("所选成品已变化，请重新核对。");
            if(receipt!=null && !receipt.Matches(plan))
                throw new IOException("镜像标识、容量或检查点与回执不符。请重新选择镜像和回执。");
            var size=Capacity.Items.Cast<SizeChoice>().Single(s=>s.MiB==plan.MiB);
            ResumePlan=plan;
            KeepHistory.IsChecked=false;
            HistoryKey.Text=!simple && plan.NeedsHistoryKey?receipt?.HistoryKey??knownHistory?.Invoke(plan.Image,plan.Sha256)??"":"";
            LabelInput.Text=plan.Label;
            LabelInput.IsReadOnly=true;
            Capacity.SelectedItem=size;
            Capacity.IsEnabled=false;
            PreviousFacts.Text=(simple?"已核对":$"已核对第 {plan.Xid:N0} 个检查点")+$"   ·   {plan.Files:N0} 个文件，"+
                $"{plan.Folders:N0} 个文件夹   ·   {Display.Size(plan.DataBytes)}";
            PreviousLocation.Text=plan.Image;
            PreviousLocation.ToolTip=plan.Image;
            PreviousFields.Visibility=Visibility.Collapsed;
            Fields.Visibility=PreviousSummary.Visibility=Visibility.Visible;
            DestinationLabel.Text="新版本的保存位置";
            DestinationHint.Text=plan.Disk!=null?"请选择一个新的 .img 文件名。上一版保持不变。":
                "请选择一个新的 .apfs 文件名。上一版保持不变。";
            Heading.Text="选择新版本位置";
            Intro.Text="卷名和容量沿用上一版。新盘安全卸载后生成独立镜像。";
            Apply.Content="挂载新版本";
            Confirm.IsChecked=false;
            Viewport.ScrollToTop();
        }
        catch(Exception ex)
        {
            if(!closed)
            {
                error=Display.Error(ex);
                PickVersion();
            }
        }
        finally
        {
            checkingSource=null;
            checking=false;
            if(!closed)
            {
                PreviousFields.IsEnabled=true;
                ValidateFields();
                if(error!=null)Status(error);
                if(ResumePlan!=null){if(simple)ChoosePath.Focus();else FullPath.Focus();}
            }
        }
    }
}
