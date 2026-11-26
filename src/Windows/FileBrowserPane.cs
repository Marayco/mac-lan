using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace MacDow.Windows;

// One independently navigable side of Files. The window owns all asynchronous work.
internal sealed class FileBrowserPane : Border
{
    sealed record FileRow(BrowserEntry Entry)
    {
        public string Name => Entry.Name;
        public string Path => Entry.Path;
        public ImageSource Icon => BrowserIconCache.GetIcon(Entry.Name,Entry.Folder);
        public string Size => Entry.Folder ? "Folder" : FormatBytes(Entry.Bytes);
        public string Modified => Entry.Modified?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "";
    }

    readonly bool mac;
    readonly TextBox address=new(){MinWidth=0,FontFamily=new FontFamily("Cascadia Mono, Consolas"),FontSize=13};
    readonly TextBox filter=new(){MinWidth=0,FontSize=13};
    readonly ListView files=new(){SelectionMode=SelectionMode.Extended,Background=Brushes.Transparent,BorderThickness=new Thickness(0),Foreground=Glass.Ink,FontSize=14};
    readonly TextBlock summary=new(){Foreground=Glass.Muted,FontSize=12,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(12,8,12,8)};
    readonly TextBlock empty=new(){Foreground=Glass.Muted,TextWrapping=TextWrapping.Wrap,TextAlignment=TextAlignment.Center,MaxWidth=340,Margin=new Thickness(26),VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center,IsHitTestVisible=false};
    readonly List<Button> navigation=[];
    readonly Button back,forward,up,locations,favorite;
    readonly BrowserFavorites favorites;
    readonly ContextMenu locationsMenu=new(){Placement=PlacementMode.Bottom,MinWidth=204,MaxWidth=380,MaxHeight=Math.Min(520,SystemParameters.WorkArea.Height*.7)};
    IReadOnlyList<string> favoritePaths=[];
    string? favoritesScope;
    bool removingFavorite;
    readonly List<string> history=[];
    int historyIndex=-1;
    int? requestedHistoryIndex;
    readonly GridViewColumn nameColumn,sizeColumn,modifiedColumn;
    IReadOnlyList<BrowserEntry> entries=[];
    bool available,busy,loading,more,hasListing;
    string unavailableMessage="",error="";

    public event Action<string>? Navigate;
    public event Action? SelectionChanged;
    public event Action<string[]>? FilesDropped;
    public string CurrentPath {get;private set;}="";
    public bool HasListing=>available&&hasListing&&!loading;
    public IReadOnlyList<BrowserEntry> SelectedEntries => available&&!loading&&hasListing
        ? files.SelectedItems.Cast<FileRow>().Select(row=>row.Entry).ToArray() : [];

    public FileBrowserPane(bool mac,BrowserFavorites? favorites=null)
    {
        this.mac=mac;available=!mac;
        this.favorites=favorites??new BrowserFavorites();
        favoritesScope=mac?null:"pc";
        Background=Glass.Solid;BorderBrush=Glass.Line;BorderThickness=new Thickness(1);CornerRadius=new CornerRadius(5);MinWidth=300;
        AutomationProperties.SetName(this,mac?"Mac file browser":"This PC file browser");
        var layout=new Grid();
        layout.RowDefinitions.Add(new(){Height=GridLength.Auto});
        layout.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        layout.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var header=new StackPanel{Margin=new Thickness(10,10,10,9)};
        var titleRow=new Grid{Margin=new Thickness(0,0,0,8)};
        titleRow.ColumnDefinitions.Add(new(){MinWidth=60});
        titleRow.ColumnDefinitions.Add(new(){MinWidth=100,MaxWidth=180});
        titleRow.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        titleRow.Children.Add(new TextBlock{Text=mac?"Mac":"This PC",FontSize=16,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center});
        var filterField=new Grid{Margin=new Thickness(0,0,6,0)};
        var hint=new TextBlock{Text="Filter names",Foreground=Glass.Muted,FontSize=13,Margin=new Thickness(9,0,0,0),
            VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.NoWrap,IsHitTestVisible=false};
        filter.Padding=new Thickness(8,5,8,5);
        AutomationProperties.SetName(filter,mac?"Filter Mac file names":"Filter PC file names");
        filter.ToolTip="Filter names in this folder (Ctrl+F)";
        filter.TextChanged+=(_,_)=>
        {
            hint.Visibility=filter.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
            ApplyFilter();
        };
        filterField.Children.Add(filter);filterField.Children.Add(hint);
        Grid.SetColumn(filterField,1);titleRow.Children.Add(filterField);
        locations=Button("Locations ▾",()=>locationsMenu.IsOpen=true);
        locations.ToolTip=mac?"Favorites and folders":"Favorites, folders and drives";AutomationProperties.SetName(locations,"Locations");
        locations.ContextMenu=locationsMenu;locationsMenu.PlacementTarget=locations;
        locationsMenu.Opened+=(_,_)=>ReloadFavorites();
        locationsMenu.Closed+=(_,_)=>{if(removingFavorite)BuildLocationsMenu();};
        Grid.SetColumn(locations,2);titleRow.Children.Add(locations);header.Children.Add(titleRow);
        var pathRow=new Grid();
        for(int column=0;column<3;column++)pathRow.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        pathRow.ColumnDefinitions.Add(new());pathRow.ColumnDefinitions.Add(new(){Width=GridLength.Auto});pathRow.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        back=Button("←",()=>Travel(-1));forward=Button("→",()=>Travel(1));up=Button("↑",Up);
        foreach(var (button,column,label) in new[]{(back,0,"Back"),(forward,1,"Forward"),(up,2,"Up")})
        {
            button.Margin=new Thickness(0,0,4,0);button.Padding=new Thickness(8,5,8,5);button.MinWidth=30;button.MinHeight=32;button.ToolTip=label;AutomationProperties.SetName(button,label);Grid.SetColumn(button,column);pathRow.Children.Add(button);
        }
        AutomationProperties.SetName(address,mac?"Mac folder path":"PC folder path");address.ToolTip="Folder path (Ctrl+L). Press Enter to open.";
        address.KeyDown+=(_,e)=>{if(e.Key==Key.Enter){e.Handled=true;Request(address.Text);}};Grid.SetColumn(address,3);pathRow.Children.Add(address);
        favorite=Button("☆",()=>SetFavorite(CurrentPath,!IsFavorite(CurrentPath)));
        ToolTipService.SetShowOnDisabled(favorite,true);
        favorite.FontFamily=new FontFamily("Segoe UI Symbol");favorite.FontSize=18;
        favorite.Margin=new Thickness(4,0,0,0);favorite.Padding=new Thickness(6,0,6,0);favorite.MinWidth=32;Grid.SetColumn(favorite,4);pathRow.Children.Add(favorite);
        var refresh=Button("↻",()=>Request(CurrentPath.Length>0?CurrentPath:mac?"~":Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));refresh.Margin=new Thickness(4,0,0,0);refresh.Padding=new Thickness(8,5,8,5);refresh.MinHeight=32;refresh.ToolTip="Refresh this folder";AutomationProperties.SetName(refresh,"Refresh");Grid.SetColumn(refresh,5);pathRow.Children.Add(refresh);
        header.Children.Add(pathRow);
        layout.Children.Add(header);

        var view=new GridView{AllowsColumnReorder=false};
        view.ColumnHeaderContainerStyle=HeaderStyle();
        nameColumn=new(){Header="Name",Width=240,CellTemplate=NameTemplate()};
        sizeColumn=new(){Header="Size",Width=82,CellTemplate=TextTemplate(nameof(FileRow.Size),true)};
        modifiedColumn=new(){Header="Modified",Width=142,CellTemplate=TextTemplate(nameof(FileRow.Modified),false)};
        view.Columns.Add(nameColumn);view.Columns.Add(sizeColumn);view.Columns.Add(modifiedColumn);files.View=view;
        files.ItemContainerStyle=RowStyle();
        ScrollViewer.SetHorizontalScrollBarVisibility(files,ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(files,ScrollBarVisibility.Auto);
        ScrollViewer.SetCanContentScroll(files,true);VirtualizingPanel.SetIsVirtualizing(files,true);VirtualizingPanel.SetVirtualizationMode(files,VirtualizationMode.Recycling);
        files.SetValue(KeyboardNavigation.TabNavigationProperty,KeyboardNavigationMode.Once);
        AutomationProperties.SetName(files,mac?"Mac files and folders":"PC files and folders");
        files.SelectionChanged+=(_,_)=>{UpdateFeedback();SelectionChanged?.Invoke();};
        files.MouseDoubleClick+=(_,e)=>
        {
            // Only a row double-click navigates; headers and empty list space do nothing.
            if(e.OriginalSource is DependencyObject source&&ItemsControl.ContainerFromElement(files,source) is ListViewItem {Content:FileRow row}&&row.Entry.Folder)
            {e.Handled=true;Request(row.Entry.Path);}
        };
        files.PreviewKeyDown+=(_,e)=>
        {
            if(e.Key==Key.Enter&&files.SelectedItems.Count==1&&files.SelectedItem is FileRow {Entry.Folder:true} row){e.Handled=true;Request(row.Entry.Path);}
            else if(e.Key==Key.Back&&Keyboard.Modifiers==ModifierKeys.None){e.Handled=true;Up();}
        };
        files.SizeChanged+=(_,_)=>SizeColumns();
        var listing=new Grid();listing.Children.Add(files);listing.Children.Add(empty);
        var listFrame=new Border{BorderBrush=Glass.Line,BorderThickness=new Thickness(0,1,0,1),Child=listing};Grid.SetRow(listFrame,1);layout.Children.Add(listFrame);
        Grid.SetRow(summary,2);layout.Children.Add(summary);Child=layout;
        if(mac)
        {
            AllowDrop=true;
            DragOver+=(_,e)=>{e.Effects=CanAct&&hasListing&&e.Data.GetDataPresent(DataFormats.FileDrop)?DragDropEffects.Copy:DragDropEffects.None;e.Handled=true;};
            Drop+=(_,e)=>{if(CanAct&&hasListing&&e.Data.GetData(DataFormats.FileDrop) is string[] {Length:>0} paths)FilesDropped?.Invoke(paths);e.Handled=true;};
        }
        PreviewKeyDown+=(_,e)=>
        {
            Key key=e.Key==Key.System?e.SystemKey:e.Key;
            if(Keyboard.Modifiers==ModifierKeys.Alt&&key is Key.Left or Key.Right or Key.Up)
            {e.Handled=true;if(key==Key.Up)Up();else Travel(key==Key.Left?-1:1);}
            else if(CanAct&&Keyboard.Modifiers==ModifierKeys.Control&&key is Key.L or Key.F)
            {
                var field=key==Key.L?address:filter;
                field.Focus();field.SelectAll();e.Handled=true;
            }
            else if(CanAct&&key==Key.F5){e.Handled=true;Request(CurrentPath);}
        };
        ReloadFavorites();RefreshState();
    }

    bool CanAct=>available&&!busy&&!loading;
    Button Button(string label,Action action)
    {
        var button=new Button{Content=label,MinHeight=32,Padding=new Thickness(10,5,10,5)};
        button.Click+=(_,_)=>{if(CanAct)action();};navigation.Add(button);return button;
    }
    public void SetFavoritesScope(string? scope)
    {
        if(favoritesScope==scope)return;
        locationsMenu.IsOpen=false;
        favoritesScope=scope;
        if(mac)ResetLocation();
        ReloadFavorites();
    }
    public void ResetLocation()
    {
        locationsMenu.IsOpen=false;
        history.Clear();historyIndex=-1;requestedHistoryIndex=null;
        CurrentPath="";address.Clear();entries=[];more=false;hasListing=false;loading=false;error="";
        if(filter.Text.Length>0)filter.Clear();else ApplyFilter();
        RefreshState();
    }
    bool IsFavorite(string path)=>path.Length>0&&favoritesScope!=null&&favoritePaths.Any(saved=>BrowserFavorites.SamePath(favoritesScope,saved,path));
    void ReloadFavorites()
    {
        favoritePaths=favoritesScope==null?[]:favorites.Get(favoritesScope);
        BuildLocationsMenu();
        UpdateFavoriteButton();
    }
    void SetFavorite(string path,bool save)
    {
        if(!CanAct||favoritesScope==null||path.Length==0)return;
        try
        {
            favorites.Set(favoritesScope,path,save);
            error="";ReloadFavorites();UpdateFeedback();
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException)
        {ShowError("Couldn't save favorites. "+e.Message);}
    }
    void UpdateFavoriteButton()
    {
        bool saved=IsFavorite(CurrentPath);
        favorite.IsEnabled=CanAct&&hasListing&&favoritesScope!=null;
        favorite.Content=saved?"★":"☆";
        favorite.Foreground=saved?Glass.Ink:Glass.Muted;
        string action=saved?"Remove current folder from favorites":"Add current folder to favorites";
        favorite.ToolTip=mac&&hasListing&&favoritesScope==null?"Connect directly to this Mac once to enable favorites on its standby link.":action;
        AutomationProperties.SetName(favorite,action);
        AutomationProperties.SetItemStatus(favorite,saved?"Favorite":"");
    }
    void BuildLocationsMenu(bool remove=false)
    {
        removingFavorite=remove;
        locationsMenu.Items.Clear();
        void Section(string label)
        {
            if(locationsMenu.Items.Count>0)locationsMenu.Items.Add(new Separator());
            locationsMenu.Items.Add(new MenuItem{Header=label,IsEnabled=false,FontSize=12});
        }
        void Destination(string label,string path)
        {
            var text=new TextBlock{Text=label,TextWrapping=TextWrapping.NoWrap,TextTrimming=TextTrimming.CharacterEllipsis};
            var item=new MenuItem{Header=text,ToolTip=path};
            AutomationProperties.SetName(item,remove?$"Remove {path} from favorites":$"Open {path}");
            item.Click+=(_,_)=>{if(remove)SetFavorite(path,false);else Request(path);};
            locationsMenu.Items.Add(item);
        }
        if(favoritePaths.Count>0)
        {
            Section(remove?"Remove a favorite":"Favorites");
            // Show the full path for duplicate folder names so both remain recognizable.
            string Leaf(string path)
            {
                int end=path.TrimEnd(mac?'/':'\\').Length;
                if(end==0||(!mac&&Path.GetPathRoot(path)==path))return path;
                return path[(path.LastIndexOf(mac?'/':'\\',end-1)+1)..end];
            }
            var labels=favoritePaths.ToLookup(Leaf,mac?StringComparer.Ordinal:StringComparer.OrdinalIgnoreCase);
            foreach(string path in favoritePaths)
            {
                string leaf=Leaf(path);
                Destination(labels[leaf].Count()>1?path:leaf,path);
            }
            if(remove)return;
            var manage=new MenuItem{Header="Remove a favorite…",StaysOpenOnClick=true};
            manage.Click+=(_,_)=>
            {
                BuildLocationsMenu(true);
                if(locationsMenu.IsOpen)locationsMenu.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            };
            locationsMenu.Items.Add(manage);
        }
        Section("Locations");
        foreach(var (label,path) in Places(mac))Destination(label,path);
        if(mac)return;
        try
        {
            var drives=DriveInfo.GetDrives();
            if(drives.Length>0)Section("Drives");
            foreach(var drive in drives)Destination(drive.Name,drive.Name);
        }
        catch(IOException){}
        catch(UnauthorizedAccessException){}
    }
    static IEnumerable<(string Label,string Path)> Places(bool mac)
    {
        if(mac)return [("Home","~"),("Desktop","~/Desktop"),("Downloads","~/Downloads"),("Documents","~/Documents"),("Volumes","/Volumes")];
        string home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Special(Environment.SpecialFolder folder,string fallback){string path=Environment.GetFolderPath(folder);return path.Length>0?path:Path.Combine(home,fallback);}
        return [("Home",home),("Desktop",Special(Environment.SpecialFolder.DesktopDirectory,"Desktop")),("Downloads",Path.Combine(home,"Downloads")),("Documents",Special(Environment.SpecialFolder.MyDocuments,"Documents"))];
    }
    void Request(string path,int? historyTarget=null)
    {
        if(!CanAct||string.IsNullOrWhiteSpace(path))return;
        requestedHistoryIndex=historyTarget;
        Navigate?.Invoke(path);
    }
    void Travel(int step)
    {
        int target=historyIndex+step;
        if(!CanAct||!hasListing||target<0||target>=history.Count)return;
        Request(history[target],target);
    }
    void Up()
    {
        if(CurrentPath.Length==0)return;
        if(mac){Request(FileBrowserService.ParentMac(CurrentPath));return;}
        try{Request(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(CurrentPath))??Path.GetPathRoot(CurrentPath)??CurrentPath);}
        catch(ArgumentException){ShowError("This folder path cannot be opened. Enter a full path and try again.");}
    }
    public void ShowListing(BrowserListing listing)
    {
        // A click only proposes navigation. The history position changes after
        // the owner has successfully fetched and accepted the folder listing.
        if(requestedHistoryIndex is int target&&target>=0&&target<history.Count&&SameFolder(history[target],listing.Path))historyIndex=target;
        else if(historyIndex<0||!SameFolder(history[historyIndex],listing.Path))
        {
            if(historyIndex<history.Count-1)history.RemoveRange(historyIndex+1,history.Count-historyIndex-1);
            history.Add(listing.Path);historyIndex=history.Count-1;
            if(history.Count>100){history.RemoveAt(0);historyIndex--;}
        }
        bool sameFolder=hasListing&&SameFolder(CurrentPath,listing.Path);
        requestedHistoryIndex=null;
        CurrentPath=listing.Path;address.Text=CurrentPath;entries=listing.Entries;more=listing.More;hasListing=true;loading=false;error="";
        if(!sameFolder&&filter.Text.Length>0)filter.Clear();else ApplyFilter();
        if(!sameFolder&&files.Items.Count>0)files.ScrollIntoView(files.Items[0]);
        RefreshState();
    }
    public void SetBusy(bool value){busy=value;RefreshState();}
    public void SetLoading(bool value){loading=value;if(value)error="";RefreshState();SelectionChanged?.Invoke();}
    public void ShowError(string text)
    {
        requestedHistoryIndex=null;loading=false;error=text;if(CurrentPath.Length>0)address.Text=CurrentPath;RefreshState();
    }
    public void SetAvailable(bool value,string message="")
    {
        bool changed=available!=value;available=value;unavailableMessage=message;
        if(!value)
        {
            requestedHistoryIndex=null;loading=false;hasListing=false;entries=[];more=false;files.ItemsSource=Array.Empty<FileRow>();error="";
        }
        else if(changed)error="";
        RefreshState();if(changed)SelectionChanged?.Invoke();
    }
    void RefreshState()
    {
        foreach(var button in navigation)button.IsEnabled=CanAct;
        back.IsEnabled=CanAct&&hasListing&&historyIndex>0;forward.IsEnabled=CanAct&&hasListing&&historyIndex>=0&&historyIndex<history.Count-1;
        up.IsEnabled=CanAct&&hasListing;
        address.IsEnabled=filter.IsEnabled=CanAct;files.IsEnabled=CanAct&&hasListing;
        if(!CanAct)locationsMenu.IsOpen=false;
        UpdateFavoriteButton();
        UpdateFeedback();
    }
    bool SameFolder(string first,string second)=>BrowserFavorites.SamePath(mac?"mac":"pc",first,second);
    void ApplyFilter()
    {
        string query=filter.Text.Trim();
        var selected=files.SelectedItems.Cast<FileRow>().Select(row=>row.Entry.Path).ToHashSet(mac?StringComparer.Ordinal:StringComparer.OrdinalIgnoreCase);
        var rows=entries.Where(entry=>query.Length==0||entry.Name.Contains(query,StringComparison.OrdinalIgnoreCase)).OrderByDescending(entry=>entry.Folder).ThenBy(entry=>entry.Name,StringComparer.OrdinalIgnoreCase).Select(entry=>new FileRow(entry)).ToArray();
        files.ItemsSource=rows;
        foreach(var row in rows)if(selected.Contains(row.Entry.Path))files.SelectedItems.Add(row);
        UpdateFeedback();SelectionChanged?.Invoke();
    }
    void UpdateFeedback()
    {
        int count=files.Items.Count,selected=files.SelectedItems.Count;
        string text;
        if(!available)text=unavailableMessage.Length>0?unavailableMessage:mac?"Connect to your Mac to browse its files.":"This computer's files are unavailable.";
        else if(loading)text="Loading folder…";
        else if(error.Length>0)text=error;
        else if(!hasListing)text="Choose a folder to get started.";
        else text=(selected>0?$"{selected:N0} selected · ":"")+$"{count:N0} item{(count==1?"":"s")}"+(filter.Text.Length>0?$" shown of {entries.Count:N0}":"")+(more?" · First 2,000 entries only; open a smaller folder for the rest.":"");
        summary.Text=text;summary.Foreground=error.Length>0||!available?Glass.Warn:Glass.Muted;
        bool emptyVisible=!available||loading&&!hasListing||!hasListing||count==0;
        empty.Visibility=emptyVisible?Visibility.Visible:Visibility.Collapsed;
        empty.Text=!available?text:loading?"Loading folder…":error.Length>0?error:!hasListing?"Choose a folder to browse.":filter.Text.Trim().Length>0?"No matching names in this folder.":"This folder is empty.";
        summary.Visibility=emptyVisible&&(!available||!hasListing||loading||error.Length>0||(!more&&filter.Text.Trim().Length==0))
            ?Visibility.Collapsed:Visibility.Visible;
    }
    void SizeColumns()
    {
        double width=Math.Max(0,files.ActualWidth-32);
        double modified=width<360?0:width<490?118:148,size=width<430?70:88;
        modifiedColumn.Width=modified;sizeColumn.Width=size;nameColumn.Width=Math.Max(80,width-modified-size);
    }
    static string FormatBytes(long bytes)=>bytes>=1L<<30?$"{bytes/(double)(1L<<30):0.0} GB":bytes>=1L<<20?$"{bytes/(double)(1L<<20):0.0} MB":bytes>=1L<<10?$"{bytes/(double)(1L<<10):0.0} KB":$"{bytes:N0} B";
    static DataTemplate NameTemplate()
    {
        var dock=new FrameworkElementFactory(typeof(DockPanel));dock.SetValue(FrameworkElement.ToolTipProperty,new Binding(nameof(FileRow.Path)));
        var icon=new FrameworkElementFactory(typeof(Image));icon.SetValue(FrameworkElement.WidthProperty,16d);icon.SetValue(FrameworkElement.HeightProperty,16d);icon.SetValue(FrameworkElement.MarginProperty,new Thickness(0,0,8,0));icon.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);icon.SetBinding(Image.SourceProperty,new Binding(nameof(FileRow.Icon)));dock.AppendChild(icon);
        var label=new FrameworkElementFactory(typeof(TextBlock));label.SetBinding(TextBlock.TextProperty,new Binding(nameof(FileRow.Name)));label.SetValue(TextBlock.TextWrappingProperty,TextWrapping.NoWrap);label.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);dock.AppendChild(label);
        return new(){VisualTree=dock};
    }
    static DataTemplate TextTemplate(string property,bool right)
    {
        var text=new FrameworkElementFactory(typeof(TextBlock));text.SetBinding(TextBlock.TextProperty,new Binding(property));text.SetValue(TextBlock.TextWrappingProperty,TextWrapping.NoWrap);text.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);text.SetValue(TextBlock.ForegroundProperty,Glass.Muted);text.SetValue(TextBlock.FontSizeProperty,12d);text.SetValue(FrameworkElement.ToolTipProperty,new Binding(property));text.SetValue(FrameworkElement.HorizontalAlignmentProperty,right?HorizontalAlignment.Right:HorizontalAlignment.Left);text.SetValue(FrameworkElement.MarginProperty,new Thickness(0,0,8,0));return new(){VisualTree=text};
    }
    static Style HeaderStyle()
    {
        var style=new Style(typeof(GridViewColumnHeader));style.Setters.Add(new Setter(Control.ForegroundProperty,Glass.Muted));style.Setters.Add(new Setter(Control.BackgroundProperty,Glass.Solid));style.Setters.Add(new Setter(Control.BorderBrushProperty,Glass.Line));style.Setters.Add(new Setter(Control.BorderThicknessProperty,new Thickness(0,0,0,1)));style.Setters.Add(new Setter(Control.PaddingProperty,new Thickness(9,8,8,8)));style.Setters.Add(new Setter(Control.FontSizeProperty,12d));style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty,HorizontalAlignment.Left));style.Setters.Add(new Setter(Control.FocusableProperty,false));return style;
    }
    static Style RowStyle()
    {
        var style=new Style(typeof(ListViewItem));style.Setters.Add(new Setter(Control.ForegroundProperty,Glass.Ink));style.Setters.Add(new Setter(Control.PaddingProperty,new Thickness(8,6,8,6)));style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty,32d));style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty,HorizontalAlignment.Stretch));style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty,VerticalAlignment.Center));style.Setters.Add(new Setter(Control.FocusVisualStyleProperty,null));
        var frame=new FrameworkElementFactory(typeof(Border));frame.Name="Row";frame.SetValue(Border.BackgroundProperty,Brushes.Transparent);frame.SetValue(Border.BorderBrushProperty,Brushes.Transparent);frame.SetValue(Border.BorderThicknessProperty,new Thickness(1));frame.SetValue(Border.CornerRadiusProperty,new CornerRadius(2));frame.SetValue(FrameworkElement.MarginProperty,new Thickness(3,0,3,0));
        var presenter=new FrameworkElementFactory(typeof(GridViewRowPresenter));presenter.SetBinding(GridViewRowPresenter.ContentProperty,new Binding("Content"){RelativeSource=RelativeSource.TemplatedParent});presenter.SetBinding(GridViewRowPresenter.ColumnsProperty,new Binding("View.Columns"){RelativeSource=new RelativeSource(RelativeSourceMode.FindAncestor,typeof(ListView),1)});presenter.SetBinding(FrameworkElement.MarginProperty,new Binding("Padding"){RelativeSource=RelativeSource.TemplatedParent});frame.AppendChild(presenter);
        var template=new ControlTemplate(typeof(ListViewItem)){VisualTree=frame};
        var hover=new Trigger{Property=UIElement.IsMouseOverProperty,Value=true};hover.Setters.Add(new Setter(Border.BackgroundProperty,Glass.Fill,"Row"));template.Triggers.Add(hover);
        var selected=new Trigger{Property=ListBoxItem.IsSelectedProperty,Value=true};selected.Setters.Add(new Setter(Border.BackgroundProperty,Glass.Note,"Row"));selected.Setters.Add(new Setter(Border.BorderBrushProperty,Glass.Accent,"Row"));template.Triggers.Add(selected);
        var focus=new Trigger{Property=UIElement.IsKeyboardFocusWithinProperty,Value=true};focus.Setters.Add(new Setter(Border.BorderBrushProperty,Glass.Accent,"Row"));template.Triggers.Add(focus);
        style.Setters.Add(new Setter(Control.TemplateProperty,template));return style;
    }
}
