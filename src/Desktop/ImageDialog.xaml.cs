using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Apfs.Core;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

internal sealed record ImageInputs(string Image,string Workspace,string? Expected=null,DriveStatus? Live=null);

public partial class ImageDialog:Window
{
    sealed record SizeChoice(int? MiB,string Name)
    {
        public override string ToString()=>Name;
    }

    readonly ImageInputs? inputs;
    CancellationTokenSource? active;
    string? destination,pathWarning;
    const string PathHint="选择位置或粘贴新的 .apfs 文件完整路径";
    bool loaded,closeAfterCancel;
    internal DetachedWorkspace? Detached {get;private set;}
    internal ImageResult? Result {get;private set;}

    internal ImageDialog(ImageInputs? source=null)
    {
        InitializeComponent();
        inputs=source;
        var work=SystemParameters.WorkArea;
        MinWidth=Math.Min(MinWidth,Math.Max(430,work.Width-18));
        MinHeight=Math.Min(MinHeight,Math.Max(340,work.Height-18));
        Width=Math.Clamp(work.Width-52,MinWidth,Math.Max(MinWidth,Width));
        Height=Math.Clamp(work.Height-65,MinHeight,source==null?554:690);
        bool blank=source==null;
        Title=Heading.Text=blank?"新建 APFS 镜像":"另存为 APFS 镜像";
        Explanation.Text=blank?"在电脑上创建空白卷，然后从盘符管理挂载。":"将原镜像和已提交的改动合成一份独立文件。";
        Safety.Text=blank?
            "单个未加密卷，区分大小写。仅在本机固定 NTFS 盘上新建文件。不会格式化磁盘或覆盖已有文件。":
            "仅支持本程序创建的标准新卷。先卸载工作区，保留原镜像和改动文件。新卷会重建标识、文件编号及根目录时间。无法保留的名称或属性会阻止另存。";
        Apply.Content=blank?"创建镜像":"核对并另存";
        if(source!=null)
        {
            Inputs.Visibility=Identity.Visibility=Visibility.Visible;
            Original.Text="原镜像     "+DriveCenter.Label(Path.GetFileName(source.Image));
            Journal.Text="工作区     "+DriveCenter.Label(Path.GetFileName(source.Workspace));
            Original.ToolTip=DriveCenter.Label(source.Image);
            Journal.ToolTip=DriveCenter.Label(source.Workspace);
            NameField.Visibility=Visibility.Collapsed;
            Grid.SetColumn(SizeField,0);
            Grid.SetColumnSpan(SizeField,3);
            Capacity.Items.Add(new SizeChoice(null,"与原镜像相同"));
            bool pinned=source.Expected!=null;
            Identity.Header=pinned?"已绑定本次卸载的工作区摘要":"核对上次保存的工作区摘要";
            Identity.IsExpanded=!pinned && source.Live==null;
            HashHint.Text=pinned?"若工作区与本次卸载时不同，程序会停止另存。":
                "请用工作区 SHA-256，勿填成品镜像摘要。底本已提交多个检查点时必填。单检查点底本可留空，无法识别旧日志。";
            Expected.Text=source.Expected??"";
            Expected.IsReadOnly=pinned;
        }
        if(source?.Live is {} live)
        {
            Title=Heading.Text=$"卸载 {live.Letter}: 并另存";
            Explanation.Text="请先保存并关闭正在使用该盘符的文件。";
            Safety.Text="只支持本程序创建的标准新卷。先检查目标，再卸载并核对工作区摘要。即使取消另存，盘符也可能已卸载。原镜像和工作区会保留，新卷将重建标识、文件编号和根目录时间。";
            Expected.IsReadOnly=true;
            Identity.Visibility=Visibility.Collapsed;
            Apply.Content="卸载并另存";
        }
        foreach(int n in NativeImages.SizesMiB)
            Capacity.Items.Add(new SizeChoice(n,n<1024?$"{n} MiB":$"{n/1024} GiB"));
        Capacity.SelectedIndex=blank?NativeImages.SizesMiB.TakeWhile(n=>n!=64).Count():0;
        Loaded+=(_,_)=>{if(blank){VolumeLabel.Focus();VolumeLabel.SelectAll();}else Capacity.Focus();};
        loaded=true;
        ValidateFields();
    }

    void ValidateSelection(object sender,RoutedEventArgs args)
    {
        if(loaded && active==null && Result==null)ValidateFields();
    }

    void ValidateFields()
    {
        int? size=(Capacity.SelectedItem as SizeChoice)?.MiB;
        SizeHint.Text=size is int n?$"完整写入 {Display.Size((long)n<<20)}，目标盘还需留出至少 128 MiB。":
            "空间不足时可选择更大容量。新文件会写满所选容量，另需至少 128 MiB 可用空间。";
        string label=VolumeLabel.Text;
        string? warning=null;
        if(inputs==null)
        {
            if(string.IsNullOrWhiteSpace(label) || label!=label.Trim() || WindowsNames.HasDisplayControl(label) ||
                label.AsSpan().ContainsAny('/','\\',':') || Encoding.UTF8.GetByteCount(label)>255)
                warning="请检查卷名。去掉控制字符、路径分隔符、冒号和首尾空白，UTF-8 编码不超过 255 字节。";
        }
        else if(Expected.Text is {Length:>0} text && (text.Length!=64 || !text.All(char.IsAsciiHexDigit)))
            warning="工作区 SHA-256 应为 64 位十六进制字符。";
        warning??=pathWarning;
        Status(warning??"",warning!=null);
        Apply.IsEnabled=warning==null && Capacity.SelectedItem!=null && destination!=null;
    }

    void Status(string text,bool warning=false)
    {
        StatusLine.Foreground=(Brush)FindResource(warning?"Amber":Result==null?"Muted":"Good");
        StatusLine.Text=DriveCenter.Label(text);
        StatusLine.Visibility=text.Length==0?Visibility.Collapsed:Visibility.Visible;
    }

    void ChooseClick(object sender,RoutedEventArgs e)
    {
        if(active!=null || Result!=null)return;
        try
        {
            var dialog=new SaveFileDialog
            {
                AddToRecent=false,DereferenceLinks=false,CreateTestFile=false,CreatePrompt=false,
                OverwritePrompt=false,AddExtension=true,DefaultExt=".apfs",Filter="APFS 镜像文件|*.apfs",
                FileName=inputs==null?"空白卷.apfs":Path.GetFileNameWithoutExtension(inputs.Image)+" · 新版.apfs",
                Title="选择新文件的位置，已有文件不会被覆盖"
            };
            if(dialog.ShowDialog(this)==true)SetDestination(dialog.FileName);
        }
        catch(Exception ex)
        {
            // A refused replacement path must never leave an older choice armed.
            destination=null;
            FullPath.Text="";
            Destination.Text=PathHint;
            Destination.ToolTip=null;
            Apply.IsEnabled=false;
            Status(Display.Error(ex),true);
        }
    }

    internal void SetDestination(string path)
    {
        if(active!=null || Result!=null)throw new InvalidOperationException();
        FullPath.Text=path;
        if(destination!=path)throw new IOException(pathWarning??"请选择新的 .apfs 文件名。");
    }

    void PathChanged(object sender,TextChangedEventArgs args)
    {
        if(!loaded || active!=null || Result!=null)return;
        destination=pathWarning=null;
        string path=FullPath.Text;
        if(path.Length>0)
        {
            try
            {
                NativeImages.ValidateTargetPath(path);
                if(path.Equals(inputs?.Image,StringComparison.OrdinalIgnoreCase) ||
                    path.Equals(Detached?.Image,StringComparison.OrdinalIgnoreCase))
                    throw new IOException("请为另存的镜像选择新的文件名。");
                destination=path;
            }
            catch(Exception ex){pathWarning=Display.Error(ex);}
        }
        Destination.Text=destination==null?PathHint:DriveCenter.Label(Path.GetFileName(destination));
        Destination.ToolTip=destination;
        Destination.Foreground=(Brush)FindResource(destination==null?"Muted":"Ink");
        ValidateFields();
    }

    async void ApplyClick(object sender,RoutedEventArgs e)
    {
        if(Result!=null){DialogResult=true;return;}
        await BeginWork();
    }

    internal async Task BeginWork()
    {
        if(active!=null || Result!=null || !Apply.IsEnabled || destination==null ||
            Capacity.SelectedItem is not SizeChoice choice)return;
        if(FullPath.Text!=destination)return;
        var target=destination;
        string label=VolumeLabel.Text;
        string? expected=Expected.Text.Length==0?null:Expected.Text;
        using var cancel=new CancellationTokenSource();
        active=cancel;
        Fields.IsEnabled=Apply.IsEnabled=false;
        Meter.Visibility=Visibility.Visible;
        Meter.IsIndeterminate=true;
        Back.Content="取消操作";
        Status("准备核验…");
        Meter.BringIntoView();
        var progress=new Progress<ScanProgress>(p=>
        {
            if(active!=cancel || cancel.IsCancellationRequested)return;
            bool known=p.Total is >0;
            Meter.IsIndeterminate=!known;
            if(known)Meter.Value=Math.Clamp((double)p.Count/p.Total!.Value*100,0,100);
            Status(known?$"{p.Step}  ·  {Meter.Value:N0}%":p.Step);
        });
        try
        {
            if(inputs?.Live is {} drive && Detached==null)
            {
                Status($"检查目标位置，核实并卸载 {drive.Letter}: …");
                Detached=await NativeImages.PrepareSaveAsync(drive,target,choice.MiB,cancel.Token);
                // Hand-off completed. Any future attempt in this window must
                // verify this exact receipt without contacting the letter again.
                Title=Heading.Text="另存已卸载的工作区";
                Explanation.Text=$"{drive.Letter}: 已卸载。可以保留原镜像和工作区，稍后再另存。";
                Safety.Text="已绑定卸载时的摘要。原镜像和工作区会保留，新卷将重建标识、文件编号和根目录时间。";
                Identity.Visibility=Visibility.Visible;
                Identity.Header="已绑定本次卸载的工作区摘要";
                HashHint.Text="若工作区与本次卸载时不同，程序会停止另存。";
                Original.ToolTip=DriveCenter.Label(Detached.Image);
                Journal.ToolTip=DriveCenter.Label(Detached.Workspace);
                Expected.Text=Detached.Status.WorkspaceSha256!;
                Apply.Content="核对并另存";
            }
            var receipt=Detached;
            Result=await Task.Run(()=>receipt!=null
                ?NativeImages.SaveDetached(receipt,target,choice.MiB,cancel.Token,progress)
                :inputs==null
                ?NativeImages.Create(target,choice.MiB!.Value,label,cancel.Token,progress)
                :NativeImages.Save(inputs.Image,inputs.Workspace,target,choice.MiB,expected,cancel.Token,progress),
                cancel.Token);
            Fields.Visibility=Visibility.Collapsed;
            Report.Visibility=Visibility.Visible;
            Heading.Text=Result.Generation==null?"镜像已创建":"镜像已另存";
            Explanation.Text="整份文件已回读，目录、内容和空间分配核对通过。";
            Summary.Text=DriveCenter.Label(Result.Label)+"   ·   "+Display.Size(Result.Bytes);
            ResultPath.Text=DriveCenter.Label(Result.Path);
            Stats.Text=$"{Result.Files:N0} 个文件，{Result.Folders:N0} 个文件夹，可用空间 {Display.Size(Result.FreeBytes)}。";
            Digest.Text=Result.Sha256;
            Status(inputs==null?"选择此镜像后，可新建本地工作区并挂载编辑。":
                $"已保存第 {Result.Generation:N0} 次提交。可直接挂载新镜像，原镜像和工作区均已保留。");
            Apply.Content="选择此镜像";
            Apply.IsEnabled=true;
            Viewport.ScrollToTop();
            Apply.Focus();
        }
        catch(OperationCanceledException)
        {
            Status((Detached==null?"":"盘符已卸载。")+"已取消。未发布新镜像，已写入的 .partial 临时文件不能用作副本。",true);
        }
        catch(Exception ex)
        {
            Status((Detached==null?"":"盘符已卸载，另存未完成。请保留原镜像和工作区。")+Display.Error(ex),true);
        }
        finally
        {
            active=null;
            Meter.Visibility=Visibility.Collapsed;
            Meter.IsIndeterminate=false;
            Fields.IsEnabled=Back.IsEnabled=true;
            Back.Content=Result==null?"取消":"关闭";
            Apply.IsEnabled=true;
            if(Result==null)StatusLine.BringIntoView();
            if(closeAfterCancel && Result==null)Close();
        }
    }

    void BackClick(object sender,RoutedEventArgs e)
    {
        if(active==null){Close();return;}
        Back.IsEnabled=false;
        active.Cancel();
        Status("正在停止，保留原件…");
    }

    void BeforeClose(object? sender,CancelEventArgs e)
    {
        if(active==null)return;
        e.Cancel=true;
        closeAfterCancel=true;
        BackClick(this,new());
    }

    void Shortcuts(object sender,KeyEventArgs e)
    {
        if(e.Key!=Key.Escape || Capacity.IsDropDownOpen)return;
        e.Handled=true;
        BackClick(this,new());
    }
}
