using Apfs.Core;
using Apfs.Export;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
namespace Apfs.Desktop;

public sealed class SourceLabel:IValueConverter
{
    public object Convert(object value,Type targetType,object parameter,CultureInfo culture)
        =>value is string text?DirectoryIndex.Label(text):"";
    public object ConvertBack(object value,Type targetType,object parameter,CultureInfo culture)
        =>throw new NotSupportedException();
}

public partial class EntryPanel:UserControl
{
    public EntryPanel(){InitializeComponent();}
    internal ScrollViewer? Scroll=>Pages.Template?.FindName("Viewport",Pages) as ScrollViewer;
    internal Entry? Selected=>Paths.SelectedItem as Entry;
    internal event Action? LocateSelection;
    internal void Bind(Entry entry)
    {
        if(entry.Kind!=EntryKind.File)return;
        NamesSection.Visibility=Visibility.Visible;
        NamesHeading.Text=$"同一对象的可见路径  ·  {entry.VisibleNames:N0}";
        if(entry.LinkCountDiffers)
        {
            NamesNote.Foreground=(System.Windows.Media.Brush)FindResource("Amber");
            NamesNote.Text="记录的链接数与当前可见路径数不符。还有未显示的名字或记录不完整的可能。";
        }
        else NamesNote.Text=entry.VisibleNames>1?"这些路径指向同一个文件对象。请另外保留独立副本。":
            "按同一卷版本的文件对象编号确认。内容相同的其他文件不并入这里。";
        Paths.Height=49*Math.Min(entry.VisibleNames,3)+1;
        if(entry.VisibleNames<=3)ScrollViewer.SetVerticalScrollBarVisibility(Paths,ScrollBarVisibility.Disabled);
        Paths.ItemsSource=entry.FileNames;
        Paths.SelectedItem=entry;
        Locate.Click+=(_,_)=>LocateSelection?.Invoke();
    }
    void PageChanged(object sender,SelectionChangedEventArgs e)
    {
        if(sender!=e.OriginalSource || !IsLoaded)return;
        Scroll?.ScrollToTop();
        if(Pages.SelectedIndex==2 && Selected!=null)Paths.ScrollIntoView(Selected);
    }
    void NameSelected(object sender,SelectionChangedEventArgs e)=>Locate.IsEnabled=Selected!=null;
    void NameKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Enter && Selected!=null){e.Handled=true;LocateSelection?.Invoke();}
    }
    void NameDoubleClick(object sender,MouseButtonEventArgs e)
    {
        if(e.ChangedButton!=MouseButton.Left || e.OriginalSource is not DependencyObject child ||
            ItemsControl.ContainerFromElement(Paths,child) is not ListBoxItem {Content:Entry item})return;
        Paths.SelectedItem=item;e.Handled=true;LocateSelection?.Invoke();
    }
}
