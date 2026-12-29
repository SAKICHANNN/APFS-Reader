using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
namespace Apfs.Desktop;

public partial class MainWindow
{
    const string InvalidDigestPaste="请重新粘贴单条 SHA-256 摘要";
    static readonly FontFamily DigestFont=new("Consolas, Cascadia Mono, Courier New");

    Border DigestInput(string caption,string initial,out TextBox input)
    {
        input=new TextBox{Text=initial,FontFamily=DigestFont,FontSize=12,MinHeight=32,MaxHeight=75,
            VerticalContentAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto,AcceptsReturn=true,IsUndoEnabled=false};
        AutomationProperties.SetName(input,caption);
        // An overlong or multiline paste must never be reduced to its first
        // 64 characters. Reject it before editing rather than using MaxLength.
        DataObject.AddPastingHandler(input,(sender,args)=>
        {
            if(args.DataObject.GetData(DataFormats.UnicodeText) is not string s || s.Length>4096 || string.IsNullOrWhiteSpace(s))
            {
                args.CancelCommand();
                // A refused paste must not silently turn a pinned operation
                // into one with an empty optional fingerprint.
                var field=(TextBox)sender;
                field.Text=InvalidDigestPaste;
                field.SelectAll();
            }
        });
        return new Border{Style=(Style)FindResource("InputShell"),Padding=new Thickness(10,3,10,3),
            Height=double.NaN,Child=input,Margin=new Thickness(0,2,0,9)};
    }

    async Task ShowStableDigest(string label,string digest,string? notice)
    {
        var value=ValueBox(digest);
        value.FontFamily=DigestFont;
        value.FontSize=13;
        AutomationProperties.SetName(value,"两次读取一致的 SHA-256");
        var current=new Border{Background=Brush("#F0F5FC"),Padding=new Thickness(11,12,11,12),CornerRadius=new(8),
            Child=value,Margin=new Thickness(0,1,0,8)};
        var box=DigestInput("原件 SHA-256，可选","",out var input);
        var status=Body("");
        status.Margin=new Thickness(0);
        status.FontSize=13;
        var feedback=new Border{Padding=new Thickness(12,9,12,9),CornerRadius=new(8),Child=status,Margin=new(0,0,0,5)};
        AutomationProperties.SetLiveSetting(status,System.Windows.Automation.AutomationLiveSetting.Polite);
        void Compare()
        {
            string expected=input.Text.Trim();
            (string title,string icon,string text,string ink,string background)=expected.Length==0
                ? ("两次读取一致","\uE73E","两遍读取结果相同。粘贴独立保存的原件摘要后，可进一步核对内容。","#415D80","#F0F5FC")
                :expected.Length!=64 || !expected.All(char.IsAsciiHexDigit)
                ? ("请检查输入的摘要","\uE946","格式有误。请输入 64 位十六进制字符，不含文件名或其他文字。","#924509","#FFF2DE")
                :digest.Equals(expected,StringComparison.OrdinalIgnoreCase)
                ? ("与提供的摘要一致","\uE73E","两次读取都与提供的 SHA-256 一致。请确认该摘要来自要核对的原件。","#006856","#E1F7F0")
                : ("与提供的摘要不同","\uE7BA","两次读取一致，但与提供的 SHA-256 不同。请核对文件、版本和数据分支，并保留所有副本。","#943C19","#FFF0DE");
            ModalTitle.Text=title;
            ModalTitle.ToolTip=title;
            AutomationProperties.SetName(Card,title);
            ModalGlyph.Text=icon;
            ModalGlyph.Foreground=Brush(ink);
            ModalGlyphShell.Background=Brush(background);
            status.Text=text;
            status.Foreground=Brush(ink);
            feedback.Background=Brush(background);
        }
        input.TextChanged+=(_,_)=>Compare();
        var pending=Ask("两次读取一致","\uE73E",
            [Body(notice==null?label:label+"\n"+notice+" 摘要只核对内容。"),Caption("当前文件的 SHA-256"),current,Caption("原件的 SHA-256（可选）"),box,feedback],
            [("close","关闭"),("copy","复制当前 SHA-256")]);
        Compare();
        if(await pending=="copy"){Clipboard.SetText(digest);Toast("已复制当前文件的 SHA-256。");}
    }
}
