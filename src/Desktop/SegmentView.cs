using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Apfs.Desktop;

public partial class MainWindow
{
    // Picker and drag/drop order is not reliable. Names are a UI hint only.
    // The parser checks each already opened file and the whole sequence.
    internal static bool IsSegmentSet(IReadOnlyList<string> files)
    {
        if(files.Count is <2 or >Session.MaxImageSegments)return false;
        foreach(string path in files)
        {
            if(string.IsNullOrWhiteSpace(path) || path.StartsWith("--",StringComparison.Ordinal))return false;
            string extension=Path.GetExtension(path);
            if(!extension.Equals(".dmg",StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".dmgpart",StringComparison.OrdinalIgnoreCase))return false;
        }
        return true;
    }

    internal async Task OpenSegmentsAsync(string[] paths)
    {
        if(!CanChooseSource || closed)return;
        if(Reader?.Mount?.IsMounted==true){Toast("请先卸载正在使用的只读盘。");return;}
        if(!IsSegmentSet(paths))
        {
            Toast($"多选仅适用于同一套分段 DMG。请一起选择全部 .dmg 和 .dmgpart 文件，最多 {Session.MaxImageSegments} 段。");
            return;
        }
        var selection=paths.ToArray();
        await ChangeSource(async ()=>
        {
            var s=await Work("打开分段 DMG",$"正在核实所选 {selection.Length} 个文件的段号、组标识和分区表。",
                (ct,_)=>Task.Run(()=>Session.SegmentedImage(selection,ct,useRecordedOrder:true),ct));
            await LoadNew(s);
        });
    }

    void ShowSegments(Session s,VolumePanel pane,ImageDetails details,ImageVerification? verified)
    {
        var facts=pane.ImageFacts.Children;
        facts.Add(Caption("分段文件"));
        facts.Add(Body("已按镜像内的段号排序。整组 SHA-256 包含全部原文件的索引和文件尾。与未分段镜像对照时请用展开后的摘要。"));
        var picker=new ComboBox{MaxDropDownHeight=230,Margin=new Thickness(0,0,0,8),
            HorizontalContentAlignment=HorizontalAlignment.Stretch};
        AutomationProperties.SetAutomationId(picker,"ImageSegment");
        AutomationProperties.SetName(picker,"查看分段文件");
        for(int i=0;i<s.SegmentFiles.Count;i++)
        {
            string name=DirectoryIndex.Label(Path.GetFileName(s.SegmentFiles[i]));
            string label=$"{i+1} / {details.SegmentCount}     {name}";
            var item=new ComboBoxItem{Content=new TextBlock{Text=label,TextTrimming=TextTrimming.CharacterEllipsis},
                ToolTip=DirectoryIndex.Label(s.SegmentFiles[i])};
            AutomationProperties.SetName(item,label);
            picker.Items.Add(item);
        }
        var detail=new ContentControl{HorizontalContentAlignment=HorizontalAlignment.Stretch,Focusable=false};
        AutomationProperties.SetAutomationId(detail,"ImageSegmentDetail");
        AutomationProperties.SetLiveSetting(detail,AutomationLiveSetting.Polite);
        void Select()
        {
            int n=picker.SelectedIndex;
            if((uint)n>=(uint)s.SegmentFiles.Count){detail.Content=null;return;}
            var values=new List<(string,string)>{("文件位置",DirectoryIndex.Label(s.SegmentFiles[n])),
                ("组标识",details.SegmentId??"未记录")};
            if(verified!=null)
            {
                var part=verified.Segments[n];
                values.Add(("原文件",$"{part.StoredBytes:N0} 字节"));
                values.Add(("存储区 CRC32",$"{part.DataCrc32:x8}  ·  相符"));
                values.Add(("原文件 SHA-256",part.StoredSha256));
            }
            else values.Add(("数据核对","请先核对整张镜像。"));
            detail.Content=Facts(values.ToArray());
        }
        picker.SelectionChanged+=(_,_)=>Select();
        facts.Add(picker);
        facts.Add(detail);
        picker.SelectedIndex=0;
    }
}
