using System.IO;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
namespace Apfs.Desktop;

public partial class MainWindow
{
    // A located result needs one path identity, never the previous row list
    // or the whole selection. Replace and ReleaseSession clear both stacks.
    sealed record SearchReturn(Entry Hit,string Text,int Scope,int Filter,string Column,ListSortDirection Order);
    readonly Stack<(Entry Folder,SearchReturn? Query)> history=new();
    readonly Stack<Entry> ahead=new();
    CancellationTokenSource? listingRequest;
    readonly AddressQuery addressQuery=new();
    bool suppress;
    string sort="Name";
    ListSortDirection direction=ListSortDirection.Ascending;
    IReadOnlyList<FileRow> Selected=>Listing.SelectedItems.Cast<FileRow>().ToList();
    bool Whole=>BrowseScope.SelectedIndex==1 && Filtering;
    bool Filtering=>!string.IsNullOrWhiteSpace(Search.Text)||TypeFilter.SelectedIndex>0;
    internal Task PendingListing {get;private set;}=Task.CompletedTask;
    void ClearListingState()
    {
        suppress=true;Search.Text="";TypeFilter.SelectedIndex=0;BrowseScope.SelectedIndex=0;suppress=false;
        Watermark.Visibility=Visibility.Visible;ClearQuery.Visibility=Visibility.Collapsed;
    }
    void ReflowColumns()
    {
        if(!initialized)return;
        FolderColumn.Visibility=VisibleIf(Whole);
        DateColumn.Visibility=VisibleIf(Whole?ActualWidth>=1040:ActualWidth>=840);
        int width=UiLanguage.English?(Whole && ActualWidth<820?128:148):ActualWidth<1000?105:136;
        if(Listing.Columns[4].Width.Value!=width)Listing.Columns[4].Width=new DataGridLength(width);
    }
    void StopSearch()
    {
        addressQuery.Cancel();
        CancelReveal();
        DismissMedia();
        var prior=listingRequest;
        listingRequest=null;
        prior?.Cancel();
    }
    Task RelistAsync(bool debounce=false,bool reorder=false,Entry? highlight=null)
    {
        PendingListing=UpdateListingAsync(debounce,reorder,highlight);
        return PendingListing;
    }
    async Task UpdateListingAsync(bool debounce,bool reorder,Entry? highlight)
    {
        StopSearch();
        if(Current is not { } c || here==null || Reader?.Failed!=false)return;
        var folder=here;
        UpdateWarning(c,false);
        using var pending=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        listingRequest=pending;
        var ct=pending.Token;
        PrevButton.IsEnabled=history.Count>0||Filtering;
        NextButton.IsEnabled=ahead.Count>0&&!Filtering;
        UpButton.IsEnabled=here.Parent!=null||Filtering;
        string shownPath=IndexPathText.Display(here.Path);
        if(!Equals(Address.ToolTip,shownPath))UpdateAddress(here,shownPath);
        string address=Address.Text;
        int highlightIndex=-1;
        Watermark.Visibility=VisibleIf(Search.Text.Length==0);
        ClearQuery.Visibility=VisibleIf(Search.Text.Length>0 || TypeFilter.SelectedIndex>0);
        ListingTitle.Text=Whole?BrowserText.VolumeSearch:here.Parent==null?BrowserText.Root:IndexPathText.Display(here.Name);
        ListingTitle.ToolTip=Whole?BrowserText.SearchingVolume:shownPath;
        ListingCount.Text=Filtering?BrowserText.Searching:BrowserText.Reading;
        string phrase=Search.Text;
        TypeFilterKind filter=(TypeFilterKind)Math.Max(0,TypeFilter.SelectedIndex);
        string column=sort;
        var order=direction;
        bool global=Whole;
        // Sorting reorders the same row instances. A fresh search, navigation or
        // catalog switch always creates new rows, even for identical paths.
        var source=reorder?Listing.ItemsSource as List<FileRow>:null;
        var snapshot=source?.ToList();
        if(source==null)
        {
            Listing.IsEnabled=false;
            if(Listing.SelectedItems.Count!=0)Listing.UnselectAll();
        }
        CopyButton.IsEnabled=false;DetailsButton.IsEnabled=false;LocateButton.IsEnabled=false;
        try
        {
            if(debounce)await Task.Delay(105,ct);
            var result=await Task.Run(()=>
            {
                ct.ThrowIfCancellationRequested();
                c.Verify(false,ct);
                var rows=snapshot??FileRow.List(c,folder,phrase,filter,column,order,ct,global);
                if(snapshot!=null)FileRow.Sort(rows,column,order,ct);
                if(highlight!=null)
                    for(int i=0;i<rows.Count;i++)
                    {
                        if((i&255)==0)ct.ThrowIfCancellationRequested();
                        if(rows[i].Entry==highlight){highlightIndex=i;break;}
                    }
                c.Verify(false,ct);
                return rows;
            },ct);
            if(ct.IsCancellationRequested || listingRequest!=pending || c.Faulted || c!=Current || folder!=here)return;
            if(source!=null)
            {
                if(Listing.ItemsSource!=source)return;
                // One view reset lets DataGrid remap the selection as ranges.
                // Re-adding SelectedItems individually rescans large lists.
                // Read the latest cell here: the user may have moved while sorting.
                var cell=Listing.CurrentCell;
                bool focused=Listing.IsKeyboardFocusWithin && Keyboard.FocusedElement is DataGridCell old &&
                    old.DataContext==cell.Item && old.Column==cell.Column;
                for(int i=0;i<result.Count;i++)source[i]=result[i];
                Listing.Items.Refresh();
                if(cell.IsValid && cell.Item is FileRow)Listing.CurrentCell=cell;
                var anchor=cell.Item as FileRow ?? Listing.SelectedItem as FileRow;
                if(anchor!=null && Listing.IsVisible)Listing.ScrollIntoView(anchor);
                if(focused)_=Dispatcher.InvokeAsync(()=>RestoreSortedFocus(cell,source),
                    System.Windows.Threading.DispatcherPriority.ContextIdle);
            }
            else
            {
                Listing.ItemsSource=result;
                // WPF clears column indicators on a new ItemsSource. Rows
                // have already been sorted off-thread by this exact request.
                SetListingOrder(column,order);
            }
            ReflowColumns();
            ListingCount.Text=BrowserText.ItemCount(result.Count);
            NoItems.Visibility=VisibleIf(result.Count==0);
            EmptyText.Text=!Filtering?BrowserText.EmptyFolder:global?BrowserText.NoResults:
                BrowserText.TryWholeVolume;
            if(source==null && result.Count>0 && Listing.IsVisible)
            {
                if(highlightIndex>=0 && Address.Text==address && Address.IsEnabled && !OverlayOpen)
                {
                    Listing.SelectedIndex=highlightIndex;
                    Listing.CurrentCell=new DataGridCellInfo(result[highlightIndex],Listing.Columns[0]);
                    Listing.ScrollIntoView(result[highlightIndex]);
                }
                else Listing.ScrollIntoView(result[0]);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            if(!ct.IsCancellationRequested)
            {
                Listing.ItemsSource=null;ListingCount.Text=BrowserText.ListingFailed;Toast(Display.Error(ex));
            }
        }
        finally
        {
            if(listingRequest==pending)
            {
                listingRequest=null;Listing.IsEnabled=true;
                SelectionChanged(this,null!);
            }
        }
    }
    void RestoreSortedFocus(DataGridCellInfo cell,List<FileRow> source)
    {
        // Recycling can return focus to the window after Refresh. Let queued
        // input run first and never move focus away from a new target.
        if(closed || !IsActive || Keyboard.FocusedElement!=this || !Listing.IsVisible || !Listing.IsEnabled ||
            Reader?.Failed!=false || listingRequest!=null || Listing.ItemsSource!=source || !Listing.CurrentCell.Equals(cell))return;
        for(DependencyObject? child=cell.Column.GetCellContent(cell.Item);child is Visual;child=VisualTreeHelper.GetParent(child))
        {
            if(child is not DataGridCell target)continue;
            if(target.DataContext==cell.Item && target.Column==cell.Column && target.IsVisible)target.Focus();
            return;
        }
    }
    void SelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!initialized||Listing==null)return;
        CancelReveal();
        DismissMedia();
        pathRequest++;
        int n=Listing.SelectedItems.Count;
        DetailsButton.IsEnabled=n==1 && listingRequest==null;
        LocateButton.Visibility=VisibleIf(Filtering && n==1 && Reader?.Failed==false);
        LocateButton.IsEnabled=DetailsButton.IsEnabled && Filtering;
        UpdateListingMenu();
        bool copy=false;int folders=0;long size=0;
        foreach(FileRow row in Listing.SelectedItems)
        {
            var item=row.Entry;
            if(item.IsFolder)folders++;
            if(item.Readable)size+=item.Length;
            copy|=item.Readable||item.IsFolder;
        }
        CopyButton.IsEnabled=copy && Reader?.Failed==false && listingRequest==null;
        bool canSave=CopyButton.IsEnabled;
        var main=(Style)FindResource("Primary");
        var normal=(Style)FindResource(typeof(Button));
        AttachButton.Style=ExplorerButton.Style=canSave?normal:main;
        if(Reader?.Failed==true)
        {
            SelectionSummary.Text=BrowserText.ReadingHalted;
            SelectionNote.Text=BrowserText.Reopen;
            SelectionSummary.ToolTip=SelectionSummary.Text;
            SelectionNote.ToolTip=SelectionNote.Text;
            return;
        }
        SelectionSummary.Text=n switch
        {
            0=>BrowserText.SelectEntry,
            1=>((FileRow)Listing.SelectedItems[0]!).DisplayName,
            _=>BrowserText.SelectionCount(n)+(folders>0?BrowserText.FolderCount(folders):$"   ·   {Display.Size(size)}")
        };
        SelectionSummary.ToolTip=SelectionSummary.Text+(CopyVolumeMenu.IsEnabled?BrowserText.CopyVolumeTip:"")+
            (CopyDriveMenu.IsEnabled?(Reader?.Mount?.UsesFolder==true?BrowserText.CopyFolderTip:BrowserText.CopyDriveTip):"");
        SelectionNote.Text=n switch
        {
            0=>Reader?.Mount is {Ready:true}?BrowserText.ExplorerCopyTip:BrowserText.OpenItemHint,
            1=>((FileRow)Listing.SelectedItems[0]!).Note,
            _=>BrowserText.VerifiedTree
        };
        SelectionNote.ToolTip=SelectionNote.Text;
    }
    async void LocateResult(object sender,RoutedEventArgs e)
    {
        if(LocateButton.IsEnabled && Selected is [var row])await LocateSearchResult(row.Entry);
    }
    async Task LocateSearchResult(Entry hit)
    {
        if(closed || closing || OverlayOpen || listingRequest!=null || !Filtering || here==null ||
            Reader?.Failed!=false || Current is not {} catalog || hit.Parent is not {} parent ||
            catalog.Find(hit.Path)!=hit)return;
        // A local search or a root-level hit can lead to the very same folder.
        history.Push((here,new(hit,Search.Text,BrowseScope.SelectedIndex,TypeFilter.SelectedIndex,sort,direction)));
        ahead.Clear();
        await FocusLocated(Go(parent,remember:false,highlight:hit),hit);
    }
    async Task FocusLocated(Task task,Entry hit)
    {
        var catalog=Current;
        var folder=here;
        var focus=Keyboard.FocusedElement;
        await task;
        if(!closed && !closing && IsActive && !OverlayOpen && Reader?.Failed==false &&
            Current==catalog && here==folder && PendingListing==task && Listing.SelectedItem is FileRow row && row.Entry==hit &&
            Keyboard.FocusedElement==focus && !Search.IsKeyboardFocusWithin && !Address.IsKeyboardFocusWithin)
            Listing.Focus();
    }
    async void SortListing(object sender,DataGridSortingEventArgs e)
    {
        e.Handled=true;
        await OrderByColumn(e.Column);
    }
    internal Task OrderByColumn(DataGridColumn by)
    {
        if(!Listing.IsEnabled || Reader?.Failed!=false)return Task.CompletedTask;
        string key=by.SortMemberPath;
        SetListingOrder(key,sort==key && direction==ListSortDirection.Ascending?
            ListSortDirection.Descending:ListSortDirection.Ascending);
        return RelistAsync(reorder:true);
    }
    void SetListingOrder(string key,ListSortDirection order)
    {
        sort=key;direction=order;
        foreach(var col in Listing.Columns)col.SortDirection=col.SortMemberPath==key?direction:null;
    }
    async void ScopeChanged(object sender,SelectionChangedEventArgs e)
    {
        if(initialized && !suppress && Filtering)await RelistAsync();
    }
    async void SearchChanged(object sender,TextChangedEventArgs e)
    {
        if(initialized && !suppress)await RelistAsync(true);
    }
    async void FilterChanged(object sender,SelectionChangedEventArgs e)
    {
        if(initialized && !suppress)await RelistAsync();
    }
    void AddressFocus(object sender,KeyboardFocusChangedEventArgs e)=>Dispatcher.BeginInvoke(Address.SelectAll);
    void UpdateAddress(Entry folder,string? shown=null)
    {
        shown??=IndexPathText.Display(folder.Path);
        if(Address.Text!=shown)Address.Text=shown;
        Address.ToolTip=shown;
        Address.CaretIndex=Address.Text.Length;
        // ScrollToEnd flushes pending layout, including a virtualized grid.
        // Never force layout on a search keystroke or while editing a path.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle,()=>
        {
            if(here==folder && Address.IsVisible && !Address.IsKeyboardFocusWithin && Address.Text==shown)
                Address.ScrollToEnd();
        });
    }
    void AddressBlur(object sender,KeyboardFocusChangedEventArgs e)
    {
        addressQuery.Cancel();
        if(here!=null)UpdateAddress(here);
    }
    void AddressKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Escape){AddressBlur(sender,null!);Listing.Focus();e.Handled=true;return;}
        if(e.Key!=Key.Enter)return;
        e.Handled=true;
        if(e.IsRepeat || closed || closing || OverlayOpen || Current is not {} catalog ||
            Reader is not {Failed:false} session)return;
        addressQuery.Cancel();
        string text=Address.Text;
        MountedVolumes? mount=null;
        if(text.Length>=2 && text[1]==':')
        {
            if(session.Mount is not {Ready:true} m){Toast(BrowserText.WrongDrive);return;}
            if(text.Length>2 && text[2] is not ('\\' or '/')){Toast(BrowserText.AbsolutePath);return;}
            mount=m;
            if(m.Reference is {} other && m.Comparison is {} pair && text.StartsWith(other.Letter+":",StringComparison.OrdinalIgnoreCase))
            {
                string referencePath=text.Length==2?@"\":text[2..];
                PendingListing=Protect(()=>RevealReference(m,pair,referencePath));
                return;
            }
            if(AddressQuery.InMount(m.Root,text) is not {} relative)
            {Toast(BrowserText.WrongDrive);return;}
            text=relative;
        }
        bool Active()=>!closed && !closing && !OverlayOpen && Reader==session && !session.Failed &&
            Current==catalog && !catalog.Faulted && (mount==null || session.Mount==mount && mount.Ready);
        PendingListing=Protect(()=>addressQuery.Run(Address,ct=>
        {
            var hit=AddressQuery.Resolve(text,mode=>PathLookup.For(catalog.Root,mode,ct)(text),e=>e.Path,ct);
            ct.ThrowIfCancellationRequested();
            if(hit.Item!=null)mount?.Check();
            return hit;
        },Active,async hit=>
        {
            if(hit.Item is not {} entry)
            {
                Address.SelectAll();Toast(hit.Problem??BrowserText.PathMissing);return;
            }
            if(entry.IsFolder || hit.Ambiguous)
            {
                // A collision never opens a file. Show the exact display row
                // in its folder so the user can inspect the original first.
                var task=entry.IsFolder?Go(entry):Go(entry.Parent!,highlight:entry);
                string address=Address.Text;
                await task;
                if(!Active() || PendingListing!=task || !Address.IsEnabled || !Address.IsVisible || Address.Text!=address)return;
                if(hit.Ambiguous)Toast(AddressQuery.Notice);
            }
            else await Details(entry);
            if(Active() && Listing.IsVisible && Listing.IsEnabled)Listing.Focus();
        },Toast,lifetime.Token));
    }
    async void SearchKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Escape){e.Handled=true;await ResetSearch();}
        if(e.Key==Key.Enter){e.Handled=true;await RelistAsync();Listing.Focus();}
    }
    async Task ResetSearch()
    {
        ClearListingState();
        await RelistAsync();Listing.Focus();
    }
    async void ClearFilter(object sender,RoutedEventArgs e)=>await ResetSearch();
    internal Task Go(Entry target,bool remember=true,Entry? highlight=null)
    {
        if(!target.IsFolder || Current==null)return Task.CompletedTask;
        Current.RequireEntry(target);
        if(remember && here!=null && here!=target){history.Push((here,null));ahead.Clear();}
        here=target;ClearListingState();
        return RelistAsync(highlight:highlight);
    }
    async void Back(object sender,RoutedEventArgs e)
    {
        if(Filtering){await ResetSearch();return;}
        if(here==null || Reader?.Failed!=false || Current is not {} catalog || !history.TryPop(out var previous) ||
            catalog.Find(previous.Folder.Path)!=previous.Folder)return;
        if(here!=previous.Folder)ahead.Push(here);
        if(previous.Query is not {} query || catalog.Find(query.Hit.Path)!=query.Hit ||
            query.Filter>=TypeFilter.Items.Count)
        {
            await Go(previous.Folder,false);
            return;
        }
        here=previous.Folder;
        suppress=true;
        try
        {
            Search.Text=query.Text;
            BrowseScope.SelectedIndex=query.Scope;
            TypeFilter.SelectedIndex=query.Filter;
            SetListingOrder(query.Column,query.Order);
        }
        finally{suppress=false;}
        // Re-run the query against the current catalog. Only the winning
        // listing can select and scroll to the exact entry if still present.
        await FocusLocated(RelistAsync(highlight:query.Hit),query.Hit);
    }
    async void Next(object sender,RoutedEventArgs e)
    {
        if(Filtering || here==null || Reader?.Failed!=false || !ahead.TryPop(out var next))return;
        history.Push((here,null));await Go(next,false);
    }
    internal bool TryHistoryKey(Key key,ModifierKeys modifiers)
    {
        if(modifiers!=ModifierKeys.Alt || key is not (Key.Left or Key.Right))return false;
        var button=key==Key.Left?PrevButton:NextButton;
        if(button.IsEnabled)button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return true;
    }
    async void Up(object sender,RoutedEventArgs e)
    {
        if(Filtering){await ResetSearch();return;}
        if(here?.Parent is { } p)await Go(p);
    }
    async void GoRoot(object sender,RoutedEventArgs e){if(Current!=null)await Go(Current.Root);}
    static DataGridRow? RowAt(object target)
    {
        for(DependencyObject? current=target as DependencyObject;current is Visual;current=VisualTreeHelper.GetParent(current))
            if(current is DataGridRow row)return row;
        return null;
    }
    void RightClick(object sender,MouseButtonEventArgs e)
    {
        var row=RowAt(e.OriginalSource);
        if(row==null){Listing.UnselectAll();return;}
        if(!row.IsSelected)Listing.SelectedItem=row.Item;
    }
    void DoubleClick(object sender,MouseButtonEventArgs e)
    {
        if(e.ChangedButton==MouseButton.Left && RowAt(e.OriginalSource) is {Item:FileRow row})
        {
            Listing.SelectedItem=row;
            e.Handled=true;
            OpenEntry(sender,e);
        }
    }
    async void OpenEntry(object sender,RoutedEventArgs e)
    {
        if(Selected is not [var row] || OverlayOpen)return;
        if(row.Entry.IsFolder)await Go(row.Entry);
        else await Details(row.Entry);
    }
    async void EntryDetails(object sender,RoutedEventArgs e)
    {if(Selected is [var row] && !OverlayOpen)await Details(row.Entry);}
    void ListingKey(object sender,KeyEventArgs e)
    {
        if(TryRevealKey(e.Key,Keyboard.Modifiers,e.IsRepeat)){e.Handled=true;}
        else if(e.Key==Key.Escape && Filtering){ClearFilter(sender,e);e.Handled=true;}
        else if(e.Key==Key.Enter){OpenEntry(sender,e);e.Handled=true;}
        else if(e.Key==Key.Back){Up(sender,e);e.Handled=true;}
        else if(TryPathKey(e.Key,Keyboard.Modifiers))e.Handled=true;
    }
    internal bool HandleOverlayKey(Key key,ModifierKeys modifiers,bool repeat)
    {
        var panel=ModalWorkspace.Content as CoveragePanel;
        if(key==Key.Escape)
        {
            // Holding Escape through cancellation must not dismiss the new
            // partial results or the dialog which follows an interruption.
            if(repeat)return true;
            var dropdown=panel?.Filter.IsDropDownOpen==true?panel.Filter:
                ModalContent.Children.OfType<ComboBox>().FirstOrDefault(c=>c.IsDropDownOpen);
            if(dropdown!=null)dropdown.IsDropDownOpen=false;
            else CloseDialog(this,new RoutedEventArgs());
            return true;
        }
        if(panel!=null && key==Key.F && modifiers==ModifierKeys.Control)
        {
            panel.Filter.IsDropDownOpen=false;
            panel.Query.Focus();
            panel.Query.SelectAll();
            return true;
        }
        return false;
    }

    void WindowKey(object sender,KeyEventArgs e)
    {
        var key=e.Key==Key.System?e.SystemKey:e.Key;
        if(OverlayOpen)
        {
            if(HandleOverlayKey(key,Keyboard.Modifiers,e.IsRepeat))e.Handled=true;
            return;
        }
        if(key==Key.M && Keyboard.Modifiers==ModifierKeys.Control)
        {
            e.Handled=true;
            if(!e.IsRepeat)OpenDrives(this,new());
            return;
        }
        if(key==Key.Escape && revealRequest!=null){CancelReveal(user:true);e.Handled=true;return;}
        if(Offline.IsVisible)
        {
            if(key==Key.Escape && !Offline.Filter.IsDropDownOpen && !Offline.Address.IsKeyboardFocusWithin)
            {
                if(!Offline.ResetFilter())CloseIndex();
                e.Handled=true;
            }
            else if(Keyboard.Modifiers==ModifierKeys.Control && key==Key.F){Offline.Query.Focus();Offline.Query.SelectAll();e.Handled=true;}
            else if(Keyboard.Modifiers==ModifierKeys.Control && key==Key.L){Offline.Address.Focus();Offline.Address.SelectAll();e.Handled=true;}
            else if(Keyboard.Modifiers==ModifierKeys.Alt && key==Key.Up){Offline.ParentFolder();e.Handled=true;}
            else if(Offline.TryHistoryKey(key,Keyboard.Modifiers))e.Handled=true;
            else if(Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift) && key==Key.I){PickIndex(this,e);e.Handled=true;}
            return;
        }
        if(Local.IsVisible)
        {
            if(key==Key.Escape){CloseLocal();e.Handled=true;}
            if(Keyboard.Modifiers==ModifierKeys.Control && key==Key.F){Local.Query.Focus();Local.Query.SelectAll();e.Handled=true;}
            return;
        }
        if(Differences.IsVisible)
        {
            if(key==Key.Escape){CloseDifferences();e.Handled=true;}
            if(Keyboard.Modifiers==ModifierKeys.Control && key==Key.F){Differences.Query.Focus();Differences.Query.SelectAll();e.Handled=true;}
            return;
        }
        if(Review.IsVisible)
        {
            if(key==Key.Escape){CloseReview();e.Handled=true;}
            if(Keyboard.Modifiers==ModifierKeys.Control && key==Key.F){Review.Query.Focus();Review.Query.SelectAll();e.Handled=true;}
            return;
        }
        if(key==Key.F1){ShowHelp(this,e);e.Handled=true;return;}
        if(key==Key.F5){Refresh(this,e);e.Handled=true;return;}
        if(Keyboard.Modifiers==ModifierKeys.Control && key==Key.O){OpenImage(this,e);e.Handled=true;return;}
        if(Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift) && key==Key.O){OpenBundle(this,e);e.Handled=true;return;}
        if(Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift) && key==Key.V){ChooseAudit(this,e);e.Handled=true;return;}
        if(Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift) && key==Key.I){PickIndex(this,e);e.Handled=true;return;}
        if(Current==null || BrowserPage.Visibility!=Visibility.Visible)return;
        if(Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift) && key==Key.S){SaveIndex(this,e);e.Handled=true;return;}
        if(TryLocalKey(key,Keyboard.Modifiers)){e.Handled=true;return;}
        if(Reader?.Failed!=false)return;
        if(Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift) && key==Key.H){OpenReview(this,e);e.Handled=true;return;}
        if(Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift) && key==Key.D){OpenDifferences(this,e);e.Handled=true;return;}
        if(key==Key.F && (Keyboard.Modifiers==ModifierKeys.Control || Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift)))
        {
            if(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))BrowseScope.SelectedIndex=1;
            Search.Focus();Search.SelectAll();e.Handled=true;
        }
        else if(Keyboard.Modifiers==ModifierKeys.Control && key==Key.L){Address.Focus();Address.SelectAll();e.Handled=true;}
        else if(TryHistoryKey(key,Keyboard.Modifiers))e.Handled=true;
        else if(Keyboard.Modifiers==ModifierKeys.Alt)
        {
            if(key==Key.Up)Up(this,e);
            else if(key==Key.Enter)EntryDetails(this,e);
            else return;
            e.Handled=true;
        }
    }
}
