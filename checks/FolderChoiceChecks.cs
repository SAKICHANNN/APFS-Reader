using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Only exercise the review dialog. No drive, Shell launch or WinFsp.
    static async Task ReviewFolderChoice(bool english)
    {
        string title=english?"Open as folder":"以文件夹打开";
        string accept=english?"Open in Explorer":"在资源管理器中打开";
        string cancel=english?"Cancel":"取消";
        string tag=english?"folder-en":"folder-zh";
        var wait=TimeSpan.FromSeconds(5);
        static Expander Options()=>w.ModalContent.Children.OfType<Expander>().Single();
        static CheckBox Toggle()=>((StackPanel)Options().Content).Children.OfType<CheckBox>().Single();
        var choice=w.FolderChoice("Summer 旅行",null);
        await Dialog(title);
        Need(!Options().IsExpanded && Toggle().IsChecked==false &&
            AutomationProperties.GetAutomationId(Options())=="FolderAdvanced" &&
            Rendered<TextBlock>(w.ModalContent).Any(t=>t.Text.Contains(english?"no drive letter":"不占用盘符")),
            "explain folder mode with advanced options closed");
        await Snap(tag+"-plain");
        Action(accept);
        Need(await choice.WaitAsync(wait)==false,"main streams by default");

        choice=w.FolderChoice("Summer 旅行",null);
        await Dialog(title);
        Options().IsExpanded=true;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(Toggle().IsVisible,"advanced check is reachable");
        Toggle().IsChecked=true;
        await Snap(tag+"-advanced");
        Action(accept);
        Need(await choice.WaitAsync(wait)==true,"explicit resource streams");

        string warning=english?"An earlier version may be incomplete.":"历史版本可能不完整。";
        choice=w.FolderChoice("Example",warning);
        await Dialog(title);
        var first=w.ModalButtons.Children.OfType<Button>().First();
        Need(!Options().IsExpanded && Toggle().IsChecked==false && (string)first.Content==cancel &&
            first.Style==w.FindResource("Primary") && Rendered<TextBlock>(w.ModalContent).Any(t=>t.Text==warning),
            "fresh choice, visible risk and safe default");
        Action(cancel);
        Need(await choice.WaitAsync(wait)==null && w.Reader?.Mount==null,"cancel keeps the original state");
        Console.WriteLine("PASS  "+tag+" folder consent, optional Mac streams and safe default on warnings");
    }
}
