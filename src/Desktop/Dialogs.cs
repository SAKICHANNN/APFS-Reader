using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Automation;
using System.Windows.Threading;
using System.Windows.Shell;
using Apfs.Core;
using Apfs.Reader;
namespace Apfs.Desktop;

public partial class MainWindow
{
    TaskCompletionSource<string?>? question;
    CancellationTokenSource? workCancel;
    IInputElement? previousFocus;
    Button? cancelButton;
    bool canCancel;
    bool OverlayOpen=>Veil.Visibility==Visibility.Visible;

    async Task Protect(Func<Task> job)
    {
        try{await job();}
        catch(OperationCanceledException){if(!closed)Toast(BrowserText.Canceled);}
        catch(Exception ex){if(!closed)await ShowFailure(ex);}
    }
    TextBlock Body(string text)=>new(){Text=text,Style=(Style)FindResource("Note"),FontSize=14,LineHeight=23,
        Margin=new Thickness(0,0,0,8),TextWrapping=TextWrapping.Wrap};
    TextBlock Caption(string text)=>new(){Text=text,FontSize=13,FontWeight=FontWeights.SemiBold,
        Margin=new Thickness(0,10,0,7),Foreground=Brush("#344967")};
    static TextBox ValueBox(string value)=>new(){Text=value,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,
        FontSize=13,Foreground=Brush("#233957"),CaretBrush=Brush("#3B76DB"),IsReadOnlyCaretVisible=true,
        VerticalAlignment=VerticalAlignment.Top,Background=Brush("#00000000")};
    Border Facts(params (string label,string value)[] rows)
    {
        var grid=new Grid();
        grid.ColumnDefinitions.Add(new(){Width=new GridLength(105)});
        grid.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        int i=0;
        foreach(var (label,text) in rows)
        {
            grid.RowDefinitions.Add(new(){Height=GridLength.Auto});
            var key=new TextBlock{Text=label,Foreground=Brush("#526883"),FontSize=13,Margin=new Thickness(0,5,8,5),TextWrapping=TextWrapping.Wrap};
            var box=ValueBox(text);
            box.Margin=new Thickness(0,5,0,5);
            AutomationProperties.SetName(box,label);
            Grid.SetRow(key,i);Grid.SetRow(box,i);Grid.SetColumn(box,1);
            grid.Children.Add(key);grid.Children.Add(box);i++;
        }
        return new Border{Background=Brush("#F4F7FB"),Padding=new Thickness(14,10,14,10),CornerRadius=new CornerRadius(9),
            Child=grid,Margin=new Thickness(0,4,0,8)};
    }
    void ShowCard(string title,string icon,bool warning=false)
    {
        if(OverlayOpen)throw new InvalidOperationException(BrowserText.FinishFirst);
        previousFocus=Keyboard.FocusedElement;
        MainSurface.IsEnabled=false;
        ModalContent.Children.Clear();ModalButtons.Children.Clear();
        ModalTitle.Text=title;ModalTitle.ToolTip=title;
        ModalGlyph.Text=icon;ModalGlyph.Foreground=Brush(warning?"#A5530C":"#215ED5");
        ModalGlyphShell.Background=Brush(warning?"#FFF1D8":"#EAF2FF");
        Dismiss.Visibility=Visibility.Visible;
        Notification.Visibility=Visibility.Collapsed;
        Veil.Visibility=Visibility.Visible;
        DialogViewport.ScrollToHome();
        AutomationProperties.SetName(Card,title);
    }
    void HideCard()
    {
        Veil.Visibility=Visibility.Collapsed;
        MainSurface.IsEnabled=true;
        ModalWorkspace.Content=null;
        ModalWorkspace.Visibility=Visibility.Collapsed;DialogViewport.Visibility=Visibility.Visible;
        ModalContent.Children.Clear();ModalButtons.Children.Clear();
        if(previousFocus is UIElement e && e.IsVisible && e.IsEnabled)Keyboard.Focus(e);
        previousFocus=null;
    }
    Button CardButton(string text,bool main,Action action)
    {
        var button=new Button{Content=text,MinWidth=84,Margin=new Thickness(8,4,0,0)};
        if(main)button.Style=(Style)FindResource("Primary");
        button.Click+=(_,_)=>action();
        ModalButtons.Children.Add(button);
        return button;
    }
    Task<string?> Ask(string title,string icon,IEnumerable<UIElement> content,
        (string value,string label)[]? options=null,bool warning=false,FrameworkElement? panel=null,string? primaryAnswer=null)
    {
        ShowCard(title,icon,warning);
        question=new(TaskCreationOptions.RunContinuationsAsynchronously);
        if(panel!=null)
        {
            DialogViewport.Visibility=Visibility.Collapsed;
            ModalWorkspace.Content=panel;ModalWorkspace.Visibility=Visibility.Visible;
        }
        foreach(var element in content)ModalContent.Children.Add(element);
        options??=[("close",BrowserText.Acknowledge)];
        Button? first=null;
        for(int i=0;i<options.Length;i++)
        {
            string answer=options[i].value;
            var b=CardButton(options[i].label,primaryAnswer==null?i==options.Length-1:answer==primaryAnswer,()=>Answer(answer));
            first??=b;
        }
        first?.Focus();
        return question.Task;
    }
    void Answer(string? value)
    {
        if(question is not { } q)return;
        question=null;
        HideCard();
        q.TrySetResult(value);
    }
    void CloseDialog(object sender,RoutedEventArgs e)
    {
        if(workCancel!=null)CancelWork();
        else Answer(null);
    }
    void CancelWork()
    {
        if(workCancel==null || !canCancel)return;
        workCancel.Cancel();
        TaskbarItemInfo.ProgressState=TaskbarItemProgressState.Paused;
        if(cancelButton!=null){cancelButton.Content=BrowserText.Stopping;cancelButton.IsEnabled=false;}
    }
    Task ShowFailure(Exception ex)
    {
        if(OverlayOpen){Toast(Display.Error(ex));return Task.CompletedTask;}
        return Ask(BrowserText.Incomplete,"\uE7BA",[Body(Display.Error(ex))],[("close",BrowserText.Close)],true);
    }
    // Bound pending UI work even if a fast source reports thousands of pages
    // per second. This also prevents old progress leaking into a new dialog.
    sealed class LatestUpdate:IProgress<ScanProgress>
    {
        ScanProgress? last;
        public void Report(ScanProgress update)=>Interlocked.Exchange(ref last,update);
        public ScanProgress? Take()=>Interlocked.Exchange(ref last,null);
    }
    internal async Task<T> Work<T>(string title,string initial,Func<CancellationToken,IProgress<ScanProgress>,Task<T>> run,
        bool cancellable=true,TransferPanel? transfer=null)
    {
        ShowCard(title,"\uE895");
        using var cts=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        workCancel=cts;canCancel=cancellable;
        var step=Body(initial);
        var progress=new ProgressBar{IsIndeterminate=true,Minimum=0,Maximum=1,Height=5,BorderThickness=new Thickness(0),
            Background=Brush("#E2EBF9"),Foreground=Brush("#2264E7"),Margin=new Thickness(0,12,0,11)};
        var counts=Body("");
        counts.FontSize=13;counts.Foreground=Brush("#516783");
        if(transfer!=null)ModalContent.Children.Add(transfer);
        else
        {
            ModalContent.Children.Add(step);ModalContent.Children.Add(progress);ModalContent.Children.Add(counts);
        }
        Dismiss.Visibility=Visibility.Collapsed;
        if(cancellable){cancelButton=CardButton(BrowserText.Cancel,false,CancelWork);cancelButton.Focus();}
        var callback=new LatestUpdate();
        var timer=new DispatcherTimer(DispatcherPriority.Background,Dispatcher){Interval=TimeSpan.FromMilliseconds(100)};
        var elapsed=System.Diagnostics.Stopwatch.StartNew();
        TaskbarItemInfo.ProgressState=TaskbarItemProgressState.Indeterminate;
        string amount="";
        long previous=-1;
        timer.Tick+=(_,_)=>
        {
            if(workCancel!=cts)return;
            if(transfer!=null)
            {
                double? fraction=transfer.Refresh(elapsed.Elapsed,cts.IsCancellationRequested);
                if(cts.IsCancellationRequested)return;
                TaskbarItemInfo.ProgressState=fraction==null?TaskbarItemProgressState.Indeterminate:TaskbarItemProgressState.Normal;
                TaskbarItemInfo.ProgressValue=fraction??0;
                return;
            }
            long seconds=elapsed.ElapsedMilliseconds/1000;
            var p=callback.Take();
            if(p!=null && !cts.IsCancellationRequested)
            {
                step.Text=p.Step;
                if(p.Total is >0)
                {
                    progress.IsIndeterminate=false;
                    progress.Value=Math.Clamp((double)p.Count/p.Total.Value,0,1);
                    TaskbarItemInfo.ProgressState=TaskbarItemProgressState.Normal;
                    TaskbarItemInfo.ProgressValue=progress.Value;
                    amount=p.PercentOnly?$"{progress.Value:P1}":$"{p.Count:N0} / {p.Total:N0}    ·    {progress.Value:P1}";
                }
                else
                {
                    progress.IsIndeterminate=true;
                    TaskbarItemInfo.ProgressState=TaskbarItemProgressState.Indeterminate;
                    amount=p.Count==0?"":BrowserText.Processed(p.Count);
                }
            }
            if(seconds!=previous || p!=null)
            {
                previous=seconds;
                string duration=$"{seconds/3600:00}:{seconds/60%60:00}:{seconds%60:00}";
                counts.Text=(amount.Length>0?amount+"    ·    ":"")+BrowserText.Elapsed+duration;
            }
        };
        timer.Start();
        try{return await run(cts.Token,callback);}
        finally
        {
            timer.Stop();
            TaskbarItemInfo.ProgressState=TaskbarItemProgressState.None;
            TaskbarItemInfo.ProgressValue=0;
            workCancel=null;cancelButton=null;canCancel=false;
            HideCard();
        }
    }
    async Task<T?> Pick<T>(string title,string description,IReadOnlyList<T> items,Func<T,string> label,
        T? initial=null,string? next=null) where T:class
    {
        if(items.Count==0)return null;
        var choices=items.Select(label).ToArray();
        int[] all=Enumerable.Range(0,items.Count).ToArray();
        var shown=all;
        int selected=initial==null?0:Math.Max(0,items.ToList().IndexOf(initial));
        var combo=new ComboBox{ItemsSource=choices,SelectedIndex=selected,Margin=new Thickness(0,7,0,5)};
        AutomationProperties.SetName(combo,title);
        var fields=new List<UIElement>{Body(description)};
        TextBox? filter=null;
        TextBlock? count=null;
        if(items.Count>16)
        {
            filter=new TextBox{MaxLength=200};
            AutomationProperties.SetName(filter,BrowserText.Filter);
            fields.Add(Caption(BrowserText.FilterPrompt));
            fields.Add(new Border{Style=(Style)FindResource("InputShell"),Child=filter,Margin=new(0,0,0,2)});
            count=Body(BrowserText.Total(items.Count));
            count.FontSize=13;
        }
        fields.Add(combo);
        if(count!=null)fields.Add(count);
        var chosen=Ask(title,"\uE81C",fields,[("cancel",BrowserText.Cancel),("ok",next??BrowserText.Continue)]);
        if(filter!=null && count!=null)
        {
            var accept=(Button)ModalButtons.Children[1];
            filter.TextChanged+=(_,_)=>
            {
                string query=filter.Text.Trim();
                combo.IsDropDownOpen=false;
                shown=query.Length==0?all:all.Where(index=>
                    choices[index].Contains(query,StringComparison.OrdinalIgnoreCase)).ToArray();
                combo.ItemsSource=query.Length==0?choices:shown.Select(i=>choices[i]).ToArray();
                combo.SelectedIndex=shown.Length==0?-1:Math.Max(0,Array.IndexOf(shown,selected));
                combo.IsEnabled=accept.IsEnabled=shown.Length>0;
                count.Text=shown.Length==0?BrowserText.FilterEmpty:BrowserText.Matches(shown.Length,items.Count);
            };
            filter.KeyDown+=(_,e)=>
            {
                if(e.Key!=Key.Down || !combo.IsEnabled)return;
                combo.Focus();combo.IsDropDownOpen=true;e.Handled=true;
            };
            filter.Focus();
        }
        string? answer=await chosen;
        return answer=="ok" && combo.SelectedIndex>=0?items[shown[combo.SelectedIndex]]:null;
    }
}
