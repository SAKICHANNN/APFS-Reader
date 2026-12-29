using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Apfs.Desktop;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task EnglishHelp()
    {
        var source=w.Reader;
        var folder=w.Address.Text;
        Click(w.HelpButton);
        await Dialog("Help");
        var panel=(HelpPanel)w.ModalWorkspace.Content;
        Need(AutomationProperties.GetName(panel)=="Help" && AutomationProperties.GetName(panel.Topics)=="Help topics",
            "localized screen reader names");
        string[] labels=["Start","Explorer","Copies","Questions","Shortcuts"];
        string[][] terms=[
            ["Apfs.Bridge.exe","unsigned","Open as folder","Safely Remove Hardware"],
            ["Ctrl+Shift+C","AFP_Resource","Disconnect","Open in Explorer","workspace"],
            ["SHA-256","independent original","extra local files"],
            ["WinFsp 2.x","User-Guide.txt","LICENSE-lzfse.txt","Ctrl+Shift+D"],
            ["Ctrl+Enter","Ctrl+Shift+O","Alt+Enter","Esc"]
        ];
        for(int i=0;i<labels.Length;i++)
        {
            panel.Topics.SelectedIndex=i;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            w.UpdateLayout();
            var item=(TabItem)panel.Topics.SelectedItem;
            var point=item.TranslatePoint(new Point(),panel);
            Need((string)item.Header==labels[i] && item.IsVisible && point.X>=-1 &&
                point.X+item.ActualWidth<=panel.ActualWidth+1 && panel.Scroll is {VerticalOffset:0,ViewportHeight:>60},
                "English topic and scroll "+i);
            var text=string.Join(" ",Rendered<TextBlock>((FrameworkElement)item.Content).Select(t=>t.Text));
            Need(terms[i].All(t=>text.Contains(t,StringComparison.Ordinal)) &&
                !text.Any(c=>c is >= '\u3400' and <= '\u9fff'),"English help content "+i);
            if(i is 0 or 1 or 4)await Snap("help-en-"+i);
        }
        Action("Close");
        await Until(()=>!w.Veil.IsVisible,"dismiss English help");
        Need(w.ModalWorkspace.Content==null && w.Reader==source && w.Address.Text==folder &&
            w.Reader?.Mount==null,"help leaves this volume open without attaching");
        Console.WriteLine("PASS  English help, five topics, small layout, accessibility names and folder guidance");
    }
}
