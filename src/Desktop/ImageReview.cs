using Apfs.Core;
using Apfs.Reader;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
namespace Apfs.Desktop;

public partial class MainWindow
{
    void ShowImageInfo(Session s,VolumePanel pane)
    {
        if(s.ImageFileBytes is not long size)return;
        pane.ImageTab.Visibility=Visibility.Visible;
        var details=s.ImageInfo;
        var sparse=s.SparseInfo;
        var verified=s.ImageCheck;
        bool blocked=s.Failed || s.Mount?.IsMounted==true;
        string kind=details?.Format??(sparse?.Directory switch{true=>"稀疏包",false=>"稀疏镜像",null=>"原始镜像"});
        pane.ImageTitle.Text=kind+"   ·   "+(s.Failed?"已停止读取":verified==null?"尚未全面核对":"已读取全部扇区");
        pane.ImageDetail.Text=s.Failed?"请重新打开来源。":blocked?"请先卸载本程序的盘符，再核对整张镜像。":
            sparse!=null?$"{(sparse.Directory?"包成员":"文件")} {Display.Size(size)}   /   逻辑大小 {Display.Size(sparse.LogicalBytes)}":
            details is {SegmentCount:>1}?$"{details.SegmentCount} 个文件共 {Display.Size(size)}   /   展开后 {Display.Size(details.LogicalBytes)}":
            details!=null?$"文件 {Display.Size(size)}   /   展开后 {Display.Size(details.LogicalBytes)}":
            $"文件 {Display.Size(size)}，直接读取原始字节";
        if(blocked)pane.ScanImage.Visibility=Visibility.Collapsed;
        else
        {
            if(verified!=null)pane.ScanImage.Content="再次核对…";
            pane.ScanImage.Click+=(_,_)=>Answer("image");
        }
        var facts=pane.ImageFacts.Children;
        if(sparse!=null)
        {
            string explanation=sparse.Directory?
                "仅凭分片目录无法判断哪些空白可能源于此前的丢失。请用可信的原始镜像摘要核对。":
                "未映射的分片按格式填零，已有映射指向文件外时停止读取。";
            if(sparse.ZeroBytes>0)pane.SparseNote.Text=$"按格式填零 {sparse.ZeroBytes:N0} 字节。"+explanation;
            else pane.SparseNote.Text="所有逻辑分片都有数据覆盖。仍需独立摘要确认内容。";
            pane.SparseBar.Visibility=Visibility.Visible;
            facts.Add(Facts(("封装格式",sparse.Format),("分片单位",$"{sparse.BandBytes:N0} 字节"),
                ("已有分片",$"{sparse.SuppliedBands:N0} / {sparse.LogicalBands:N0}"),
                (sparse.Directory?"未提供分片":"未映射区段",$"{sparse.AbsentBytes:N0} 字节"),
                ("分片短尾",$"{sparse.ShortTailBytes:N0} 字节"),("逻辑大小",$"{sparse.LogicalBytes:N0} 字节")));
            if(sparse.Directory)facts.Add(Body((sparse.HasBackup?"主配置和备份一致。":"未提供配置备份。")+
                "包成员摘要覆盖使用的配置、存在的空标记和所有分片，按固定顺序合成。与原始镜像比较请用逻辑扇区摘要。"));
        }
        if(verified!=null)ShowImageHashes(pane,verified);
        if(details!=null)
        {
            if(details.SegmentCount>1)ShowSegments(s,pane,details,verified);
            string summary=verified==null?$"{details.TablesWithCrc:N0} / {details.Tables:N0} 组有记录":
                $"{verified.TablesVerified:N0} / {details.Tables:N0} 组相符";
            if(details.TablesWithCrc==0)summary="未提供";
            facts.Add(Facts(("区段编码",string.Join("、",details.Encodings)),
                ("逻辑区段",$"{details.Ranges:N0} 段"),("主校验",details.MasterVerified?"已核对各表的校验值":"未提供"),
                ("存储区 CRC32",!details.HasStoredCrc?"未提供":verified==null?"待核对":"相符"),
                ("展开后 CRC32",summary)));
            if(verified!=null)
                facts.Add(Body($"表内 CRC32 覆盖 {verified.LogicalBytesWithCrc:N0} 字节。展开后的 SHA-256 包括所有 {verified.LogicalBytes:N0} 字节。"));
            else facts.Add(Body("按需展开区段，不在磁盘另存完整镜像。打开时仅检查映像结构和已有的主校验值。"));
        }
        else if(sparse==null)facts.Add(Facts(("文件大小",$"{size:N0} 字节"),("APFS 分区",s.Layout.Count.ToString("N0"))));
        facts.Add(Body("镜像的摘要可用于与独立记录比对。卷内目录或文件仍需单独核实。"));
    }

    void ShowImageHashes(VolumePanel pane,ImageVerification check)
    {
        pane.Fingerprints.Visibility=Visibility.Visible;
        var hashes=pane.ImageHashes.Children;
        void Add(string name,string digest)
        {
            var entry=ValueBox(digest);
            entry.FontFamily=DigestFont;
            entry.FontSize=12;
            AutomationProperties.SetName(entry,name+" SHA-256");
            var copy=new Button{Content="复制",FontSize=12,Padding=new Thickness(8,3,8,3),
                VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(10,0,0,0)};
            AutomationProperties.SetName(copy,"复制"+name+" SHA-256");
            copy.Click+=(_,_)=>{
                try{Clipboard.SetText(digest);Toast("已复制"+name+"的 SHA-256。");}
                catch(System.Runtime.InteropServices.ExternalException){Toast("剪贴板暂不可用，可选中摘要后按 Ctrl+C。");}
            };
            var pair=new DockPanel{LastChildFill=true,Margin=new Thickness(0,0,0,6)};
            DockPanel.SetDock(copy,Dock.Right);
            pair.Children.Add(copy);
            pair.Children.Add(new StackPanel{VerticalAlignment=VerticalAlignment.Center,Children={
                new TextBlock{Text=name+" SHA-256",FontSize=13,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,3)},
                entry}});
            hashes.Add(pair);
        }
        string first=check.Sparse?.Directory==true?"包成员":check.Segments.Count>1?"按段号拼接的全部文件":"镜像文件";
        string second=check.Sparse==null?"展开后":"逻辑扇区";
        bool paired=check.Dmg!=null || check.Sparse!=null;
        Add(first,check.StoredSha256);
        if(paired)Add(second,check.LogicalSha256);
        hashes.Add(Caption("对照已知的 SHA-256（可选）"));
        pane.Reference.Content=DigestInput("镜像的 SHA-256，可选","",out var input);
        void Compare()
        {
            string digest=input.Text.Trim();
            bool match=digest.Equals(check.StoredSha256,StringComparison.OrdinalIgnoreCase);
            bool logical=digest.Equals(check.LogicalSha256,StringComparison.OrdinalIgnoreCase);
            var (text,color)=digest.Length==0?
                (paired?$"粘贴可信摘要，自动对照{first}和{second}的值。":"粘贴一条可信的镜像摘要。","#536780"):
                digest.Length!=64 || !digest.All(char.IsAsciiHexDigit)?
                ("请输入 64 位十六进制字符，不含文件名。","#924509"):
                match || logical?($"与{(match?first:second)}的摘要相符。","#006856"):
                ("与当前结果不符。请核实版本和范围，并保留原有副本。","#943C19");
            pane.Comparison.Text=text;
            pane.Comparison.Foreground=Brush(color);
        }
        input.TextChanged+=(_,_)=>Compare();
        Compare();
    }

    async Task ReviewImage(Session s)
    {
        if(s.ImageFileBytes is not long size || s.Mount?.IsMounted==true || s.Failed)return;
        var info=s.ImageInfo;
        var sparse=s.SparseInfo;
        bool directory=sparse?.Directory==true;
        string range=sparse!=null?$"{(directory?"成员":"文件")}及 {Display.Size(sparse.LogicalBytes)} 逻辑扇区":
            info is {SegmentCount:>1}?$"{info.SegmentCount} 段原文件及展开后的 {Display.Size(info.LogicalBytes)}":
            info==null?"完整镜像文件":$"完整文件及展开后的 {Display.Size(info.LogicalBytes)}";
        string method=sparse!=null?
            $"分别计算{(directory?"包成员":"镜像文件")}和逻辑扇区的 SHA-256。逻辑范围含 {sparse.ZeroBytes:N0} 字节填零。核对期间请勿更改来源。":
            info is {SegmentCount:>1}?"逐段核对存储区 CRC32 和文件 SHA-256，再检查所有逻辑扇区。整组摘要按段号拼接全部原文件计算，包含各段索引和文件尾。":
            info==null?"将只读计算整份文件的 SHA-256。":"将读取整份文件，再分段展开所有扇区，分别计算 SHA-256，并核对已有的 CRC32。不会另存展开后的内容。";
        var fields=new List<UIElement>
        {
            Facts((directory?"稀疏包":info is {SegmentCount:>1}?"分段镜像":"文件",s.Title),(directory?"成员大小":"大小",$"{size:N0} 字节"),("核对范围",range)),
            Body(method),
            Body("范围包括镜像内的其他分区。大镜像可能耗时较长，可以中途取消。")
        };
        if(await Ask("核对整张镜像","\uE9D5",fields,[("cancel","取消"),("start","开始核对")])!="start" ||
            closed || Reader!=s || s.Failed)return;
        await Work("核对整张镜像","只读计算镜像摘要",
            (ct,updates)=>Task.Run(()=>s.CheckImage(ct,updates),ct));
    }
}
