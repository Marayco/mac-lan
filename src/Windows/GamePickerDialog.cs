using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MacDow.Windows;

// Asked once per drop of clips sent to After Effects: which game they are from.
// The clips still go into the open project's Footage folder as before; the chosen
// game also gets a copy in Desktop/Edit CLips/<game>/ on the Mac. Typing a name
// that matches no folder (or alias such as CS2 for csgo) creates a new folder.
internal sealed class GamePickerDialog : Window
{
    readonly TextBox input=new(){Height=30,FontSize=13,Padding=new Thickness(8,4,8,4),VerticalContentAlignment=VerticalAlignment.Center};
    readonly ListBox list=new(){Height=210,Margin=new Thickness(0,10,0,0),BorderThickness=new Thickness(1),BorderBrush=Glass.Line,Background=Glass.Fill};
    readonly TextBlock hint=new(){Foreground=Glass.Muted,FontSize=12,Margin=new Thickness(0,8,0,0),TextWrapping=TextWrapping.Wrap};
    readonly Button confirm=new(){MinWidth=150,IsDefault=true};
    IReadOnlyList<ClipGameInfo> games;
    readonly string? lastGame;
    sealed record Row(string Label,string Detail,ClipGameInfo? Game,string? NewName);

    public string? Chosen {get;private set;}

    GamePickerDialog(Window? owner,int clipCount,IReadOnlyList<ClipGameInfo> games,string? lastGame,string? macName)
    {
        if(owner!=null&&owner.IsVisible){Owner=owner;WindowStartupLocation=WindowStartupLocation.CenterOwner;}
        else WindowStartupLocation=WindowStartupLocation.CenterScreen;
        this.games=games;this.lastGame=lastGame;
        WindowStyle=WindowStyle.None;ResizeMode=ResizeMode.NoResize;SizeToContent=SizeToContent.WidthAndHeight;ShowInTaskbar=true;Topmost=true;
        Title="mac-lan · Which game?";
        Glass.Apply(this);
        var panel=new StackPanel{Width=420,Margin=new Thickness(28,24,28,22)};
        panel.Children.Add(new TextBlock{Text="Which game are these clips from?",FontSize=17,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,6)});
        string what=clipCount==1?"This clip goes":"These clips go";
        panel.Children.Add(new TextBlock{Text=$"{what} into After Effects as usual. A copy is also saved in Edit CLips on {(string.IsNullOrEmpty(macName)?"your Mac":macName)}.",
            Foreground=Glass.Muted,FontSize=13,LineHeight=19,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,14)});
        input.ToolTip="Type a game, an alias such as CS2, or a new folder name";
        System.Windows.Automation.AutomationProperties.SetName(input,"Game name");
        panel.Children.Add(input);
        panel.Children.Add(list);
        panel.Children.Add(hint);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,16,0,0)};
        var skip=new Button{Content="Skip",IsCancel=true,MinWidth=96,Margin=new Thickness(0,0,10,0),ToolTip="Send to After Effects without copying into a game folder"};
        confirm.Style=(Style)FindResource("PrimaryButton");
        skip.Click+=(_,_)=>{Chosen=null;DialogResult=false;};
        confirm.Click+=(_,_)=>Accept();
        buttons.Children.Add(skip);buttons.Children.Add(confirm);panel.Children.Add(buttons);
        Content=panel;
        input.TextChanged+=(_,_)=>Refresh(keepSelection:false);
        input.PreviewKeyDown+=(_,e)=>
        {
            if(e.Key is Key.Down or Key.Up&&list.Items.Count>0)
            {
                int index=Math.Clamp(list.SelectedIndex+(e.Key==Key.Down?1:-1),0,list.Items.Count-1);
                list.SelectedIndex=index;list.ScrollIntoView(list.SelectedItem);e.Handled=true;
            }
        };
        list.SelectionChanged+=(_,_)=>UpdateButton();
        list.MouseDoubleClick+=(_,_)=>{if(list.SelectedItem is Row)Accept();};
        MouseLeftButtonDown+=(_,e)=>{if(e.ButtonState==MouseButtonState.Pressed&&e.OriginalSource is not TextBox)try{DragMove();}catch(InvalidOperationException){}};
        Loaded+=(_,_)=>{Refresh(keepSelection:false);input.Focus();};
    }

    // Called when the Mac's current list arrives after the dialog opened.
    public void UpdateGames(IReadOnlyList<ClipGameInfo> latest){games=latest;Refresh(keepSelection:true);}

    void Refresh(bool keepSelection)
    {
        string? selectedName=keepSelection&&list.SelectedItem is Row {Game:not null} current?current.Game.Name:null;
        string typed=input.Text.Trim();
        var rows=new List<Row>();
        var match=ClipGames.Match(games,typed);
        IEnumerable<ClipGameInfo> shown=ClipGames.Filter(games,typed);
        if(typed.Length==0&&lastGame!=null)
            shown=shown.OrderBy(g=>string.Equals(g.Name,lastGame,StringComparison.OrdinalIgnoreCase)?0:1);
        foreach(var game in shown)
        {
            string detail=string.Equals(game.Name,lastGame,StringComparison.OrdinalIgnoreCase)?"Last used":"";
            if(match==game&&typed.Length>0&&!string.Equals(typed,game.Name,StringComparison.OrdinalIgnoreCase))detail=$"Matches \u201C{typed}\u201D";
            rows.Add(new(game.Name,detail,game,null));
        }
        if(typed.Length>0&&match==null)rows.Add(new($"Create \u201C{typed}\u201D",$"New folder in Edit CLips",null,typed));
        list.Items.Clear();
        foreach(var row in rows)list.Items.Add(Item(row));
        int select=selectedName!=null?rows.FindIndex(r=>r.Game?.Name==selectedName):-1;
        if(select<0)select=rows.Count>0?0:-1;
        list.SelectedIndex=select;
        var csgo=games.FirstOrDefault(g=>g.Aliases.Contains("cs2"));
        hint.Text=games.Count==0?"No game folders found yet. Type a game name to create its folder."
            :csgo!=null?$"Type to search or to name a new game. CS, CS2 and Counter-Strike find {csgo.Name}."
            :"Type to search, or type a new game name to create its folder.";
        UpdateButton();
    }

    static ListBoxItem Item(Row row)
    {
        var line=new DockPanel{LastChildFill=true};
        var detail=new TextBlock{Text=row.Detail,Foreground=Glass.Muted,FontSize=11.5,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(10,0,0,0)};
        DockPanel.SetDock(detail,Dock.Right);line.Children.Add(detail);
        line.Children.Add(new TextBlock{Text=row.Label,FontSize=13,FontWeight=row.NewName!=null?FontWeights.Normal:FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center});
        return new ListBoxItem{Content=line,Tag=row,Padding=new Thickness(10,6,10,6)};
    }

    Row? Selected=>(list.SelectedItem as ListBoxItem)?.Tag as Row;

    void UpdateButton()
    {
        var row=Selected;
        confirm.Content=row==null?"Choose a game":row.Game!=null?$"Copy to {Shorten(row.Game.Name)}":$"Create {Shorten(row.NewName!)}";
        confirm.IsEnabled=row!=null;
    }

    static string Shorten(string name)=>name.Length>22?name[..21]+"\u2026":name;

    void Accept()
    {
        var row=Selected;if(row==null)return;
        Chosen=row.Game?.Name??row.NewName;
        DialogResult=true;
    }

    // Shows the question and returns the chosen game, or null to skip game folders.
    // refresh, when given, fetches the Mac's current game folders while the dialog is open.
    public static string? Ask(Window? owner,int clipCount,IReadOnlyList<ClipGameInfo> games,string? lastGame,string? macName,Func<Task<IReadOnlyList<ClipGameInfo>?>>? refresh)
    {
        var dialog=new GamePickerDialog(owner,clipCount,games,lastGame,macName);
        if(refresh!=null)
            dialog.Loaded+=async(_,_)=>
            {
                try{var latest=await refresh();if(latest!=null&&dialog.IsVisible)dialog.UpdateGames(latest);}
                catch(Exception e)when(e is not OutOfMemoryException){Telemetry.Log.Record("game-picker","refresh-failed",error:e);}
            };
        return dialog.ShowDialog()==true?dialog.Chosen:null;
    }
}
