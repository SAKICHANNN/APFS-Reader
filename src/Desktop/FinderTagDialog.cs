using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Shapes;
using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class MainWindow
{
    Button TagDetailsButton()
    {
        var button=new Button{Tag="\uE8EC",Name="ReadFinderTags",Content="查看 Finder 标签",
            Margin=new Thickness(0,0,0,8),HorizontalAlignment=HorizontalAlignment.Left,
            ToolTip="仅解析此项目记录的标签，不读取其他文件的标签。"};
        AutomationProperties.SetAutomationId(button,button.Name);
        AutomationProperties.SetHelpText(button,button.ToolTip.ToString());
        button.Click+=(_,_)=>Answer("tags");
        return button;
    }

    // FinderTags.Parse admits script/emoji joiners in tag names. Preserve
    // those exact code points in the selectable and accessible text. Never
    // unescape a literal "\u200D" or apply this exception to a path.
    internal static string TagNameText(string name)
    {
        string plain=name.Replace("\u200c","").Replace("\u200d","");
        return DirectoryIndex.Label(plain)==plain?name:DirectoryIndex.Label(name);
    }

    internal static Border TagTile(FinderTag tag,int index)
    {
        var (color,ink,fill)=tag.Color switch
        {
            FinderTagColor.Gray=>("灰色","#5F6C79","#EEF1F4"),
            FinderTagColor.Green=>("绿色","#228056","#E9F7EF"),
            FinderTagColor.Purple=>("紫色","#8053BE","#F3EDFF"),
            FinderTagColor.Blue=>("蓝色","#2466C3","#EAF3FF"),
            FinderTagColor.Yellow=>("黄色","#D79E07","#FFF6D9"),
            FinderTagColor.Red=>("红色","#C74049","#FFEEF0"),
            FinderTagColor.Orange=>("橙色","#D87518","#FFF1E3"),
            FinderTagColor.None=>("无色","#627084","#F1F4F8"),
            FinderTagColor.Unknown=>("未知颜色","#627084","#F1F4F8"),
            _=>("未记录色码","#627084","#F1F4F8")
        };
        string caption=tag.Color==FinderTagColor.Unspecified?color:$"{color}  ·  色码 {tag.Raw[^1]}";
        string display=TagNameText(tag.Name);
        var dot=new Ellipse{Width=12,Height=12,Stroke=Brush(ink),StrokeThickness=1.5,
            VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(0,5,11,0)};
        if((int)tag.Color>0)dot.Fill=dot.Stroke;
        var name=ValueBox(display);
        name.FontWeight=FontWeights.SemiBold;
        name.FontSize=15;
        name.ToolTip=DirectoryIndex.Label(tag.Raw);
        AutomationProperties.SetAutomationId(name,"TagName"+index);
        AutomationProperties.SetName(name,$"标签 {index+1}，{display}，{caption}");
        var label=new TextBlock{Text=caption,FontSize=12.5,Foreground=Brush("#415875"),
            Margin=new Thickness(0,3,0,0),TextWrapping=TextWrapping.Wrap};
        AutomationProperties.SetAutomationId(label,"TagColor"+index);
        var content=new DockPanel{Children={dot,new StackPanel{Children={name,label}}}};
        return new Border{Background=Brush(fill),Padding=new Thickness(13,9,13,10),
            Width=234,Margin=new Thickness(0,0,10,10),CornerRadius=new CornerRadius(8),Child=content};
    }

    async Task ShowFinderTags(Catalog catalog,Entry entry)
    {
        bool Available()=>!closed && Current==catalog && Reader?.Failed==false;
        if(!Available() || !FinderTags.HasAttribute(entry))return;
        string path=IndexPathText.Display(entry.Path);
        if(catalog.NeedsAttention)
        {
            var consent=await Ask("确认读取标签","\uE7BA",[Body(path),Body(Display.Risk(catalog)),
                Body("仅读取这个项目的标签。目录有缺口或版本较旧时，记录的标签可能与原件不符。")],
                [("cancel","返回"),("read","读取标签")],true,primaryAnswer:"cancel");
            if(consent!="read" || !Available())return;
        }
        var tags=await Work("读取 Finder 标签",path,(cancel,_)=>Task.Run(()=>
        {
            IReadOnlyList<FinderTag> Read()
            {
                try{return FinderTags.Read(catalog,entry,cancel)
                    ??throw new IOException("当前记录中没有可供读取的标签属性。");}
                catch(InvalidDataException ex) when(!catalog.Faulted)
                {throw new InvalidDataException("无法解析 Finder 标签。"+ex.Message,ex);}
            }
            var first=Read();
            if(!first.SequenceEqual(Read()))throw new IOException("两次读取的标签文字或顺序不同，已停止显示。请先检查来源。");
            cancel.ThrowIfCancellationRequested();
            return first;
        },cancel));
        if(!Available())return;
        var fields=new List<UIElement>{Body(path)};
        if(tags.Count==0)fields.Add(Body("记录中有 Finder 标签属性，标签列表为空。"));
        else
        {
            var tiles=new WrapPanel{Name="TagTiles",Margin=new Thickness(0,5,0,1)};
            AutomationProperties.SetName(tiles,$"按记录顺序显示 {tags.Count} 个标签");
            for(int i=0;i<tags.Count;i++)tiles.Children.Add(TagTile(tags[i],i));
            fields.Add(tiles);
            fields.Add(Body("色码来自这份记录，可能与 Finder 当前颜色不同。可选中名称复制。"));
        }
        var note=Body("两次读取的标签文字与顺序一致。文件正文没有参与这次核对。");
        note.FontSize=13;
        fields.Add(note);
        await Ask($"Finder 标签  ·  {tags.Count:N0}","\uE8EC",fields,[("back","返回详情")]);
    }
}
