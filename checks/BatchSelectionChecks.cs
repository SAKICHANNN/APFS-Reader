using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Apfs.Desktop;
using Apfs.Export;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task BatchSelectionChecks()
    {
        static T Find<T>(string id) where T:FrameworkElement=>Rendered<T>(w.ModalContent)
            .Single(c=>AutomationProperties.GetAutomationId(c)==id);
        static ComboBox Scope()=>Find<ComboBox>("CoverageBaseline");
        static TextBox Digest(int i)=>Find<TextBox>("BatchDigest"+i);
        static void Help(TextBox input,string expected)
        {
            var tip=input.ToolTip as string;
            Need(tip!=null && tip.Contains(expected) && tip==AutomationProperties.GetHelpText(input),
                "current digest tooltip and accessible description: "+expected);
        }
        string saved=new('a',64),other=new('b',64);
        // Exercise the same change handler without creating a copy or modifying lastCopy.
        var editor=new TextBox{Text=saved};
        var error=new TextBlock();
        MainWindow.WatchBatchDigest(editor,new Border{Child=editor},error,saved);
        Help(editor,"与本次运行保存的摘要相同");
        editor.Clear();Help(editor,"未填写原摘要");
        editor.Text=other;Help(editor,"按填写的摘要");
        editor.Text=other+"!";Help(editor,"64 位十六进制");
        Need(error.Visibility==Visibility.Visible,"invalid digest remains visible");
        editor.Text=" "+saved.ToUpperInvariant()+" ";Help(editor,"与本次运行保存的摘要相同");
        Need(error.Visibility==Visibility.Collapsed,"valid digest clears the error");

        // Display-only paths. No batch, picker or filesystem read is needed.
        string home=Path.Combine(Root,"scratch","batch-selection",Guid.NewGuid().ToString("N"));
        string a=Path.Combine(home,"A"),b=Path.Combine(home,"B");
        const string title="多批复核";
        int picks=0;
        string[] Add(string last)
        {
            Need(last==b && ++picks==1,"add the removed directory once");
            return [a];
        }
        var edit=w.ReviewBatches([new PreviousBatch(a),new PreviousBatch(b,other)],Add);
        await Dialog(title);
        Scope().SelectedIndex=1;
        Digest(0).Text=saved;
        Click(Find<Button>("Batchremove0"));await Dialog(title);
        Need(Scope().SelectedIndex<0 && Digest(0).Text==other,"removed baseline needs a new choice");
        Action("添加批次…");await Dialog(title);
        Need(picks==1 && Scope().SelectedIndex<0 && Digest(1).Text.Length==0,
            "same path restores neither the baseline nor a typed digest");
        Help(Digest(1),"未填写原摘要");
        Action("预检记录");await Dialog(title);
        Need(Scope().SelectedIndex<0 && !edit.IsCompleted,"preflight blocked until explicit selection");
        Click(Find<Button>("Batchup1"));await Dialog(title);
        Need(Scope().SelectedIndex<0 && Digest(0).Text.Length==0 && Digest(1).Text==other,
            "reorder cannot bypass the required selection");
        Scope().SelectedIndex=2;
        Digest(0).Text=saved+"!";
        Action("预检记录");await Dialog(title);
        Need(Scope().SelectedIndex==2 && Find<TextBlock>("BatchError0").IsVisible,"scope survives invalid digest");
        Digest(0).Text=saved;Help(Digest(0),"按填写的摘要");
        Click(Find<Button>("Batchup1"));await Dialog(title);
        Need(Scope().SelectedIndex==1 && Digest(0).Text==other && Digest(1).Text==saved,
            "explicit selection and corrected digests follow reorder");
        Action("取消");
        Need(await edit==null && !w.Veil.IsVisible,"cancel before any preflight");
        Console.WriteLine("PASS  removed baseline stays unset after re-add, digest help follows edits");
    }
}
