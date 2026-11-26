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
    readonly TextBlock message=new(){Foreground=Glass.Muted,TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center};
    readonly ProgressBar progress=new(){Height=4,Minimum=0,Maximum=100,Visibility=Visibility.Collapsed,Margin=new Thickness(0,8,0,0)};
    readonly Grid feedback=new(){Visibility=Visibility.Collapsed,Margin=new Thickness(0,10,0,0)};
    string? macScope;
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
        var layout=new Grid{Margin=new Thickness(16)};
        layout.RowDefinitions.Add(new(){Height=GridLength.Auto});
        layout.RowDefinitions.Add(new());
        layout.RowDefinitions.Add(new(){Height=GridLength.Auto});

        var heading=new DockPanel{Margin=new Thickness(0,0,0,12)};
        simpleButton=Button("Simple transfer…",ShowSimple);
        simpleButton.ToolTip="Send or receive files without Remote Commands";
        DockPanel.SetDock(simpleButton,Dock.Right);
        heading.Children.Add(simpleButton);
        var title=new TextBlock{Text="Files",FontSize=22,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center};
        DockPanel.SetDock(title,Dock.Left);
        heading.Children.Add(title);
        connection.Margin=new Thickness(16,0,12,0);
        connection.VerticalAlignment=VerticalAlignment.Center;
        heading.Children.Add(connection);
        layout.Children.Add(heading);

        var panes=new Grid();
        panes.ColumnDefinitions.Add(new(){MinWidth=300});
        panes.ColumnDefinitions.Add(new(){Width=new GridLength(12)});
        panes.ColumnDefinitions.Add(new(){MinWidth=300});
        panes.RowDefinitions.Add(new());
        panes.RowDefinitions.Add(new(){Height=GridLength.Auto});
        panes.Children.Add(local);
        Grid.SetColumn(mac,2);
        panes.Children.Add(mac);
        var splitter=new GridSplitter{HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Stretch,
            ResizeDirection=GridResizeDirection.Columns,ResizeBehavior=GridResizeBehavior.PreviousAndNext,Background=Brushes.Transparent,ShowsPreview=true,ToolTip="Resize panes"};
        Grid.SetColumn(splitter,1);
        panes.Children.Add(splitter);
        toMac=Button("Copy to Mac →",async()=>await Copy(true,local.SelectedEntries,mac.CurrentPath));
        toPC=Button("← Copy to PC",async()=>await Copy(false,mac.SelectedEntries,local.CurrentPath));
        foreach(var button in new[]{toMac,toPC})
        {
            button.HorizontalAlignment=HorizontalAlignment.Left;
            button.Margin=new Thickness(0,8,0,0);
            Grid.SetRow(button,1);
            panes.Children.Add(button);
        }
        Grid.SetColumn(toPC,2);
        Grid.SetRow(panes,1);
        layout.Children.Add(panes);

        feedback.ColumnDefinitions.Add(new());
        feedback.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var status=new StackPanel{VerticalAlignment=VerticalAlignment.Center};
        status.Children.Add(message);
        status.Children.Add(progress);
        feedback.Children.Add(status);
        cancel=Button("Cancel",async()=>await CancelAndWaitAsync());
        cancel.Margin=new Thickness(12,0,0,0);
        Grid.SetColumn(cancel,1);
        feedback.Children.Add(cancel);
        Grid.SetRow(feedback,2);
        layout.Children.Add(feedback);
        Content=layout;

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
        RefreshState();
    }
    static Button Button(string text,Action action)
    {var button=new Button{Content=text,Padding=new Thickness(12,9,12,9)};button.Click+=(_,_)=>action();return button;}
    void Refresh()
    {
        if(closed)return;
        toMac.IsEnabled=!IsBusy&&Ready&&local.SelectedEntries.Count>0&&mac.HasListing;
        toPC.IsEnabled=!IsBusy&&Ready&&mac.SelectedEntries.Count>0&&local.HasListing;
        simpleButton.IsEnabled=!IsBusy;
        feedback.Visibility=IsBusy||message.Text.Length>0?Visibility.Visible:Visibility.Collapsed;
        cancel.Visibility=IsBusy?Visibility.Visible:Visibility.Collapsed;
        toMac.ToolTip=mac.HasListing?$"Copy selected items into {mac.CurrentPath}":"Open a destination folder on the Mac";
        toPC.ToolTip=local.HasListing?$"Copy selected items into {local.CurrentPath}":"Open a destination folder on this PC";
    }
    void RemoteStateChanged()=>Dispatcher.BeginInvoke(()=>{if(!closed)RefreshState();});
    void SessionEnded(string reason)=>Dispatcher.BeginInvoke(()=>
    {
        if(closed)return;sessionExpired=true;operation?.Cancel();macNavigation?.Cancel();RefreshState();
    });
    void RefreshState()
    {
        var state=agent.State;
        bool ready=!sessionExpired&&state.Connected&&state.PeerAccepts;
        string? scope=ready&&state.PeerFingerprint is string pin?"mac:"+pin:null;
        bool peerChanged=ready&&scope!=macScope;
        if(peerChanged)
        {
            macNavigation?.Cancel();
            operation?.Cancel();
            macScope=scope;
            mac.SetFavoritesScope(scope);
        }
        connection.Text=ready?$"Connected to {state.PeerName}":"";
        string unavailable=sessionExpired?"Your Mac disconnected. Reconnect, then open Files again."
            :!agent.Available?"Mac browsing needs the remote helper. Use Simple transfer to send files to a paired Mac."
            :!state.Connected?"Connect to your Mac to browse its folders."
            :"On the Mac, open mac-lan → Remote Commands… and enable ‘Let the paired PC run commands on this Mac’, or use Simple transfer.";
        mac.SetAvailable(ready,ready?"":unavailable);
        if(!ready)
        {
            macNavigation?.Cancel();
            operation?.Cancel();
            wasReady=false;
        }
        else if(loaded&&(!wasReady||peerChanged)&&!IsBusy)
        {
            if(scope==null&&!wasReady)mac.ResetLocation();
            wasReady=true;
            _=Navigate(true,mac.CurrentPath.Length>0?mac.CurrentPath:"~");
        }
        else if(peerChanged)wasReady=false;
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
        message.Text="Preparing copy…";progress.Value=0;progress.Visibility=Visibility.Visible;progress.IsIndeterminate=true;
        try
        {
            int count=await files.CopyAsync(toMac,entries,destination,new Progress<BrowserCopyProgress>(p=>
            {
                if(closed||!ReferenceEquals(operation,cancellation))return;
                progress.IsIndeterminate=p.BytesTotal<=0;
                progress.Value=p.BytesTotal>0?Math.Clamp(100d*p.BytesDone/p.BytesTotal,0,100):0;
                message.Text=$"{p.Name} · {p.Completed} of {p.Total} complete";
                if(p.BytesTotal>0)message.Text+=$"  ({Size(p.BytesDone)} of {Size(p.BytesTotal)})";
            }),cancellation.Token);
            progress.IsIndeterminate=false;progress.Value=100;
            message.Text=$"Copied {count} item{(count==1?"":"s")} to {(toMac?"Mac":"PC")} · {destination}";
        }
        catch(OperationCanceledException){message.Text="Copy stopped. Completed files are in the destination folder.";}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidOperationException)
        {message.Text=e.Message;}
        finally
        {
            busy=false;operation=null;progress.IsIndeterminate=false;progress.Visibility=Visibility.Collapsed;
            if(!closed){local.SetBusy(false);mac.SetBusy(false);Refresh();}
            settled.TrySetResult();
        }
        if(!closed&&!closingAfterCancel)
        {
            if(toMac?mac.HasListing:local.HasListing)await Navigate(toMac,toMac?mac.CurrentPath:local.CurrentPath);
            RefreshState();
        }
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
            if(!closed&&!closingAfterCancel)RefreshState();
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
