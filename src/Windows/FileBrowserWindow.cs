using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MacDow.Windows;

// The browser uses the existing authenticated file link. The basic transfer
// window remains available without granting remote-command access on the Mac.
internal sealed class FileBrowserWindow : Window
{
    readonly Session? session;
    readonly RemoteAgent agent;
    readonly FileBrowserService files;
    readonly FileBrowserPane local=new(false),mac=new(true);
    readonly TextBlock connection=new(){Foreground=Glass.Muted,TextWrapping=TextWrapping.Wrap};
    readonly TextBlock message=new(){Foreground=Glass.Muted,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,10,0,0)};
    readonly TextBlock macDestination=new(){Foreground=Glass.Muted,FontSize=12,TextWrapping=TextWrapping.NoWrap,TextTrimming=TextTrimming.CharacterEllipsis,Margin=new Thickness(0,8,0,24)};
    readonly TextBlock pcDestination=new(){Foreground=Glass.Muted,FontSize=12,TextWrapping=TextWrapping.NoWrap,TextTrimming=TextTrimming.CharacterEllipsis,Margin=new Thickness(0,8,0,0)};
    readonly ProgressBar progress=new(){Height=5,Minimum=0,Maximum=100,Visibility=Visibility.Collapsed};
    readonly Button toMac,toPC,cancel,simpleButton;
    readonly CancellationTokenSource lifetime=new();
    CancellationTokenSource? localNavigation,macNavigation,operation;
    TaskCompletionSource? settled;
    TaskCompletionSource? dropSettled;
    FileTransferWindow? simple;
    bool busy,preparingDrop,closed,loaded,sessionExpired,wasReady,closingAfterCancel;
    public Session? BoundSession=>session;
    public bool IsBusy=>busy||preparingDrop||simple?.IsBusy==true;
    bool Ready=>!sessionExpired&&agent.State is {Connected:true,PeerAccepts:true};

    public FileBrowserWindow(Session? session,RemoteAgent agent)
    {
        this.session=session;this.agent=agent;files=new((request,wait)=>agent.Call(request,wait));
        Title="mac-lan · Files";
        var work=SystemParameters.WorkArea;
        Width=Math.Min(1440,work.Width);Height=Math.Min(900,work.Height);
        MinWidth=Math.Min(1000,work.Width);MinHeight=Math.Min(640,work.Height);
        WindowStartupLocation=WindowStartupLocation.CenterScreen;Glass.Apply(this);WindowState=WindowState.Maximized;
        var layout=new Grid{Margin=new Thickness(24)};
        layout.RowDefinitions.Add(new(){Height=GridLength.Auto});
        layout.RowDefinitions.Add(new(){Height=GridLength.Auto});
        layout.RowDefinitions.Add(new());
        layout.RowDefinitions.Add(new(){Height=GridLength.Auto});

        var heading=new DockPanel{Margin=new Thickness(0,0,0,14)};
        simpleButton=Button("Simple transfer…",ShowSimple);simpleButton.ToolTip="The original sender and Mac-menu receiver. Works without Remote Commands.";
        simpleButton.VerticalAlignment=VerticalAlignment.Center;DockPanel.SetDock(simpleButton,Dock.Right);heading.Children.Add(simpleButton);
        var title=new StackPanel();title.Children.Add(new TextBlock{Text="Files",FontSize=22,FontWeight=FontWeights.SemiBold});
        title.Children.Add(new TextBlock{Text="This PC  ↔  Mac",Foreground=Glass.Muted,FontSize=12,Margin=new Thickness(0,3,16,0)});
        heading.Children.Add(title);layout.Children.Add(heading);

        var linkCard=new Border{BorderBrush=Glass.Line,BorderThickness=new Thickness(0,0,0,1),Padding=new Thickness(0,0,0,10),Margin=new Thickness(0,0,0,12),Child=connection};
        Grid.SetRow(linkCard,1);layout.Children.Add(linkCard);

        var panes=new Grid();panes.ColumnDefinitions.Add(new(){MinWidth=330});panes.ColumnDefinitions.Add(new(){Width=new GridLength(156)});panes.ColumnDefinitions.Add(new(){MinWidth=330});
        panes.Children.Add(local);Grid.SetColumn(mac,2);panes.Children.Add(mac);
        var splitter=new GridSplitter{Width=6,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Stretch,
            ResizeDirection=GridResizeDirection.Columns,ResizeBehavior=GridResizeBehavior.PreviousAndNext,Background=Glass.Line,ShowsPreview=true,ToolTip="Drag to resize the PC and Mac panes"};
        Grid.SetColumn(splitter,1);panes.Children.Add(splitter);
        var copyControls=new StackPanel{Width=136,VerticalAlignment=VerticalAlignment.Center,Background=Glass.Solid};
        copyControls.Children.Add(new TextBlock{Text="Copy selected",Foreground=Glass.Muted,FontSize=12,Margin=new Thickness(0,0,0,12),HorizontalAlignment=HorizontalAlignment.Center});
        toMac=Button("Copy to Mac →",async()=>await Copy(true,local.SelectedEntries,mac.CurrentPath));toMac.Style=(Style)FindResource("PrimaryButton");
        toPC=Button("← Copy to PC",async()=>await Copy(false,mac.SelectedEntries,local.CurrentPath));
        copyControls.Children.Add(toMac);copyControls.Children.Add(macDestination);copyControls.Children.Add(toPC);copyControls.Children.Add(pcDestination);
        Grid.SetColumn(copyControls,1);panes.Children.Add(copyControls);Grid.SetRow(panes,2);layout.Children.Add(panes);
        // Work areas are measured in DIPs: 1280 pixels at 150% scaling is only
        // 853 DIPs wide. Keep both sides usable when maximized on that display.
        layout.SizeChanged+=(_,e)=>
        {
            bool compact=e.NewSize.Width<900;
            panes.ColumnDefinitions[0].MinWidth=panes.ColumnDefinitions[2].MinWidth=compact?280:330;
            panes.ColumnDefinitions[1].Width=new GridLength(compact?124:156);
            local.MinWidth=mac.MinWidth=compact?280:300;copyControls.Width=compact?116:136;
        };

        var footer=new Grid{Margin=new Thickness(0,16,0,0)};footer.ColumnDefinitions.Add(new());footer.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var feedback=new StackPanel();feedback.Children.Add(progress);feedback.Children.Add(message);
        feedback.Children.Add(new TextBlock{Text="Originals stay put. Folder copies include regular files; empty folders and links are skipped.",Foreground=Glass.Muted,FontSize=12,Margin=new Thickness(0,7,12,0)});
        footer.Children.Add(feedback);cancel=Button("Close",async()=>{if(IsBusy)await CancelAndWaitAsync();else Close();});cancel.Margin=new Thickness(18,0,0,0);cancel.VerticalAlignment=VerticalAlignment.Center;
        Grid.SetColumn(cancel,1);footer.Children.Add(cancel);Grid.SetRow(footer,3);layout.Children.Add(footer);Content=layout;

        local.Navigate+=path=>_=Navigate(false,path);mac.Navigate+=path=>_=Navigate(true,path);
        local.SelectionChanged+=Refresh;mac.SelectionChanged+=Refresh;mac.FilesDropped+=paths=>_=DropFiles(paths);
        agent.StateChanged+=RemoteStateChanged;if(session!=null)session.Ended+=SessionEnded;
        Loaded+=async(_,_)=>
        {
            loaded=true;wasReady=false;RefreshState();
            await Navigate(false,Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        };
        Closing+=(_,e)=>{if(IsBusy){e.Cancel=true;if(!closingAfterCancel){closingAfterCancel=true;_=CloseAfterCancel();}}};
        Closed+=(_,_)=>
        {
            closed=true;agent.StateChanged-=RemoteStateChanged;if(session!=null)session.Ended-=SessionEnded;
            lifetime.Cancel();localNavigation?.Cancel();macNavigation?.Cancel();operation?.Cancel();simple?.Close();lifetime.Dispose();
        };
        message.Text="Select files or folders, then copy to the folder open on the other side.";
        RefreshState();
    }
    static Button Button(string text,Action action)
    {var button=new Button{Content=text,Padding=new Thickness(12,9,12,9)};button.Click+=(_,_)=>action();return button;}
    void Refresh()
    {
        if(closed)return;
        toMac.IsEnabled=!IsBusy&&Ready&&local.SelectedEntries.Count>0&&mac.HasListing;
        toPC.IsEnabled=!IsBusy&&Ready&&mac.SelectedEntries.Count>0&&local.HasListing;
        simpleButton.IsEnabled=!IsBusy;cancel.Content=IsBusy?"Cancel":"Close";
        macDestination.Text=mac.CurrentPath.Length>0?"Into Mac:\n"+mac.CurrentPath:"Open a Mac folder";
        pcDestination.Text=local.CurrentPath.Length>0?"Into PC:\n"+local.CurrentPath:"Open a PC folder";
        macDestination.ToolTip=mac.CurrentPath;pcDestination.ToolTip=local.CurrentPath;
    }
    void RemoteStateChanged()=>Dispatcher.BeginInvoke(()=>{if(!closed)RefreshState();});
    void SessionEnded(string reason)=>Dispatcher.BeginInvoke(()=>
    {
        if(closed)return;sessionExpired=true;operation?.Cancel();macNavigation?.Cancel();RefreshState();
    });
    void RefreshState()
    {
        bool ready=Ready;
        connection.Text=sessionExpired?"Your Mac disconnected. Reconnect, then open Files again."
            :!agent.Available?"The file browser needs mac-lan's remote helper. Simple transfer is still available with a paired Mac."
            :!agent.State.Connected?"Connect to your Mac to browse its folders. You can browse this PC now."
            :!agent.State.PeerAccepts?"On the Mac, open mac-lan → Remote Commands… and enable ‘Let the paired PC run commands on this Mac’ to browse its files. Or use Simple transfer."
            :$"Connected to {agent.State.PeerName}. Copies go into the folder open on the other side; existing files are not replaced.";
        connection.Foreground=ready?Glass.Muted:Glass.Warn;
        mac.SetAvailable(ready,ready?"":"Mac browsing is unavailable. See the connection message above.");
        if(!ready){macNavigation?.Cancel();operation?.Cancel();}
        bool shouldLoad=ready&&!wasReady&&loaded;wasReady=ready;
        if(shouldLoad)_=Navigate(true,mac.CurrentPath.Length>0?mac.CurrentPath:"~");
        Refresh();
    }
    async Task Navigate(bool remote,string path)
    {
        if(closed||IsBusy||(remote&&!Ready))return;
        var pane=remote?mac:local;
        var previous=remote?macNavigation:localNavigation;previous?.Cancel();
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        if(remote)macNavigation=cancellation;else localNavigation=cancellation;
        pane.SetLoading(true);Refresh();
        try
        {
            var listing=remote?await files.ListMacAsync(path,cancellation.Token):await FileBrowserService.ListLocalAsync(path,cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();if(closed||(remote&&!Ready))return;
            pane.ShowListing(listing);
        }
        catch(OperationCanceledException){}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidOperationException)
        {if(!closed&&!cancellation.IsCancellationRequested)pane.ShowError(e.Message);}
        finally
        {
            bool current=ReferenceEquals(remote?macNavigation:localNavigation,cancellation);
            if(current){if(remote)macNavigation=null;else localNavigation=null;if(!closed){pane.SetLoading(false);Refresh();}}
        }
    }
    async Task Copy(bool toMac,IReadOnlyList<BrowserEntry> selection,string destination)
    {
        if(IsBusy||closed||!Ready||selection.Count==0||destination.Length==0||!(toMac?mac:local).HasListing)return;
        var entries=selection.ToArray();
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);operation=cancellation;
        settled=new(TaskCreationOptions.RunContinuationsAsynchronously);busy=true;
        // Stop navigation so its late response cannot change the destination on screen.
        localNavigation?.Cancel();macNavigation?.Cancel();local.SetBusy(true);mac.SetBusy(true);Refresh();
        progress.Value=0;progress.Visibility=Visibility.Visible;progress.IsIndeterminate=true;
        try
        {
            int count=await files.CopyAsync(toMac,entries,destination,new Progress<BrowserCopyProgress>(p=>
            {
                if(closed||!ReferenceEquals(operation,cancellation))return;
                progress.IsIndeterminate=p.BytesTotal<=0;
                progress.Value=p.BytesTotal>0?Math.Clamp(100d*p.BytesDone/p.BytesTotal,0,100):0;
                message.Text=$"Copying {p.Completed+1} of {p.Total}: {p.Name}\n{Size(p.BytesDone)} of {Size(p.BytesTotal)}";
            }),cancellation.Token);
            progress.IsIndeterminate=false;progress.Value=100;
            message.Text=$"Copied {count} item{(count==1?"":"s")} to {(toMac?"Mac":"PC")}: {destination}. Originals stay put.";
        }
        catch(OperationCanceledException){message.Text="Copy stopped. Completed files stay saved; originals stay on the source computer. Refresh the destination before retrying.";}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidOperationException)
        {message.Text=e.Message+"\nAny earlier verified copies stay saved. Originals stay on the source computer.";}
        finally
        {
            busy=false;operation=null;progress.IsIndeterminate=false;
            if(!closed){local.SetBusy(false);mac.SetBusy(false);Refresh();}
            settled.TrySetResult();
        }
        if(!closed&&!closingAfterCancel)await Navigate(toMac,toMac?mac.CurrentPath:local.CurrentPath);
    }
    async Task DropFiles(string[] paths)
    {
        if(IsBusy||closed||!Ready||!mac.HasListing)return;
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        operation=cancellation;preparingDrop=true;
        var preparation=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);dropSettled=preparation;
        localNavigation?.Cancel();macNavigation?.Cancel();local.SetBusy(true);mac.SetBusy(true);Refresh();
        message.Text="Checking dropped items…";
        try
        {
            string destination=mac.CurrentPath;
            var entries=await Task.Run(()=>
            {
                if(paths.Length>100)throw new IOException("Copy up to 100 dropped items at once.");
                return paths.Distinct(StringComparer.OrdinalIgnoreCase).Select(path=>
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    string full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));var attributes=File.GetAttributes(full);
                    if((attributes&FileAttributes.ReparsePoint)!=0)throw new IOException("Choose the original file or folder instead of a link.");
                    return new BrowserEntry(Path.GetFileName(full),full,(attributes&FileAttributes.Directory)!=0,0,null);
                }).ToArray();
            },cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            preparingDrop=false;
            await Copy(true,entries,destination);
        }
        catch(OperationCanceledException){if(!closed)message.Text="Copy cancelled. Originals stay on this PC.";}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException){if(!closed)message.Text=e.Message;}
        finally
        {
            preparingDrop=false;if(ReferenceEquals(operation,cancellation))operation=null;
            if(!closed){local.SetBusy(false);mac.SetBusy(false);Refresh();}
            preparation.TrySetResult();
        }
    }
    void ShowSimple()
    {
        if(IsBusy)return;
        if(simple!=null){simple.Activate();return;}
        var window=new FileTransferWindow(session){Owner=this};simple=window;
        try{window.ShowDialog();}finally{simple=null;Refresh();}
    }
    public Task CancelAndWaitAsync()
    {
        operation?.Cancel();
        return Task.WhenAll(settled?.Task??Task.CompletedTask,dropSettled?.Task??Task.CompletedTask,simple?.CancelAndWaitAsync()??Task.CompletedTask);
    }
    async Task CloseAfterCancel()
    {await CancelAndWaitAsync();simple?.Close();if(!closed)Close();}
    static string Size(long bytes)=>bytes>=1L<<30?$"{bytes/(double)(1L<<30):0.0} GB":bytes>=1<<20?$"{bytes/(double)(1<<20):0.0} MB":bytes>=1024?$"{bytes/1024d:0.0} KB":$"{bytes} B";
}
