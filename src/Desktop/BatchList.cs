using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Apfs.Export;
using Apfs.Reader;
using Microsoft.Win32;
namespace Apfs.Desktop;

public partial class MainWindow
{
    PreviousBatch Previous(string folder)=>new(folder,
        string.Equals(folder,lastCopy?.Folder,StringComparison.OrdinalIgnoreCase)?lastCopy!.ManifestSha256:null);

    internal static void WatchBatchDigest(TextBox editor,Border box,TextBlock hint,string? known)
    {
        var normal=box.BorderBrush;
        void Changed()
        {
            var text=editor.Text.Trim();
            bool invalid=text.Length>0 && (text.Length!=64 || !text.All(char.IsAsciiHexDigit));
            hint.Text=invalid?"请输入 64 位十六进制摘要，或明确清空此栏。":"";
            hint.Visibility=VisibleIf(invalid);
            box.BorderBrush=invalid?Brush("#BA570C"):normal;
            string help=invalid?hint.Text:text.Length==0?"未填写原摘要，无法确认记录本身有无变化。":
                text.Equals(known,StringComparison.OrdinalIgnoreCase)?"与本次运行保存的摘要相同。":
                "将按填写的摘要核对记录。";
            editor.ToolTip=help;
            AutomationProperties.SetHelpText(editor,help);
        }
        editor.TextChanged+=(_,_)=>Changed();
        Changed();
    }

    string[] AddBatchFolders(string last)
    {
        var picker=new OpenFolderDialog{Title="选择含「核对记录.jsonl」的批次文件夹，可多选",
            Multiselect=true,DereferenceLinks=false,AddToRecent=false,InitialDirectory=Path.GetDirectoryName(last)??last};
        return picker.ShowDialog(this)==true?picker.FolderNames:[];
    }
    async Task<PreviousBatch[]?> ChooseBatches(CopyPlan? plan,IReadOnlyList<PreviousBatch> start,Func<string,string[]> pickMore,
        CoverageScope? scope=null)
    {
        var rows=start.ToList();
        if(rows.Count is <1 or >Supplement.MaxBatches)throw new ArgumentException("请选择 1 至 16 个旧批次。");
        string? warning=null;
        string? baselineFolder=scope?.Folder;
        // Removing a batch ends that choice even if its path is added again.
        bool reselect=false;
        int focus=-1;
        while(!closed)
        {
            var fields=new List<UIElement>();
            var editors=new List<TextBox>();
            if(warning!=null)
            {
                var note=Body(warning);note.Foreground=Brush("#904610");
                fields.Add(note);
            }
            ComboBox? baseline=null;
            if(plan!=null)
            {
                var summary=Caption($"卷版本 {plan.Catalog.Volume.Xid}    ·    {plan.Files:N0} 个文件"+
                    (plan.ExtraCount!=0?$"    ·    {plan.ExtraCount:N0} 项附加数据":"")+
                    $"    ·    {Display.Size(plan.Bytes)}    ·    {rows.Count} 个旧批次");
                summary.Margin=new Thickness(0,0,0,6);
                summary.TextWrapping=TextWrapping.Wrap;
                fields.Add(summary);
                fields.Add(Body("这一步只读。按顺序采用首个与来源、记录都一致的副本。"));
            }
            else
            {
                var choices=rows.Select((r,i)=>$"仅第 {i+1} 批列出的路径").Prepend("全部批次列出的路径（合并相同项）").ToArray();
                int index=rows.FindIndex(r=>r.Folder==baselineFolder);
                int selected=reselect?-1:baselineFolder==null?0:index>=0?index+1:-1;
                var heading=Caption($"核对范围   ·   已选 {rows.Count} 批");
                heading.Margin=new Thickness(0,0,0,7);
                fields.Add(heading);
                baseline=new ComboBox{ItemsSource=choices,SelectedIndex=selected,HorizontalAlignment=HorizontalAlignment.Stretch,
                    Height=37,Margin=new Thickness(0,0,8,8)};
                AutomationProperties.SetAutomationId(baseline,"CoverageBaseline");
                AutomationProperties.SetName(baseline,"核对范围");
                fields.Add(baseline);
                if(reselect)
                {
                    var note=Body("原基准批次已移出。请重新选择核对范围。");
                    note.Foreground=Brush("#904610");
                    baseline.SelectionChanged+=(_,_)=>note.Visibility=VisibleIf(baseline.SelectedIndex<0);
                    fields.Add(note);
                }
                fields.Add(Body("只预检所选记录。其他批次可为相同路径提供备选副本。未列出的路径和原盘不在核对范围内。"));
            }
            for(int i=0;i<rows.Count;i++)
            {
                int n=i;
                var row=rows[i];
                var heading=new DockPanel{LastChildFill=true,Margin=new Thickness(0,0,0,4)};
                void Option(string text,string key)
                {
                    var button=new Button{Content=text,Style=(Style)FindResource("Flat"),Foreground=Brush("#285DA8")};
                    AutomationProperties.SetName(button,$"第 {n+1} 批，{text}");
                    AutomationProperties.SetAutomationId(button,$"Batch{key}{n}");
                    button.Click+=(_,_)=>Answer(key+n);
                    DockPanel.SetDock(button,Dock.Right);
                    heading.Children.Add(button);
                }
                if(rows.Count>1)Option("移出列表","remove");
                if(i>0)Option("上移","up");
                var title=Caption($"第 {i+1} 批   ·   核对记录 SHA-256（可选）");
                title.TextWrapping=TextWrapping.Wrap;
                heading.Children.Add(title);
                var path=ValueBox(row.Folder);
                path.Margin=new Thickness(0,0,0,6);
                AutomationProperties.SetName(path,$"第 {i+1} 批文件夹");
                var box=DigestInput($"第 {i+1} 批的旧记录 SHA-256，可选",row.Expected??"",out var editor);
                AutomationProperties.SetAutomationId(editor,"BatchDigest"+i);
                box.Margin=new Thickness(0,1,0,0);
                box.Padding=new Thickness(4,3,4,3);
                editor.FontSize=11.8;
                var hint=Body("");
                hint.Foreground=Brush("#924509");
                hint.FontSize=13;
                hint.Margin=new Thickness(0,4,0,0);
                AutomationProperties.SetLiveSetting(hint,AutomationLiveSetting.Polite);
                AutomationProperties.SetAutomationId(hint,"BatchError"+i);
                WatchBatchDigest(editor,box,hint,Previous(row.Folder).Expected);
                editors.Add(editor);
                fields.Add(new Border{CornerRadius=new CornerRadius(9),BorderThickness=new Thickness(1),
                    BorderBrush=Brush("#DBE5F2"),Padding=new Thickness(13,2,13,12),Margin=new Thickness(0,4,4,6),
                    Child=new StackPanel{Children={heading,path,box,hint}}});
            }
            fields.Add(Body("可填写独立保存的记录摘要。留空时无法确认记录本身有无变化。"+
                (plan==null?"首次预检不读取副本正文。":"后续批次中重复的内容不会再读。")));
            string next=plan==null?"预检记录":"开始核对";
            var prompt=Ask(plan==null?"多批复核":"核对并补拷","\uE9D5",fields,rows.Count<Supplement.MaxBatches?
                [("cancel","取消"),("more","添加批次…"),("start",next)]:
                [("cancel","取消"),("start",next)]);
            if(focus>=0 && focus<editors.Count)
            {
                var editor=editors[focus];
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Loaded);
                if(editor.IsVisible)
                {
                    editor.Focus();
                    editor.BringIntoView(new Rect(0,0,editor.ActualWidth,editor.ActualHeight+39));
                }
            }
            string? choice=await prompt;
            if(choice==null || choice=="cancel")return null;
            warning=null;focus=-1;
            for(int i=0;i<rows.Count;i++)
            {
                var text=editors[i].Text.Trim();
                rows[i]=rows[i] with {Expected=text.Length==0?null:text};
            }
            if(baseline is {SelectedIndex:>=0})
            {
                reselect=false;
                baselineFolder=baseline.SelectedIndex==0?null:rows[baseline.SelectedIndex-1].Folder;
            }
            if(choice=="start")
            {
                if(baseline is {SelectedIndex:<0})
                {
                    if(!reselect)warning="请重新选择核对范围。";
                    continue;
                }
                int bad=rows.FindIndex(x=>x.Expected is {} h && (h.Length!=64 || !h.All(char.IsAsciiHexDigit)));
                if(bad<0)
                {
                    if(scope!=null)scope.Folder=baselineFolder;
                    return rows.ToArray();
                }
                focus=bad;
            }
            else if(choice=="more")
            {
                string[] paths=pickMore(rows[^1].Folder);
                if(paths.Length==0)continue;
                var seen=new HashSet<string>(rows.Select(r=>r.Folder),StringComparer.OrdinalIgnoreCase);
                if(paths.Any(path=>!seen.Add(path)))
                    warning="选择中有重复的文件夹，本次未添加。请只选还未列出的批次。";
                else if(paths.Length+rows.Count>Supplement.MaxBatches)
                    warning=$"最多核对 {Supplement.MaxBatches} 批。本次未添加，请减少选择。";
                else
                {
                    focus=rows.Count;
                    rows.AddRange(paths.Select(Previous));
                }
            }
            else if(choice.StartsWith("up",StringComparison.Ordinal))
            {
                int n=int.Parse(choice[2..]);
                (rows[n-1],rows[n])=(rows[n],rows[n-1]);
                focus=n-1;
            }
            else if(choice.StartsWith("remove",StringComparison.Ordinal))
            {
                int n=int.Parse(choice[6..]);
                if(scope!=null && rows[n].Folder==baselineFolder)
                {
                    reselect=true;
                    baselineFolder=null;
                }
                rows.RemoveAt(n);
                focus=Math.Min(n,rows.Count-1);
            }
        }
        return null;
    }
}
