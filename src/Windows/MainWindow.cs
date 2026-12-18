using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MacDow.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
namespace MacDow.Windows;

internal sealed partial class MainWindow : Window
{
    readonly DockPanel root=new();
    readonly Border body=new(){Background=Brushes.Transparent};
    readonly StackPanel setup=new(){Margin=new Thickness(32,28,32,24),MaxWidth=720,HorizontalAlignment=HorizontalAlignment.Stretch};
    readonly ListBox nearby=new();
    readonly TextBlock pairingProgress=new(){TextWrapping=TextWrapping.Wrap,MaxWidth=570,Margin=new Thickness(0,10,0,12)};
    bool discovering;
    readonly ComboBox windows=new(){Width=340,DisplayMemberPath="Label"};
    readonly ComboBox monitors=new(){Width=140,DisplayMemberPath="Id"};
    readonly ComboBox codec=new(){Width=160},resolution=new(){Width=110},fps=new(){Width=80},bitrate=new(){Width=100};
    readonly TextBlock status=new(){Text="Ready to connect",VerticalAlignment=VerticalAlignment.Center,Foreground=Glass.Muted,Margin=new Thickness(20,8,20,10),FontSize=12};
    readonly Button updatesButton=new(){Content="Updates",Padding=new Thickness(12,5,12,5)};
    readonly DispatcherTimer updateTimer=new(){Interval=TimeSpan.FromSeconds(5)};
    readonly Stopwatch updateUptime=Stopwatch.StartNew();
    readonly AutomaticUpdate automaticUpdater;
    bool checkingUpdates,showingUpdates;
    UpdateDialog? updatesDialog;
    readonly Button control=new(){Content="Control Mac",Padding=new Thickness(14,5,14,5)};
    readonly ControlGate gate=new();
    readonly KeyboardHook keyboard;
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromMilliseconds(250)};
    readonly RemoteView desktop;
    Session? session;
    RemoteView? appView;
    Window? appWindow;
    string appLabel="";
    bool appSized;
    FilesWindow? filesWindow;
    AfterEffectsProjectsWindow? aeProjectsWindow;
    ClipLibraryWindow? clipLibraryWindow;
    // Desktop\mac-lan, kept in step with Desktop/mac-lan on the Mac while connected.
    readonly SharedFolder sharedFolder=new();
    // Runs commands on the Mac and accepts them from it; see RemoteAgent.
    readonly RemoteAgent remoteAgent=new();
    TerminalWindow? terminalWindow;
    ClipboardSync? clipboard;
    bool remote,closing,connecting,awaitingFileTransfer,quitting,pendingAfterEffectsLaunch;
    string? preferred=BarPreferencesStore.CurrentUser().LoadPreferredDisplay();
    bool synchronizingMonitors;
    long lastLease;
    ulong controlGeneration;
    bool? controlPermission;
    string? controlIssue;
    HwndSource? source;
    readonly TabBar tabBar;
    readonly DesktopWorkspace desktopWorkspace=new(new DesktopWindows());
    // This PC's Wi-Fi signal while the Mac is being viewed; see WifiLink.
    readonly WifiLink wifiLink=new((code,state)=>Telemetry.Log.Record("wifi-link",code,state));
    long lastWifiRefresh;
    long lastWorkspaceRefresh;
    readonly StackPanel streamSection=new(){Visibility=Visibility.Collapsed};
    readonly TextBlock viewProgress=new(){Text="Waiting for Mac video...",Foreground=Ink,FontSize=15,Margin=new Thickness(16,12,16,12)};
    Button pairButton=null!;
    readonly DispatcherTimer discoveryTimer=new(){Interval=TimeSpan.FromSeconds(8)};
    int lastFound=-1;
    bool paired;
    // Reconnect state lives in memory only. lastHost is the Mac whose identity the user
    // confirmed in this run; resumeToken is the Mac's single-use reconnect credential.
    DiscoveredHost? lastHost;
    string? resumeToken;
    bool resuming,resumeWantsView;
    uint? pendingAppWindow;
    int reconnectAttempt;
    long lastHostErrorResume,pairedAt;
    bool streamAudio=true,resumeWithoutAudio;
    // Macs that approved this PC before. A remembered Mac connects by itself when it
    // appears on the network, unless the user disconnected it in this run.
    readonly TrustedMacs trustedMacs=TrustedMacs.ForCurrentUser();
    bool trustedAttempt,autoConnectSuppressed,confirmingIdentity;
    long autoConnectAfter,autoConnectBackoff=120000;
    TrustedMac? Remembered(DiscoveredHost? host)=>host==null?null:trustedMacs.Find(host.Fingerprint);
    string? lastEndReason;
    readonly DispatcherTimer reconnectTimer=new();
    static readonly TimeSpan[] ReconnectDelays=[TimeSpan.FromSeconds(0.5),TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(2),TimeSpan.FromSeconds(4),TimeSpan.FromSeconds(8),TimeSpan.FromSeconds(15)];
    bool Reconnecting=>resuming||reconnectTimer.IsEnabled;
    string MacName=>lastHost?.Name is {Length:>0} name?name:"your Mac";
    public MainWindow()
    {
        Title="mac-lan - Connect your Mac";WindowStyle=WindowStyle.SingleBorderWindow;ResizeMode=ResizeMode.CanResize;Topmost=false;ShowInTaskbar=true;MinWidth=680;MinHeight=540;Width=840;Height=720;
        Glass.Apply(this);Content=root;
        automaticUpdater=new(UpdateProcess.Call,PrepareUpdateRestart,UpdateProcess.RememberApply,UpdateProcess.StartDetached,()=>{Disconnect();Quit();},UpdateSessionActive);
        updatesButton.Click+=(_,_)=>ShowUpdates();
        tabBar=new TabBar(ShowDesktop,ShowRemote,ShowConnection,ShowUpdates,Quit,m=>SelectMonitor(m),updatesButton,RequestControl,Escape,UserDisconnect,()=>session?.IsReady==true&&CanControlVideo(),ShowFiles,ShowTerminal,filesDropped:DropToAfterEffects,createAfterEffectsShortcut:CreateAfterEffectsShortcut,bundleAfterEffectsProject:ShowAfterEffectsProjects,clipLibrary:ShowClipLibrary);
        remoteAgent.Prompt+=request=>Dispatcher.BeginInvoke(()=>AnswerRemotePrompt(request));
        remoteAgent.PromptWithdrawn+=id=>Dispatcher.BeginInvoke(()=>RemotePrompt.Withdraw(id));
        tabBar.AutoHideChanged+=()=>{if(remote)Position(false);};
        // The Mac desktop's shape is chosen when a stream starts; restart the desktop stream to apply a change.
        tabBar.MatchDisplayChanged+=()=>{if(session is {IsReady:true,SupportsMatchDisplay:true}&&appWindow==null&&(resumeToken!=null||Remembered(lastHost)!=null))session.Abort("Fitting the Mac to this display","display-refit");};
        tabBar.HiddenWhileActive+=()=>{if(remote&&appWindow==null&&!closing){Activate();TryAutomaticControl();}};
        monitors.SelectionChanged+=(_,_)=>{if(!synchronizingMonitors&&monitors.SelectedItem is MonitorArea m)SelectMonitor(m);};
        DockPanel.SetDock(status,Dock.Bottom);root.Children.Add(status);
        root.Children.Add(body);desktop=new RemoteView(HandlePointer,ReportVideo,LogDiagnostic);desktop.VideoInvalidated+=()=>gate.Disarm("video-stale");desktop.KeyframeNeeded+=RequestKeyframe;desktop.Presented+=TryAutomaticControl;desktop.FilesDropped+=DropToAfterEffects;BuildSetup();
        keyboard=new KeyboardHook((code,down)=>session?.Send(new{type="key",code,down}),Escape);keyboard.InputLost+=()=>gate.Disarm("foreground-lost");
        gate.Released+=reason=>{if(reason!=null)LogDiagnostic("control-released",reason,UiHealth());keyboard.Release();if(reason!=null)session?.Send(new{type="release",reason});else session?.Send(new{type="release"});UpdateControl();};
        control.Click+=(_,_)=>{if(gate.CanRoute)gate.Disarm("manual");else Arm();};
        // A PC that already knows a Mac starts as just the bar and connects by itself; the
        // connection page opens on first use, from More, or from a second launch.
        bool quietStart=trustedMacs.Any();
        // The window must not start minimized: the video view would then believe it is hidden and
        // never draw. It opens once, off screen and without focus, and is hidden straight away.
        if(quietStart){ShowActivated=false;ShowInTaskbar=false;WindowStartupLocation=WindowStartupLocation.Manual;Left=-32000;Top=-32000;}
        Loaded+=(_,_)=>{RefreshMonitors();if(quietStart){ShowDesktop();ShowActivated=true;}else ShowSetup();_=FindMac();discoveryTimer.Start();remoteAgent.Start();};
        // Keep looking in the background for a remembered Mac, not only while the page is open.
        discoveryTimer.Tick+=async(_,_)=>{if(!remote&&(IsVisible||!paired&&!autoConnectSuppressed&&trustedMacs.Any()))await FindMac();};
        SourceInitialized+=(_,_)=>{source=HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);source.AddHook(WndProc);Native.AddClipboardFormatListener(source.Handle);if(!Native.RegisterHotKey(source.Handle,901,0x4000|1|2|4,8))status.Text="Escape shortcut unavailable; close button and focus loss still release control.";};
        // On the MacBook tab mac-lan stays out of the taskbar and, while focused, above it.
        Deactivated+=(_,_)=>
        {
            if(appWindow==null)gate.SetContext(session?.IsReady==true,remote,false,"window-deactivated");
            if(!closing&&remote&&appWindow==null)Dispatcher.BeginInvoke(()=>
            {
                if(closing||!remote||appWindow!=null||IsActive||!Native.OtherAppInFrontOn(this))return;
                if(!RefreshDesktopWorkspace())ShowDesktop();
            },DispatcherPriority.Background);
        };
        // Clicking the Mac view brings it forward; put the mac-lan bar back above it right away.
        Activated+=(_,_)=>{Topmost=remote&&session?.IsPaired==true;if(remote)Dispatcher.BeginInvoke(tabBar.KeepAbove,DispatcherPriority.Background);RefreshContext();TryAutomaticControl();};
        timer.Tick+=(_,_)=>Tick();timer.Start();
        reconnectTimer.Tick+=async(_,_)=>{reconnectTimer.Stop();await TryResume();};
        Loaded+=(_,_)=>SendToShortcut.Apply(sharedFolder.SendToMenu);
        Loaded+=async(_,_)=>await CheckUpdates();updateTimer.Tick+=async(_,_)=>{updateTimer.Interval=AutomaticUpdate.CheckInterval(updateUptime.Elapsed);await CheckUpdates();};updateTimer.Start();
        Closing+=async(_,e)=>
        {
            if(closing)return;
            // The window's X only hides the connection page; Quit in the bar ends mac-lan.
            if(!quitting){e.Cancel=true;ShowDesktop();return;}
            if(awaitingFileTransfer){e.Cancel=true;return;}
            if(filesWindow?.IsBusy==true||sharedFolder.IsBusy)
            {
                // Keep the process alive until cancellation has closed the upload and removed any temporary folder ZIP.
                e.Cancel=true;awaitingFileTransfer=true;gate.Disarm("shutdown");session?.Abort("Closed","app-closed");
                await Task.WhenAll(filesWindow?.CancelAndWaitAsync()??Task.CompletedTask,sharedFolder.CancelAndWaitAsync());awaitingFileTransfer=false;Close();return;
            }
            closing=true;Telemetry.Report("shutdown");gate.Disarm("shutdown");desktopWorkspace.Restore();keyboard.Dispose();timer.Stop();updateTimer.Stop();discoveryTimer.Stop();Native.UnregisterHotKey(new WindowInteropHelper(this).Handle,901);Native.RemoveClipboardFormatListener(new WindowInteropHelper(this).Handle);clipboard?.Dispose();clipboard=null;source?.RemoveHook(WndProc);appWindow?.Close();session?.Abort("Closed","app-closed");sharedFolder.Dispose();filesWindow?.Close();aeProjectsWindow?.Close();terminalWindow?.Close();remoteAgent.Dispose();desktop.Dispose();tabBar.Dispose();
        };
    }
    internal void Quit(){quitting=true;Close();}
    long lastKeyframeRequest;
    void RequestKeyframe()
    {
        long now=Environment.TickCount64;
        if(session?.IsReady!=true||!session.SupportsKeyframes||now-lastKeyframeRequest<250)return;
        lastKeyframeRequest=now;session.Send(new{type="keyframe"});
    }
    Button MakeButton(string text,Action action){var b=new Button{Content=text,Margin=new Thickness(0,4,0,4),HorizontalAlignment=HorizontalAlignment.Left};b.Click+=(_,_)=>action();return b;}
    void ShowFiles()
    {
        if(closing||awaitingFileTransfer)return;
        gate.Disarm("files-open");SendLease();
        if(filesWindow!=null){if(filesWindow.WindowState==WindowState.Minimized)filesWindow.WindowState=WindowState.Normal;filesWindow.Activate();return;}
        var current=new FilesWindow(sharedFolder,()=>session,remoteAgent);if(IsVisible)current.Owner=this;filesWindow=current;
        current.Closed+=(_,_)=>{if(ReferenceEquals(filesWindow,current))filesWindow=null;};current.Show();current.Activate();
    }
    // Paths from Explorer's Send to menu, or dropped on mac-lan from elsewhere.
    internal void QueueSend(IReadOnlyList<string> paths)
    {
        if(closing||quitting||paths.Count==0)return;
        sharedFolder.Send(paths);ShowFiles();
    }
    // Clips, folders or .aep files dropped directly onto the MacBook tab in the top bar.
    void DropToAfterEffects(IReadOnlyList<string> paths)
    {
        if(closing||quitting||paths.Count==0)return;
        // The Mac view opens once the game question (if any) is answered, so typing
        // in the question never goes to the Mac.
        SendClipsToAfterEffects(paths,()=>
        {
            if(closing||quitting)return;
            if(paired){connectionWindow?.Close();ShowRemote();}
            else{pendingAfterEffectsLaunch=true;if(!trustedMacs.Any()){ShowConnection();pairingProgress.Text="Connect to your Mac first so mac-lan can send these items to After Effects.";}else _=FindMac();}
        });
    }
    // Handles double-clicking the Windows "After Effects (MacBook)" shortcut (mac-lan.exe --ae [files...]).
    // Double-clicking with no files opens the New / Existing project picker right on Windows;
    // dropping clips or double-clicking a .aep goes straight into After Effects.
    internal void HandleAfterEffectsRequests(IReadOnlyList<AfterEffectsLaunchRequest> requests)
    {
        if(closing||quitting||requests.Count==0)return;
        var paths=requests.SelectMany(r=>r.Paths).ToList();
        if(paths.Count==0)
        {
            ShowAfterEffectsProjects();
            if(!paired)
            {
                sharedFolder.ShowBarBanner("Connecting to your Mac for After Effects…",15);
                if(!trustedMacs.Any()){ShowConnection();pairingProgress.Text="Connect to your Mac once, then the After Effects shortcut will list your projects right here.";}
                else _=FindMac();
            }
            return;
        }
        SendClipsToAfterEffects(paths,()=>
        {
            if(closing||quitting)return;
            if(paired)
            {
                _=LaunchAfterEffectsOnMacAsync();
                connectionWindow?.Close();
                ShowRemote();
                return;
            }
            pendingAfterEffectsLaunch=true;
            sharedFolder.ShowBarBanner("Connecting to your Mac for After Effects…",15);
            if(!trustedMacs.Any()){ShowConnection();pairingProgress.Text="Connect to your Mac once, then the After Effects shortcut will open After Effects right in mac-lan.";}
            else _=FindMac();
        });
    }
    // Each drop that contains videos asks once which game they are from (or Skip), then
    // sends them to After Effects as before. A drop that arrives while the question is
    // open waits for its own question. The question is asked after the drop handler
    // returns so Explorer is never held in its drag operation.
    readonly Queue<(IReadOnlyList<string> Paths,Action? Then)> pendingClipDrops=new();
    bool askingGame;
    void SendClipsToAfterEffects(IReadOnlyList<string> paths,Action? then=null)
    {
        pendingClipDrops.Enqueue((paths.ToArray(),then));
        if(askingGame)return;
        askingGame=true;
        Dispatcher.BeginInvoke(()=>
        {
            try
            {
                while(pendingClipDrops.Count>0&&!closing&&!quitting)
                {
                    var (drop,afterDrop)=pendingClipDrops.Dequeue();
                    string? game=null;
                    if(ClipGames.ContainsClips(drop))
                    {
                        game=GamePickerDialog.Ask(IsVisible?this:null,drop.Count,sharedFolder.KnownGames,sharedFolder.LastGame,sharedFolder.MacName,
                            sharedFolder.Connected?async()=>(await sharedFolder.ListGamesAsync()).Games:null);
                        if(game!=null)sharedFolder.SetLastGame(game);
                    }
                    sharedFolder.SendToAfterEffects(drop,game);
                    afterDrop?.Invoke();
                }
            }
            finally{askingGame=false;}
        },DispatcherPriority.Background);
    }
    async Task LaunchAfterEffectsOnMacAsync()
    {
        sharedFolder.ShowBarBanner("Opening After Effects on your Mac…",8);
        var (ok,message)=await sharedFolder.OpenAfterEffectsAsync();
        sharedFolder.ShowBarBanner(message,ok?5:10);
    }
    void CreateAfterEffectsShortcut()
    {
        var (ok,message)=AfterEffectsLauncher.CreateShortcuts();
        sharedFolder.ShowBarBanner(ok?"Created After Effects (MacBook) shortcut":message,6);
        MessageBox.Show(message,"mac-lan · After Effects shortcut",MessageBoxButton.OK,ok?MessageBoxImage.Information:MessageBoxImage.Warning);
    }
    void ShowAfterEffectsProjects()
    {
        if(closing||quitting)return;
        gate.Disarm("files-open");SendLease();
        if(aeProjectsWindow!=null){if(aeProjectsWindow.WindowState==WindowState.Minimized)aeProjectsWindow.WindowState=WindowState.Normal;aeProjectsWindow.Activate();return;}
        var window=new AfterEffectsProjectsWindow(sharedFolder,()=>{if(paired){connectionWindow?.Close();ShowRemote();}});
        if(IsVisible)window.Owner=this;
        aeProjectsWindow=window;
        window.Closed+=(_,_)=>{if(ReferenceEquals(aeProjectsWindow,window))aeProjectsWindow=null;};
        window.Show();window.Activate();
    }
    void ShowClipLibrary()
    {
        if(closing||quitting)return;
        gate.Disarm("files-open");SendLease();
        if(clipLibraryWindow!=null){if(clipLibraryWindow.WindowState==WindowState.Minimized)clipLibraryWindow.WindowState=WindowState.Normal;clipLibraryWindow.Activate();return;}
        var window=new ClipLibraryWindow(sharedFolder,()=>{if(paired){connectionWindow?.Close();ShowRemote();}});
        if(IsVisible)window.Owner=this;
        clipLibraryWindow=window;
        window.Closed+=(_,_)=>{if(ReferenceEquals(clipLibraryWindow,window))clipLibraryWindow=null;};
        window.Show();window.Activate();
    }
    void ShowTerminal()
    {
        if(closing)return;
        // Typing in the terminal must go to this PC, not to the Mac view.
        gate.Disarm("terminal-open");SendLease();
        // The MacBook tab keeps the Mac picture topmost; an unowned window would open behind it.
        if(terminalWindow!=null){if(IsVisible&&terminalWindow.Owner==null)terminalWindow.Owner=this;terminalWindow.Activate();return;}
        var window=new TerminalWindow(remoteAgent);terminalWindow=window;if(IsVisible)window.Owner=this;
        window.Closed+=(_,_)=>{if(ReferenceEquals(terminalWindow,window))terminalWindow=null;};
        window.Show();window.Activate();
    }
    // A destructive command, an overwrite or a deployment headed for the Mac waits for this answer.
    void AnswerRemotePrompt(RemotePromptRequest request)
    {
        if(closing){remoteAgent.Answer(request.Id,false);return;}
        // The bar's INSECURE switch answers every request without a person. It is clearly
        // marked on the bar and stays off unless the user turns it on.
        if(tabBar.InsecureAutoApprove)
        {
            Telemetry.Report("remote-prompt-allowed","insecure-auto");
            remoteAgent.Answer(request.Id,true);
            return;
        }
        gate.Disarm("remote-prompt");SendLease();
        string origin=request.Origin=="agent"?"REQUEST FROM AN AI AGENT OR LOCAL TOOL":"YOUR COMMAND";
        int answer=RemotePrompt.AskRequest(terminalWindow is {IsVisible:true}?terminalWindow:null,request,origin);
        Telemetry.Report(answer==2?"remote-prompt-always":answer==1?"remote-prompt-allowed":"remote-prompt-denied");
        remoteAgent.Answer(request.Id,answer>0,answer==2);
    }
    // On the MacBook tab, Connection opens over the Mac view instead of leaving it.
    Window? connectionWindow;
    // Another launch of mac-lan was started while this copy runs (possibly hidden).
    internal void ActivateFromSecondLaunch(){if(!closing&&!quitting)ShowConnection();}
    void ShowConnection()
    {
        if(!remote||appWindow!=null){ShowSetup();return;}
        if(connectionWindow!=null){connectionWindow.Activate();return;}
        if(setup.Parent is ScrollViewer old)old.Content=null;
        var window=new Window{Title="mac-lan - Connection",Owner=this,Width=760,Height=640,MinWidth=560,MinHeight=420,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false,
            Content=new ScrollViewer{Content=setup,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled}};
        Glass.Apply(window);
        window.Closed+=(_,_)=>{if(setup.Parent is ScrollViewer host)host.Content=null;connectionWindow=null;};
        connectionWindow=window;window.Show();
    }
    void ShowSetup()
    {
        connectionWindow?.Close();
        gate.Disarm("tab-change");remote=false;desktopWorkspace.Restore();if(appWindow!=null){appWindow.Activate();return;}
        status.Visibility=Visibility.Visible;body.Background=Brushes.Transparent;
        Title=paired?"mac-lan - Connected to your Mac":"mac-lan - Connect your Mac";
        ShowInTaskbar=true;Topmost=false;root.Margin=new Thickness(0);
        WindowStyle=WindowStyle.SingleBorderWindow;ResizeMode=ResizeMode.CanResize;WindowState=WindowState.Normal;Width=840;Height=720;
        if(setup.Parent is ScrollViewer old)old.Content=null;body.Child=new ScrollViewer{Content=setup,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
        tabBar.SetMode(true);Show();
        var selected=DisplayLayout.Select(Native.Monitors(),preferred);Left=(selected.Left+(selected.Width-Width*selected.Dpi/96)/2)*96/selected.Dpi;Top=(selected.Top+Math.Max(12,(selected.Height-Height*selected.Dpi/96)/2))*96/selected.Dpi;Activate();SendLease();
    }
    void ShowDesktop(){gate.Disarm("tab-change");remote=false;Topmost=false;root.Margin=new Thickness(0);body.Child=null;Hide();desktopWorkspace.Restore();tabBar.SetMode(true);RefreshContext();SendLease();status.Text="Windows desktop. Control is released.";}
    void ShowRemote()=>ShowRemote(true);
    void ShowRemote(bool audio)
    {
        if(appWindow!=null){appWindow.Activate();return;}
        if(session?.IsPaired!=true&&Reconnecting){resumeWantsView=true;ShowReconnecting();return;}
        if(session?.IsPaired!=true&&lastHost!=null){ShowEnded("Not connected to "+MacName+".");return;}
        if(session?.IsPaired!=true){ShowSetup();return;}
        gate.RequestAutomaticControl();
        if(!session.IsReady&&!session.IsStarting){Start(false,audio);return;}
        remote=true;ShowInTaskbar=false;WindowStyle=WindowStyle.None;ResizeMode=ResizeMode.NoResize;body.Child=RemotePanel(desktop);Show();Position(false);tabBar.SetMode(false);Activate();RefreshContext();TryAutomaticControl();SendLease();UpdateControl();
    }
    FrameworkElement RemotePanel(RemoteView view)
    {
        if(view.Parent is Panel previous)previous.Children.Remove(view);
        if(view.Parent is Border previousBorder)previousBorder.Child=null;
        status.Visibility=Visibility.Collapsed;
        if(ReferenceEquals(view,desktop))body.Background=Brushes.Black;
        // The progress strip sits above the video (WebView2 cannot be overlaid) and
        // collapses once the first frame is shown, for the desktop and App Priority alike.
        var panel=new DockPanel{Background=Brushes.Black};
        if(viewProgress.Parent is Panel previousNotice)previousNotice.Children.Remove(viewProgress);
        viewProgress.Visibility=view.LastPresented>0?Visibility.Collapsed:Visibility.Visible;
        DockPanel.SetDock(viewProgress,Dock.Top);panel.Children.Add(viewProgress);panel.Children.Add(view);return panel;
    }
    // Discovery runs by itself while the setup page is open and nothing is paired; a refresh keeps the chosen Mac.
    // The Mac refused video. Distinguish a permission problem from a native setup
    // failure instead of always sending the user to Screen Recording settings.
    void ShowVideoUnavailable(string? reason)
    {
        gate.Disarm("tab-change");remote=true;ShowInTaskbar=false;WindowStyle=WindowStyle.None;ResizeMode=ResizeMode.NoResize;
        bool permission=reason?.Contains("Screen Recording",StringComparison.OrdinalIgnoreCase)==true;
        var notice=new StackPanel{MaxWidth=560,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
        notice.Children.Add(new TextBlock{Text="Video is off on your Mac",FontSize=22,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,10)});
        notice.Children.Add(new TextBlock{Text=permission
            ? "macOS has not allowed Screen Recording for this copy of mac-lan. A newly installed or updated mac-lan can need permission again, even when the switch in System Settings already looks on."
            : "mac-lan on your Mac could not prepare video. "+(reason??"The Mac did not report a reason.")+" File transfer is still available.",Foreground=Glass.Muted,LineHeight=21,Margin=new Thickness(0,0,0,14)});
        notice.Children.Add(new TextBlock{Text=permission
            ? "On your Mac:\n1.  System Settings → Privacy & Security → Screen Recording: select mac-lan and remove it with the – button.\n2.  In the mac-lan menu-bar icon, choose Allow Screen Recording… and turn mac-lan on.\n3.  Quit mac-lan from its menu and open it again.\n4.  Here, open Connection and connect again.\n\nDo the same under Accessibility if the menu still shows Allow Keyboard and Mouse…."
            : "On your Mac, open the mac-lan menu and restart sharing. The Mac diagnostic record contains a fixed failure code for this attempt; if it happens again, update mac-lan on the Mac and share that record.",LineHeight=22});
        status.Visibility=Visibility.Collapsed;body.Background=Brushes.Transparent;body.Child=notice;
        Show();Position(false);tabBar.SetMode(false);Activate();SendLease();
    }
    async Task FindMac()
    {
        if(discovering||paired||connecting||closing)return;discovering=true;
        if(nearby.Items.Count==0)pairingProgress.Text="Looking for your Mac on this Wi-Fi or Ethernet network...";
        try
        {
            var result=await UpdateProcess.Call("discover");
            var found=DiscoveredHosts(result);
            if(paired||connecting)return;
            string? previous=(nearby.SelectedItem as DiscoveredHost)?.Fingerprint;
            nearby.ItemsSource=found;nearby.SelectedItem=found.FirstOrDefault(h=>h.Fingerprint==previous)??(found.Count==1?found[0]:null);
            pairingProgress.Text=found.Count==0?(result.GetProperty("message").GetString()??"")+" This list refreshes automatically.":found.Count==1?"Found your Mac. Choose Connect.":"Choose your Mac, then Connect.";
            if(!autoConnectSuppressed&&!confirmingIdentity&&!Reconnecting&&Environment.TickCount64>=autoConnectAfter&&found.FirstOrDefault(h=>Remembered(h)!=null) is DiscoveredHost known){nearby.SelectedItem=known;ConnectRemembered(known,false);}
            if(found.Count!=lastFound){lastFound=found.Count;Telemetry.Report(found.Count==0?"discovery-empty":"discovery-ready","ok",found.Count);}
        }
        catch(Exception e){Telemetry.Report("discovery-failed",e.GetType().Name);if(!paired&&!connecting)pairingProgress.Text="Could not search this network yet. Keep the Mac app open on the same network; mac-lan keeps looking.";}
        finally{discovering=false;nearby.IsEnabled=!connecting&&!paired&&nearby.Items.Count>0;pairButton.IsEnabled=!paired&&!connecting&&nearby.SelectedItem is DiscoveredHost;}
    }
    async Task ConnectNearby()
    {
        if(connecting||paired)return;
        if(nearby.SelectedItem is not DiscoveredHost selected){pairingProgress.Text="Find and select your Mac first.";return;}
        string identity=Pairing.IdentityCode(selected.Fingerprint);
        // An identical fingerprint is the Mac whose ID the user already confirmed in this run.
        if(Remembered(selected)!=null){autoConnectSuppressed=false;ConnectRemembered(selected,true);return;}
        bool known=lastHost?.Fingerprint==selected.Fingerprint;
        if(!known)
        {
            // Discovery keeps running behind the modal dialog; it must not auto-connect elsewhere meanwhile.
            confirmingIdentity=true;
            try{if(!ConfirmDialog.Ask(this,"Is this your Mac?",identity,"Check that the mac-lan menu on your Mac shows this same Mac ID. The network name alone is not proof. Your Mac then asks once to allow the connection, and remembers this PC afterwards.","Continue"))return;}
            finally{confirmingIdentity=false;}
        }
        connecting=true;Disconnect();lastHost=selected;resumeToken=null;
        pairButton.IsEnabled=false;pairButton.Content="Waiting for Mac...";nearby.IsEnabled=false;
        string number=System.Security.Cryptography.RandomNumberGenerator.GetInt32(100000,1000000).ToString();
        pairingProgress.Text="Pairing number: "+number+"\nOn the Mac, approve only the request showing this number. Approval expires in 45 seconds.";
        status.Text="Waiting for Mac approval: "+number;
        var s=CreateSession();
        Telemetry.Report("pairing-start");
        try{await s.ConnectGuided(selected,number);}
        catch(Exception e){connecting=false;pairButton.Content="Connect";pairButton.IsEnabled=nearby.SelectedItem is DiscoveredHost;nearby.IsEnabled=nearby.Items.Count>0;Telemetry.Report("pairing-failed",e.GetType().Name);s.Abort(e.Message,"connect-failed",e);pairingProgress.Text=status.Text="Pairing failed. Keep mac-lan running on the Mac and approve the matching request there.";}
    }
    Session CreateSession()
    {
        var s=new Session();session=s;controlPermission=null;controlIssue=null;
        s.Message+=m=>Dispatcher.BeginInvoke(()=>HandleMessage(s,m));
        // Each connection owns its dependency queue and scheduling flag. A late
        // callback from an old connection cannot consume a new stream's frames.
        var frames=new EncodedFrameQueue();int frameScheduled=0;
        bool CurrentStream()=>session==s&&s.IsReady&&(remote||appWindow!=null);
        var audio=new AudioDispatchQueue(action=>Dispatcher.BeginInvoke(action,DispatcherPriority.Background),b=>{if(CurrentStream())(appView??desktop).PlayAudio(b);});
        s.AudioQueue=audio;
        s.Frame+=b=>
        {
            // One bounded background drain prevents audio from flooding the UI when
            // application startup delays it. Old PCM may be shed independently.
            if(b.Length>9&&b[0]==4){audio.Enqueue(b);return;}
            frames.Enqueue(b,Environment.TickCount64);
            Volatile.Write(ref s.VideoQueueFrames,frames.Count);Volatile.Write(ref s.VideoQueueBytes,frames.Bytes);
            if(Interlocked.Exchange(ref frameScheduled,1)!=0)return;
            Dispatcher.BeginInvoke(()=>
            {
                Interlocked.Exchange(ref frameScheduled,0);
                if(CurrentStream())(appView??desktop).Frames(frames,CurrentStream);
                else frames.Clear();
                Volatile.Write(ref s.VideoQueueFrames,frames.Count);Volatile.Write(ref s.VideoQueueBytes,frames.Bytes);
            },DispatcherPriority.Background);
        };
        s.Ended+=why=>Dispatcher.BeginInvoke(()=>{if(session==s){desktopWorkspace.Restore();clipboard?.Dispose();clipboard=null;sharedFolder.Detach();paired=false;connecting=false;pairButton.Content="Connect";pairButton.IsEnabled=nearby.SelectedItem is DiscoveredHost;nearby.IsEnabled=nearby.Items.Count>0;streamSection.Visibility=Visibility.Collapsed;Telemetry.Report("stream-ended");gate.Disarm("disconnected");(appView??desktop).Clear();if(appWindow!=null)appWindow.Title=AppTitle();HandleEnded(s,why);}});
        return s;
    }
    void HandleMessage(Session s,JsonElement m)
    {
        if(session!=s||!m.TryGetProperty("type",out var t))return;
        switch(t.GetString())
        {
            case "catalog":bool fresh=connecting,wasResume=resuming;paired=true;connecting=false;resuming=false;pairedAt=Environment.TickCount64;resumeToken=s.ResumeToken;trustedAttempt=false;autoConnectBackoff=120000;if(s.TrustedDevice is var(device,secret)&&lastHost!=null){trustedMacs.Remember(new(lastHost.Name,lastHost.Fingerprint,device,secret));Telemetry.Report("mac-remembered");}if(wasResume)Telemetry.Report("session-resumed");clipboard?.Dispose();clipboard=s.TransferTarget is TransferTarget shared?new ClipboardSync(shared):null;if(s.SupportsRemote&&s.TransferTarget is TransferTarget remoteTarget)remoteAgent.Link(remoteTarget);else remoteAgent.Unlink();if(s.TransferTarget is TransferTarget folderTarget)sharedFolder.Attach(folderTarget,lastHost?.Name);
                // A fresh pairing already approved viewing, so close the connection page and show the Mac.
                if(pendingAfterEffectsLaunch)
                {
                    pendingAfterEffectsLaunch=false;
                    Dispatcher.BeginInvoke(()=>{if(session==s&&paired){_=LaunchAfterEffectsOnMacAsync();connectionWindow?.Close();ShowRemote();}},DispatcherPriority.Background);
                }
                else if(fresh&&wasResume)Dispatcher.BeginInvoke(()=>{if(session==s&&paired)ResumeView();},DispatcherPriority.Background);
                else if(fresh)Dispatcher.BeginInvoke(()=>{if(session==s&&paired){connectionWindow?.Close();ShowRemote();}},DispatcherPriority.Background);
                Title="mac-lan - Connected to your Mac";pairButton.Content="Connected";pairButton.IsEnabled=false;streamSection.Visibility=Visibility.Visible;Telemetry.Report("pairing-approved");windows.ItemsSource=m.GetProperty("windows").EnumerateArray().Select(w=>new WindowChoice(w.GetProperty("id").GetUInt32(),w.GetProperty("app").GetString()+" - "+w.GetProperty("title").GetString(),w.GetProperty("app").GetString()??"Mac app")).ToList();status.Text=pairingProgress.Text=s.VideoError is string videoError?"Connected for files. Video is unavailable on your Mac: "+videoError:"Connected. Use MacBook to view the desktop, or Files to send items to your Mac.";SendLease();break;
            case "ready":Telemetry.Report("stream-started");viewProgress.Text="Mac approved viewing. Waiting for the first video frame...";viewProgress.Visibility=Visibility.Visible;status.Text="Mac approved viewing. Waiting for video; control stays off.";RefreshContext();SendLease();break;
            case "pong":if(m.TryGetProperty("stamp",out var stamp)){double ms=Stopwatch.GetElapsedTime(stamp.GetInt64()).TotalMilliseconds;if(ms<10000){status.Text=$"{(gate.CanRoute?"CONTROLLING MAC":"VIEW ONLY")} | RTT {ms:F0} ms | {(appView??desktop).VideoStats}";if(appWindow!=null)appWindow.Title=AppTitle();}}break;
            case "video":(appView??desktop).Configure(m);if(appView!=null&&!appSized)FitAppWindow(m);break;
            case "controlStatus":HandleControlStatus(m);break;
            case "cursor":(appView??desktop).ShowMacCursor(m);break;
            case "error":case "status":var msg=m.TryGetProperty("message",out var v)?v.GetString():"Mac status changed";status.Text=msg;if(t.GetString()=="error"){Telemetry.Report("capture-failed","host-error");viewProgress.Text=msg;viewProgress.Visibility=Visibility.Visible;}if(m.TryGetProperty("paused",out var paused)&&paused.GetBoolean()){gate.Disarm("mac-paused");(appView??desktop).Clear();viewProgress.Text=msg;viewProgress.Visibility=Visibility.Visible;}break;
        }
    }
    void Start(bool app,bool audio=true)
    {
        if(session==null||!session.IsPaired){status.Text="Connect to your Mac first, then choose what to view.";return;}
        if(session.VideoError is string videoError){if(app){ShowSetup();status.Text=pairingProgress.Text="Connected for files. Video is unavailable on your Mac: "+videoError;}else ShowVideoUnavailable(videoError);return;}
        if(session.IsReady||session.IsStarting)
        {
            // A Mac stream cannot change source in place. With a reconnect token the
            // switch ends this stream and resumes without another approval on the Mac.
            if(app&&appWindow==null&&resumeToken!=null&&windows.SelectedItem is WindowChoice target){pendingAppWindow=target.ID;session.Abort("Switching to "+target.App,"view-switch");return;}
            if(app&&appWindow==null){status.Text=pairingProgress.Text="Disconnect and connect again to open a single window. This Mac app does not support switching views while connected.";return;}
            ShowRemote();return;
        }
        if(session.MaxFPS<60){ShowSetup();status.Text=pairingProgress.Text=$"Update mac-lan on your Mac for 60 fps. The connected Mac host supports up to {session.MaxFPS} fps.";return;}
        uint id=0;if(app){if(windows.SelectedItem is not WindowChoice selected){status.Text="Select a specific window first.";return;}id=selected.ID;appLabel=selected.App;appSized=false;}
        gate.Disarm("stream-start");viewProgress.Text="Approve viewing on your Mac. Video starts after you choose Allow.";viewProgress.Visibility=Visibility.Visible;
        if(app)
        {
            remote=false;desktopWorkspace.Restore();body.Child=null;appView=new RemoteView(HandlePointer,ReportVideo,LogDiagnostic);appView.VideoInvalidated+=()=>gate.Disarm("video-stale");appView.KeyframeNeeded+=RequestKeyframe;
            appWindow=new Window{Title=appLabel,Width=1100,Height=740,MinWidth=400,MinHeight=300,Content=RemotePanel(appView),WindowStartupLocation=WindowStartupLocation.CenterScreen};Glass.Apply(appWindow);
            appWindow.Activated+=(_,_)=>RefreshContext();appWindow.Deactivated+=(_,_)=>gate.SetContext(session?.IsReady==true,true,false,"window-deactivated");
            appWindow.Closed+=(_,_)=>{gate.Disarm("disconnected");if(session?.IsReady==true||session?.IsStarting==true)session.Abort("App window closed","app-window-closed");appView.Dispose();appView=null;appWindow=null;if(!closing){tabBar.DockTo(DisplayLayout.Select(Native.Monitors(),preferred));ShowDesktop();}};
            Hide();tabBar.Suspend();appWindow.Show();
        }
        else{remote=true;gate.RequestAutomaticControl();ShowInTaskbar=false;WindowStyle=WindowStyle.None;ResizeMode=ResizeMode.NoResize;body.Child=RemotePanel(desktop);Show();Position(false);tabBar.SetMode(false);Activate();}
        var profile=codec.SelectedItem as StreamProfile??StreamProfile.DefaultHardware;
        streamAudio=audio;
        session.Send(profile.CreateStart(id,(int)resolution.SelectedItem,(int)fps.SelectedItem,(int)bitrate.SelectedItem,app?null:MacDisplaySize(),audio));
        Telemetry.Report("stream-request");status.Text=pairingProgress.Text="Waiting for you to choose Allow on your Mac. Video starts after that approval.";
    }
    // Network drops, a sleeping Mac, view switches and closing App Priority resume with the
    // Mac's reconnect token. A user disconnect, quitting, or a Mac without tokens does not.
    // Connects to a Mac that remembered this PC, without the identity dialog or a Mac prompt.
    void ConnectRemembered(DiscoveredHost host,bool show)
    {
        if(paired||connecting||Remembered(host)==null)return;
        CancelReconnect();Disconnect();lastHost=host;resumeToken=null;resumeWantsView=show;
        pairButton.IsEnabled=false;pairButton.Content="Connecting...";nearby.IsEnabled=false;
        status.Text=pairingProgress.Text="Connecting to "+host.Name+"...";
        _=TryResume();
    }
    // The Mac desktop size that exactly fills the Mac view on the chosen display, when the user
    // asked for that and the Mac can do it.
    (int Width,int Height)? MacDisplaySize()
    {
        if(!tabBar.MatchDisplay||session?.SupportsMatchDisplay!=true)return null;
        var all=Native.Monitors();if(all.Count==0)return null;
        var monitor=DisplayLayout.Select(all,preferred);
        if(Native.ScreenBounds(monitor.Id) is not var (_,_,width,height))return null;
        return MacDisplayFit.For(width,height,(int)Math.Round(tabBar.VideoTopInset*monitor.Dpi/96.0));
    }
    void UserDisconnect(){autoConnectSuppressed=true;Disconnect();}
    void ForgetRememberedMacs()
    {
        int count=trustedMacs.ForgetAll();
        remoteAgent.ForgetStandby();
        status.Text=pairingProgress.Text=count<0?"Could not update the remembered Mac list on this PC. Try again.":count==0?"No Macs are remembered on this PC.":$"Forgot {count} remembered Mac(s). The next connection asks for approval on the Mac.";
    }
    void HandleEnded(Session s,string why)
    {
        // The window is already closed during shutdown; showing a notice on it throws.
        if(closing)return;
        string? code=s.EndCode;
        // An unreachable address is searched for again before the next attempt.
        if(code=="connect-failed")addressStale=true;
        bool first=!resuming&&!reconnectTimer.IsEnabled;
        // Only a connection that stayed up for a while earns a fresh set of attempts, so a
        // session that keeps failing right after it resumes cannot reconnect forever.
        if(first&&Environment.TickCount64-pairedAt>=30000)reconnectAttempt=0;
        // A resume attempt that reached the Mac but ended before a new catalog has spent
        // or lost its token; only an unreachable Mac keeps it for another try.
        if(resuming&&code!="connect-failed")resumeToken=null;
        // Only the Mac's explicit refusal forgets a remembered Mac; a restart, update or
        // dropped connection keeps the credential for the next attempt.
        if(code=="unknown-device"&&lastHost!=null){trustedMacs.Forget(lastHost.Fingerprint);why="Your Mac no longer remembers this PC. Choose Reconnect and approve it on the Mac.";}
        trustedAttempt=false;
        resuming=false;
        bool resumable=(resumeToken!=null||Remembered(lastHost)!=null)&&lastHost!=null&&!closing&&!quitting&&code is not ("app-closed" or "disposed" or "user-disconnect");
        // A Mac capture error keeps the pairing (files, clipboard) but does not restart video by
        // itself, and a second one within a minute stops reconnecting so an error cannot loop.
        if(first)resumeWithoutAudio=resumable&&remote&&appWindow==null&&streamAudio&&code=="host-error"&&why.Contains("SCStreamErrorDomain Code=-3818 ",StringComparison.Ordinal);
        if(first&&resumable&&code=="host-error"&&!resumeWithoutAudio){if(Environment.TickCount64-lastHostErrorResume<60000)resumable=false;else lastHostErrorResume=Environment.TickCount64;}
        lastEndReason=why;
        if(first&&resumable){resumeWantsView=resumeWithoutAudio||code is not ("view-switch" or "app-window-closed" or "host-error")&&remote&&appWindow==null||code=="display-refit";if(code!="view-switch")pendingAppWindow=null;}
        if(resumable&&reconnectAttempt<ReconnectDelays.Length)
        {
            bool immediate=first&&code is "view-switch" or "app-window-closed" or "display-refit";
            reconnectTimer.Interval=immediate?TimeSpan.Zero:ReconnectDelays[reconnectAttempt];if(!immediate)reconnectAttempt++;reconnectTimer.Start();
            status.Text=pairingProgress.Text=immediate?"Updating the connection to "+MacName+"…":"Reconnecting to "+MacName+"… ("+why+")";
            if(remote&&appWindow==null&&!immediate)ShowReconnecting();
            if(appWindow!=null){viewProgress.Text="Reconnecting to "+MacName+"…";viewProgress.Visibility=Visibility.Visible;}
            return;
        }
        // Each time automatic connection gives up, wait longer (2, 4, 8 ... up to 30 minutes).
        pendingAppWindow=null;resumeToken=null;autoConnectAfter=Environment.TickCount64+autoConnectBackoff;autoConnectBackoff=Math.Min(autoConnectBackoff*2,30*60*1000);
        status.Text=pairingProgress.Text=why;
        viewProgress.Text=why+" Open Connection to reconnect.";viewProgress.Visibility=Visibility.Visible;
        if(remote&&appWindow==null)ShowEnded(why);
    }
    async Task TryResume()
    {
        var remembered=Remembered(lastHost);
        if(closing||quitting||session?.IsPaired==true||lastHost==null||resumeToken==null&&remembered==null){resuming=false;return;}
        if(session!=null){var old=session;session=null;_=old.DisposeAsync();}
        resuming=true;connecting=true;
        // The Mac may have moved to another address on the same network; prefer the latest discovery result.
        var host=nearby.Items.OfType<DiscoveredHost>().FirstOrDefault(h=>h.Fingerprint==lastHost.Fingerprint)??lastHost;
        // A restarted Mac (an update, Stop/Start Sharing) listens on a new port. The periodic search
        // does not run on the MacBook or Windows tab, so after an attempt that could not reach the
        // Mac, search again here; otherwise every retry and the Reconnect button hit the old port.
        if(addressStale)
        {
            addressStale=false;int attempt=++resumeGeneration;
            var located=await Locate(lastHost.Fingerprint);
            if(attempt!=resumeGeneration||closing||quitting||lastHost==null)
            {
                // Cancelled while searching (Disconnect, quit) or replaced by a newer attempt.
                if(session==null&&!resuming){connecting=false;pairButton.IsEnabled=!paired&&nearby.SelectedItem is DiscoveredHost;nearby.IsEnabled=nearby.Items.Count>0;}
                return;
            }
            if(located!=null){Telemetry.Report(located.Address==host.Address&&located.Port==host.Port?"resume-address-same":"resume-address-updated");host=located;lastHost=located;}
            else Telemetry.Report("resume-address-missing");
        }
        var s=CreateSession();Telemetry.Report("session-resume-start");
        trustedAttempt=resumeToken==null;
        try{if(resumeToken!=null)await s.ConnectResume(host,resumeToken);else await s.ConnectTrusted(host,remembered!.Device,remembered.Token);}
        catch(Exception e){s.Abort("Could not reach "+MacName+".","connect-failed",e);}
    }
    void CancelReconnect(){resumeWithoutAudio=false;reconnectTimer.Stop();resuming=false;reconnectAttempt=0;pendingAppWindow=null;resumeGeneration++;}
    bool addressStale;
    int resumeGeneration;
    static List<DiscoveredHost> DiscoveredHosts(JsonElement result)
    {
        var found=new List<DiscoveredHost>();
        if(result.GetProperty("ok").GetBoolean()&&result.TryGetProperty("hosts",out var hosts)&&hosts.ValueKind==JsonValueKind.Array)
            foreach(var h in hosts.EnumerateArray().Take(32))
                if(DiscoveredHost.TryCreate(h.GetProperty("name").GetString()??"",h.GetProperty("address").GetString()??"",h.GetProperty("port").GetInt32(),h.GetProperty("fingerprint").GetString()??"",out var valid))found.Add(valid!);
        return found;
    }
    // Finds the current address and port of a Mac by its pinned identity; null when it is not advertising.
    static async Task<DiscoveredHost?> Locate(string fingerprint)
    {
        try{return DiscoveredHosts(await UpdateProcess.Call("discover")).FirstOrDefault(h=>h.Fingerprint==fingerprint);}
        catch(Exception e){Telemetry.Report("discovery-failed",e.GetType().Name);return null;}
    }
    void ManualReconnect()
    {
        if((resumeToken!=null||Remembered(lastHost)!=null)&&lastHost!=null){CancelReconnect();autoConnectSuppressed=false;resumeWantsView=true;ShowReconnecting();_=TryResume();return;}
        // If the Mac's ID changed (its saved identity was reset), select it by name so pairing can start, with the identity check.
        if(lastHost!=null)nearby.SelectedItem=nearby.Items.OfType<DiscoveredHost>().FirstOrDefault(h=>h.Fingerprint==lastHost.Fingerprint)??nearby.Items.OfType<DiscoveredHost>().FirstOrDefault(h=>h.Name==lastHost.Name)??nearby.SelectedItem;
        ShowSetup();
        if(nearby.SelectedItem is DiscoveredHost)_=ConnectNearby();
    }
    void ResumeView()
    {
        connectionWindow?.Close();
        if(pendingAppWindow is uint id&&windows.ItemsSource is IEnumerable<WindowChoice> list&&list.FirstOrDefault(w=>w.ID==id) is WindowChoice choice){pendingAppWindow=null;windows.SelectedItem=choice;Start(true);return;}
        pendingAppWindow=null;
        if(appWindow!=null){viewProgress.Text="Reconnected. Close this window and open it again from Connection to keep viewing.";viewProgress.Visibility=Visibility.Visible;return;}
        if(resumeWantsView)ShowRemote(!resumeWithoutAudio);
        else if(remote)ShowNotice("Connected to "+MacName,(lastEndReason is {Length:>0} reason?"Video stopped: "+reason+" ":"")+"Files and clipboard are still connected.",("Show Mac",ShowRemote,true),("Back to Windows",ShowDesktop,false));
    }
    void ShowReconnecting()=>ShowNotice("Reconnecting to "+MacName+"…","The connection dropped. mac-lan is reconnecting without a new approval on your Mac. Keep both computers on the same network.",("Back to Windows",ShowDesktop,false));
    void ShowEnded(string why)=>ShowNotice("Disconnected from "+MacName,why,("Reconnect",ManualReconnect,true),("Back to Windows",ShowDesktop,false));
    // A centered notice on the MacBook tab instead of a black, topmost screen.
    void ShowNotice(string title,string text,params (string Label,Action Act,bool Primary)[] actions)
    {
        gate.Disarm("tab-change");remote=true;Topmost=false;ShowInTaskbar=false;WindowStyle=WindowStyle.None;ResizeMode=ResizeMode.NoResize;
        var notice=new StackPanel{MaxWidth=520,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
        notice.Children.Add(new TextBlock{Text=title,FontSize=22,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,10)});
        notice.Children.Add(new TextBlock{Text=text,Foreground=Glass.Muted,TextWrapping=TextWrapping.Wrap,LineHeight=21,Margin=new Thickness(0,0,0,18)});
        var row=new StackPanel{Orientation=Orientation.Horizontal};
        foreach(var (label,act,primary) in actions)
        {
            var button=new Button{Content=label,Padding=new Thickness(16,7,16,7),Margin=new Thickness(0,0,10,0),MinWidth=120};
            if(primary)button.Style=(Style)FindResource("PrimaryButton");
            button.Click+=(_,_)=>act();row.Children.Add(button);
        }
        notice.Children.Add(row);
        if(viewProgress.Parent is Panel previousNotice)previousNotice.Children.Remove(viewProgress);
        status.Visibility=Visibility.Collapsed;body.Background=Brushes.Transparent;body.Child=notice;
        Show();Position(false);tabBar.SetMode(false);Activate();Topmost=false;SendLease();
    }
    void Arm(bool focusViewer=true)
    {
        if(focusViewer)(appView??desktop).Focus();RefreshContext();
        if(!gate.Arm()){status.Text="Connect, wait for a fresh frame and focus the remote window first.";return;}
        if(ControlVideoBlockReason() is string blocked){gate.Disarm(blocked);status.Text="Waiting for fresh video; control remains off.";return;}
        try{keyboard.Install(new WindowInteropHelper(appWindow??this).Handle);controlIssue=null;controlGeneration++;LogDiagnostic("control-armed","ok",UiHealth());SendLease();UpdateControl();}catch(Exception ex){LogDiagnostic("control-failed","keyboard-unavailable",error:ex);gate.Disarm("keyboard-unavailable");status.Text="Cannot acquire keyboard: "+ex.Message;}
    }
    void RequestControl(){if(session?.IsReady!=true)return;ShowRemote();Dispatcher.BeginInvoke(()=>{(appWindow??this).Activate();Arm();},DispatcherPriority.Input);}
    void TryAutomaticControl()
    {
        if(!remote||appWindow!=null||closing)return;
        RefreshContext();
        if(gate.TryAutomaticArm(controlPermission,CanControlVideo()))Arm();
    }
    bool OwnerIsForeground()=>Native.GetForegroundWindow()==new WindowInteropHelper(appWindow??this).Handle;
    void RefreshContext()=>gate.SetContext(session?.IsReady==true,remote||appWindow!=null,OwnerIsForeground());
    void UpdateControl(){control.Content=gate.CanRoute?"Stop control":"Control Mac";control.Background=gate.CanRoute?Glass.Warn:Glass.Fill;control.Foreground=gate.CanRoute?Brushes.Black:Ink;control.IsEnabled=gate.CanRoute||session?.IsReady==true&&CanControlVideo();control.ToolTip=control.IsEnabled?"Keyboard and mouse control is optional.":"Available once fresh Mac video arrives.";(appView??desktop).SetArmed(gate.CanRoute);}
    void Escape(){gate.Disarm("manual");if(appWindow==null)ShowDesktop();else{appWindow.Title=AppTitle();UpdateControl();}}
    string? ControlVideoBlockReason()=>session==null?"disconnected":VideoFreshness.BlockReason(controlPermission,(appView??desktop).LastPresented,session.NativeAlive,session.LastFrame,Stopwatch.GetTimestamp(),Stopwatch.Frequency);
    bool CanControlVideo()=>ControlVideoBlockReason()==null;
    void SendLease(){if(session?.IsReady==true||session?.IsPaired==true&&session.CanTransfer){bool ready=session.IsReady;lastLease=Stopwatch.GetTimestamp();session.Send(new{type="lease",active=ready&&gate.CanRoute,generation=controlGeneration,view=ready&&(remote||appWindow!=null),stamp=lastLease});}}
    void Tick()
    {
        session?.UiTick();
        bool viewing=session?.IsReady==true&&(remote||appWindow!=null);
        if(!viewing){if(lastWifiRefresh!=0){lastWifiRefresh=0;wifiLink.Forget();}}
        else if(lastWifiRefresh==0||Environment.TickCount64-lastWifiRefresh>=5000){lastWifiRefresh=Environment.TickCount64;wifiLink.Refresh();}
        if(lastWorkspaceRefresh==0||Environment.TickCount64-lastWorkspaceRefresh>=1000){lastWorkspaceRefresh=Environment.TickCount64;RefreshDesktopWorkspace();}
        if(session?.IsPaired==true&&(lastUiHealth==0||Stopwatch.GetElapsedTime(lastUiHealth).TotalSeconds>=5)){lastUiHealth=Stopwatch.GetTimestamp();LogDiagnostic("ui-health","ok",UiHealth());}
        // Re-raise only when something is actually out of order; raising every tick made the bar flicker.
        if(remote&&appWindow==null&&IsVisible&&session?.IsPaired==true&&!Native.OtherAppInFrontOn(this))
        {
            if(Native.TaskbarAbove(this))Native.KeepAbove(this);
            if(Native.IsAbove(this,tabBar))tabBar.KeepAbove();
        }
        RefreshContext();string? videoBlocked=ControlVideoBlockReason();if(gate.CanRoute&&videoBlocked!=null)gate.Disarm(videoBlocked);TryAutomaticControl();UpdateControl();
        var directTransfer=sharedFolder.DirectTransferStatus();
        string? barDetail=directTransfer?.Text??(Reconnecting&&!paired?"Reconnecting…":session?.IsStarting==true?"Waiting for Mac approval":session?.IsReady==true&&(appView??desktop).LastPresented==0?"Waiting for video":session?.IsReady==true&&(remote||appWindow!=null)&&!gate.CanRoute?controlIssue??(videoBlocked is "video-stale" or "native-heartbeat-stale"?"Video catching up":remote?"Control paused":"Click Mac to control"):viewing?(wifiLink.WeakNote??(streamAudio?null:"Mac sound unavailable")):null);
        tabBar.SetConnection(paired,gate.CanRoute,barDetail,directTransfer?.Progress);
        if((appView??desktop).LastPresented>0)viewProgress.Visibility=Visibility.Collapsed;
        if(appWindow!=null)appWindow.Title=AppTitle();
        SendLease();
    }
    void HandlePointer(JsonElement m)
    {
        if(m.TryGetProperty("type",out var eventType)&&eventType.GetString()=="blur"){gate.Disarm(m.TryGetProperty("reason",out var reason)&&reason.ValueKind==JsonValueKind.String&&reason.GetString()=="pointer-cancel"?"pointer-cancel":"viewer-blur");return;}
        if(eventType.ValueKind==JsonValueKind.String&&eventType.GetString()=="requestControl")
        {
            // The first desktop click is an explicit local request, consumed by the viewer.
            // Never activate a window or route input from an unfocused or stale view.
            if(session?.IsReady==true&&(remote||appWindow!=null)&&OwnerIsForeground()&&CanControlVideo())Arm(false);
            return;
        }
        if(!gate.CanRoute||!OwnerIsForeground())return;
        var type=m.GetProperty("type").GetString();if(type is "move" or "button" or "scroll")session?.Send(m);
    }
    void HandleControlStatus(JsonElement m)
    {
        if(!m.TryGetProperty("code",out var code)||code.ValueKind!=JsonValueKind.String)return;
        bool wasDenied=controlPermission==false;
        if(m.TryGetProperty("controlPermission",out var permission)&&permission.ValueKind is JsonValueKind.True or JsonValueKind.False)controlPermission=permission.GetBoolean();
        if(wasDenied&&controlPermission==true)controlIssue=null;
        if(controlPermission==false)
        {
            controlIssue="Allow Accessibility on your Mac to control";
            if(gate.CanRoute)gate.Disarm("mac-permission");
            status.Text=remote?"Allow mac-lan under Accessibility on your Mac. Control starts automatically on the MacBook tab once permission and video are ready.":"On your Mac, open System Settings > Privacy & Security > Accessibility and allow mac-lan. Then click the Mac desktop again.";
            UpdateControl();return;
        }
        switch(code.GetString())
        {
            case "ready":controlIssue=null;break;
            case "accessibility-missing":controlIssue="Allow Accessibility on your Mac to control";gate.Disarm("mac-permission");status.Text=remote?"Allow mac-lan under Accessibility on your Mac. Control starts automatically on the MacBook tab once permission and video are ready.":"On your Mac, open System Settings > Privacy & Security > Accessibility and allow mac-lan. Then click the Mac desktop again.";break;
            case "scope-blocked":controlIssue="Control paused: refocus the selected Mac window";gate.Disarm("mac-scope");break;
            case "lease-expired":case "stale-input":case "generation-revoked":
                if(ControlReports.AboutEarlierSession(m.TryGetProperty("generation",out var reported)&&reported.ValueKind==JsonValueKind.Number&&reported.TryGetUInt64(out ulong earlier)?earlier:null,controlGeneration)){LogDiagnostic("control-report-stale",code.GetString()!,UiHealth());return;}
                controlIssue=remote?"Control recovering automatically":"Control paused: click Mac to control";gate.Disarm("mac-watchdog");break;
            case "input-overflow":controlIssue="Control paused: Mac input was too fast";gate.Disarm("mac-input-pressure");status.Text=remote?"Mac input was faster than it could be applied. Control recovers automatically on the MacBook tab; video keeps playing.":"Mac input was faster than it could be applied. Click the Mac view again to resume control; video keeps playing.";break;
        }
        TryAutomaticControl();UpdateControl();
    }
    void ReportVideo(string stats){ if(stats.StartsWith("WebView2 runtime unavailable")){status.Text=stats;viewProgress.Text=stats;viewProgress.Visibility=Visibility.Visible;Telemetry.Report("decode-failed","WebView2");} }
    long lastUiHealth;
    static double? AgeMs(long timestamp)=>timestamp>0?Math.Round(Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds,1):null;
    object UiHealth()=>new{remote,appPriority=appWindow!=null,focused=OwnerIsForeground(),active=gate.CanRoute,generation=controlGeneration,controlPermission,videoBlock=ControlVideoBlockReason(),lastPresentedAgeMs=AgeMs((appView??desktop).LastPresented),lastLeaseQueuedAgeMs=AgeMs(lastLease)};
    void LogDiagnostic(string name,string code,object? state=null,Exception? error=null)
    {if(session is Session current)current.Log(name,code,state,error);else Telemetry.Log.Record(name,code,state,error:error);}
    void OpenLogs()
    {
        try{Directory.CreateDirectory(Telemetry.DirectoryPath);Process.Start(new ProcessStartInfo("explorer.exe"){Arguments="\""+Telemetry.DirectoryPath+"\"",UseShellExecute=true});}
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception){LogDiagnostic("logs-folder-failed","open",error:ex);status.Text="Logs folder: "+Telemetry.DirectoryPath;}
    }
    void Disconnect(){CancelReconnect();remoteAgent.Unlink();desktopWorkspace.Restore();clipboard?.Dispose();clipboard=null;sharedFolder.Detach();paired=false;pairButton.Content="Connect";pairButton.IsEnabled=!connecting&&nearby.SelectedItem is DiscoveredHost;streamSection.Visibility=Visibility.Collapsed;gate.Disarm("disconnected");if(session!=null){var old=session;session=null;old.Abort("Disconnected","user-disconnect");_ = old.DisposeAsync();}desktop.Clear();appView?.Clear();windows.ItemsSource=null;status.Text="Disconnected. Control is released.";}
    void RefreshMonitors()
    {
        var all=Native.Monitors();if(all.Count==0)return;
        SelectMonitor(DisplayLayout.Select(all,preferred),all,true);
    }
    void SelectMonitor(MonitorArea selected,IReadOnlyList<MonitorArea>? available=null,bool refresh=false)
    {
        var all=available??Native.Monitors();if(all.Count==0)return;
        selected=DisplayLayout.Select(all,selected.Id);
        bool move=refresh||preferred!=selected.Id;
        if(move){gate.Disarm("monitor-change");desktopWorkspace.Restore();}
        preferred=selected.Id;
        if(!refresh)
        {
            try{BarPreferencesStore.CurrentUser().SavePreferredDisplay(selected.Id);}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException or System.Security.SecurityException){Telemetry.Log.Record("bar-preference-failed","save-display",error:error);}
        }
        synchronizingMonitors=true;
        try{monitors.ItemsSource=all;monitors.SelectedItem=selected;tabBar.SetMonitors(all,selected.Id);}
        finally{synchronizingMonitors=false;}
        if(move&&appWindow==null){tabBar.DockTo(selected);if(remote)Position(false);}
    }
    bool RefreshDesktopWorkspace()
    {
        if(!remote||appWindow!=null||session?.IsPaired!=true||closing){desktopWorkspace.Restore();return false;}
        var all=Native.Monitors();
        return all.Count>0&&desktopWorkspace.Activate(DisplayLayout.Select(all,preferred).Id,all);
    }
    void Position(bool? strip=null){var all=Native.Monitors();if(all.Count==0||!remote)return;root.Margin=new Thickness(0,tabBar.VideoTopInset,0,0);Topmost=true;Native.PositionCovering(this,DisplayLayout.Select(all,preferred));tabBar.KeepAbove();RefreshDesktopWorkspace();}
    nint WndProc(nint hwnd,int msg,nint w,nint l,ref bool handled)
    {
        if(msg==0x312&&w==901){Escape();handled=true;}
        if(msg==0x031D)clipboard?.WindowsChanged();
        if(msg is 0x007E or 0x02E0){gate.Disarm("display-change");Dispatcher.BeginInvoke(()=>{desktopWorkspace.Restore();RefreshMonitors();Position();});}
        return 0;
    }
    void ShowUpdates()
    {
        if(showingUpdates||closing||awaitingFileTransfer)return;
        showingUpdates=true;gate.Disarm("updates-open");
        try{updatesDialog=new UpdateDialog(appWindow??this,PrepareUpdateRestart,()=>{Disconnect();Quit();},automaticUpdater);updatesDialog.ShowDialog();}
        finally{updatesDialog=null;showingUpdates=false;}
    }
    async Task PrepareUpdateRestart()
    {
        gate.Disarm("shutdown");awaitingFileTransfer=true;
        try{await Task.WhenAll(filesWindow?.CancelAndWaitAsync()??Task.CompletedTask,sharedFolder.CancelAndWaitAsync());}
        finally
        {
            awaitingFileTransfer=false;
            // Quit can arrive while Closing must wait for transfer cleanup.
            // Finish that pending close rather than leaving a hidden process.
            if(quitting&&!closing)Close();
        }
    }
    // Automatic updates wait while the Mac is being viewed or controlled, a mac-lan window is in
    // use, files are transferring, a remote command is running, or a connection is being made.
    // A connection that is only sitting behind the Windows tab does not hold an update back:
    // mac-lan restarts as just the bar and reconnects to the remembered Mac by itself.
    bool UpdateSessionActive()
    {
        bool inUse=IsVisible||appWindow!=null||connectionWindow!=null||terminalWindow is {IsVisible:true}||filesWindow is {IsVisible:true}||aeProjectsWindow is {IsVisible:true}||clipLibraryWindow is {IsVisible:true};
        return remoteAgent.State.Busy||connecting||Reconnecting||gate.CanRoute||filesWindow?.IsBusy==true||sharedFolder.IsBusy||inUse&&(session?.IsReady==true||session?.IsStarting==true);
    }
    async Task CheckUpdates()
    {
        automaticUpdater.Observe();
        if(checkingUpdates||closing||quitting||awaitingFileTransfer||automaticUpdater.Scheduled)return;
        if(showingUpdates){if(updatesDialog!=null)await updatesDialog.CheckAutomatically();return;}
        var preferences=UpdatePreferences.Load();checkingUpdates=true;
        try
        {
            await UpdateProcess.CleanupOnce();
            if(!preferences.Automatic)return;
            var result=await UpdateProcess.DownloadAvailable(preferences,text=>updatesButton.ToolTip=text);
            bool ready=UpdateDownload.Ready(result);
            updatesButton.Content=ready?"Updating…":"Updates";
            updatesButton.ToolTip=ready?"Installing the verified update and reopening mac-lan…":result.GetProperty("message").GetString();
            bool installing=await automaticUpdater.Apply(result,Payloads.Install,Environment.ProcessId,()=>
            {
                var latest=UpdatePreferences.Load();
                return !closing&&!quitting&&!showingUpdates&&!awaitingFileTransfer&&latest.Automatic&&latest.Channel==preferences.Channel;
            });
            if(ready&&!installing&&automaticUpdater.Deferred)
            {
                string tag=result.GetProperty("stage").GetProperty("plan").GetProperty("tag").GetString()??"";
                updatesButton.Content="Update ready";
                updatesButton.ToolTip="Update "+tag+" ready — installs when you disconnect. Open Updates to restart now.";
            }
        }
        catch(Exception e){updatesButton.ToolTip="Update check unavailable: "+e.Message;}
        finally{checkingUpdates=false;}
    }
    string AppTitle()=>appLabel+(session?.IsReady!=true?" (disconnected)":gate.CanRoute?"":" (click to control)");
    // Size the App Priority window once per stream so it matches the Mac window's shape.
    void FitAppWindow(JsonElement m)
    {
        if(appWindow?.Content is not FrameworkElement content||content.ActualWidth<=0||!m.TryGetProperty("width",out var w)||!m.TryGetProperty("height",out var h)||!w.TryGetDouble(out double vw)||!h.TryGetDouble(out double vh)||vw<=0||vh<=0)return;
        appSized=true;
        if(appWindow.WindowState!=WindowState.Normal)return;
        var area=SystemParameters.WorkArea;double chromeW=appWindow.ActualWidth-content.ActualWidth,chromeH=appWindow.ActualHeight-content.ActualHeight;
        double width=Math.Min(vw,area.Width*0.9-chromeW),height=width*vh/vw;
        if(height>area.Height*0.9-chromeH){height=area.Height*0.9-chromeH;width=height*vw/vh;}
        appWindow.Width=width+chromeW;appWindow.Height=height+chromeH;
        appWindow.Left=area.Left+(area.Width-appWindow.Width)/2;appWindow.Top=area.Top+(area.Height-appWindow.Height)/2;
    }
    record WindowChoice(uint ID,string Label,string App);
}

internal sealed class RemoteView : WebView2
{
    bool ready,armed;
    bool? postedArmed;
    long postedArmedEpoch;
    JsonElement? config;
    EncodedFrameQueue? frames;
    Func<bool>? currentStream;
    readonly VideoBatchGate bridge=new();
    readonly DispatcherTimer frameWatchdog=new(){Interval=TimeSpan.FromMilliseconds(100)};
    readonly Action<JsonElement> pointer;
    readonly Action<string> report;
    readonly Action<string,string,object?,Exception?> diagnostic;
    long lastDiagnostic;
    public event Action? VideoInvalidated;
    public event Action? Presented;
    public event Action? KeyframeNeeded;
    public event Action<IReadOnlyList<string>>? FilesDropped;
    public long LastPresented{get;private set;}
    public string VideoStats{get;private set;}="waiting for video";
    public RemoteView(Action<JsonElement> pointer,Action<string> report,Action<string,string,object?,Exception?> diagnostic)
    {
        this.pointer=pointer;this.report=report;this.diagnostic=diagnostic;
        Loaded+=async(_,_)=>{await Initialize();if(bridge.HasPending)frameWatchdog.Start();PumpFrames();};
        Unloaded+=(_,_)=>frameWatchdog.Stop();
        frameWatchdog.Tick+=(_,_)=>
        {
            if(!bridge.Expired(Environment.TickCount64))return;
            diagnostic("viewer-ack-timeout","delayed",new{epoch=bridge.Epoch,queueFrames=frames?.Count,queueBytes=frames?.Bytes},null);
            // Do not accumulate browser work behind a missing acknowledgment.
            // A fresh epoch rejects its delayed output and resumes at a keyframe.
            frames?.Clear();ResetEpoch();PumpFrames();
        };
    }
    async Task Initialize()
    {
        if(CoreWebView2!=null)return;
        try{
            _=CoreWebView2Environment.GetAvailableBrowserVersionString();
            string cache=Path.Combine(Path.GetTempPath(),"mac-lan-WebView",Environment.ProcessId.ToString());
            var env=await CoreWebView2Environment.CreateAsync(null,cache,new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required"));
            await EnsureCoreWebView2Async(env);
            if(CoreWebView2==null)throw new InvalidOperationException("WebView2 initialization did not produce a runtime.");
            diagnostic("viewer-runtime","ready",new{version=CoreWebView2.Environment.BrowserVersionString},null);
            CoreWebView2.ProcessFailed+=(_,e)=>diagnostic("viewer-process-failed",e.ProcessFailedKind.ToString(),new{reason=e.Reason.ToString(),exitCode=e.ExitCode},null);
            CoreWebView2.NavigationCompleted+=(_,e)=>{if(!e.IsSuccess)diagnostic("viewer-navigation-failed",e.WebErrorStatus.ToString(),null,null);};
            CoreWebView2.Settings.AreDevToolsEnabled=false;CoreWebView2.Settings.AreDefaultContextMenusEnabled=false;CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled=false;CoreWebView2.Settings.IsStatusBarEnabled=false;CoreWebView2.Settings.IsZoomControlEnabled=false;
            CoreWebView2.PermissionRequested+=(_,e)=>e.State=CoreWebView2PermissionState.Deny;
            CoreWebView2.NewWindowRequested+=(_,e)=>e.Handled=true;
            CoreWebView2.DownloadStarting+=(_,e)=>e.Cancel=true;
            CoreWebView2.NavigationStarting+=(_,e)=>{if(e.Uri!="https://macdow.local/viewer.html")e.Cancel=true;};
            CoreWebView2.SetVirtualHostNameToFolderMapping("macdow.local",Payloads.Root,CoreWebView2HostResourceAccessKind.Deny);
            CoreWebView2.WebMessageReceived+=(_,e)=>
            {
                if(e.Source!="https://macdow.local/viewer.html")return;
                try
                {
                    using var doc=JsonDocument.Parse(e.WebMessageAsJson);var m=doc.RootElement;var type=m.GetProperty("type").GetString();
                    if(type=="loaded"){diagnostic("viewer-loaded","ok",null,null);ready=true;ResetEpoch();SetArmed(armed);}
                    else if(type=="presented")
                    {
                        if(MessageEpoch(m,out long epoch)&&bridge.IsCurrent(epoch)&&currentStream?.Invoke()==true){LastPresented=Stopwatch.GetTimestamp();Presented?.Invoke();}
                    }
                    else if(type=="frameAck")
                    {
                        if(MessageEpoch(m,out long epoch)&&m.TryGetProperty("batch",out var batch)&&batch.ValueKind==JsonValueKind.Number&&batch.TryGetInt64(out long number)&&bridge.Acknowledge(epoch,number))
                        {frameWatchdog.Stop();PumpFrames();}
                    }
                    else if(type=="clearAck")
                    {
                        if(MessageEpoch(m,out long epoch)&&bridge.AcknowledgeReset(epoch)){KeyframeNeeded?.Invoke();PumpFrames();}
                    }
                    else if(type=="keyframe"){if(MessageEpoch(m,out long epoch)&&bridge.IsCurrent(epoch)){string? code=m.TryGetProperty("code",out var c)&&c.ValueKind==JsonValueKind.String?c.GetString():null;diagnostic("viewer-recovery",code is "decoder-delayed" or "sequence-gap" or "decoder-error" or "frame-error"?code:"keyframe-needed",DiagnosticHostFields.Viewer(m),null);KeyframeNeeded?.Invoke();}}
                    else if(type=="stats"){VideoStats=m.GetProperty("message").GetString()??"";report(VideoStats);if(lastDiagnostic==0||Stopwatch.GetElapsedTime(lastDiagnostic).TotalSeconds>=5){lastDiagnostic=Stopwatch.GetTimestamp();diagnostic("viewer-health","ok",DiagnosticHostFields.Viewer(m),null);}}
                    else if(type=="drop")
                    {
                        var paths=new List<string>();
                        if(e.AdditionalObjects!=null)foreach(var item in e.AdditionalObjects)if(item is CoreWebView2File file&&file.Path.Length>0)paths.Add(file.Path);
                        if(paths.Count>0)FilesDropped?.Invoke(paths);
                    }
                    else if(MessageEpoch(m,out long epoch)&&bridge.IsCurrent(epoch)&&currentStream?.Invoke()==true)pointer(m);
                }
                catch(JsonException){}
            };
            CoreWebView2.Navigate("https://macdow.local/viewer.html");
        }catch(Exception ex){diagnostic("viewer-initialization-failed","WebView2",null,ex);VideoStats="WebView2 runtime unavailable: "+ex.Message;report(VideoStats);}
    }
    static bool MessageEpoch(JsonElement m,out long epoch){epoch=0;return m.TryGetProperty("epoch",out var value)&&value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out epoch);}
    public void Configure(JsonElement m){config=m;PostConfiguration();}
    // Bytes 5-8: how old the packet's first sample was when the Mac sent it, in microseconds (0 from older Macs).
    public void PlayAudio(byte[] packet){if(ready)CoreWebView2.PostWebMessageAsJson("{\"type\":\"audio\",\"age\":"+System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(5,4)).ToString(System.Globalization.CultureInfo.InvariantCulture)+",\"pcm\":\""+Convert.ToBase64String(packet,9,packet.Length-9)+"\"}");}
    public void ShowMacCursor(JsonElement m){if(ready)CoreWebView2.PostWebMessageAsJson(m.GetRawText());}
    void PostConfiguration()
    {
        if(!ready||config==null)return;
        var metadata=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(config.Value.GetRawText())!;
        metadata["epoch"]=JsonSerializer.SerializeToElement(bridge.Epoch);
        CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(metadata));
    }
    public void Frames(EncodedFrameQueue incoming,Func<bool> isCurrent)
    {
        if(!isCurrent())return;
        if(!ReferenceEquals(frames,incoming))
        {
            frames?.Clear();frames=incoming;currentStream=isCurrent;ResetEpoch();
        }
        PumpFrames();
    }
    void PumpFrames()
    {
        if(!ready||!bridge.Ready||bridge.HasPending||frames==null||currentStream?.Invoke()!=true)return;
        var batch=frames.Drain(Environment.TickCount64);
        // Frames this PC had to discard leave the picture frozen until a keyframe; ask for one now
        // instead of waiting up to two seconds for the Mac's next periodic one.
        if(frames.TakeKeyframeRequest())KeyframeNeeded?.Invoke();
        if(batch.Count==0)return;
        long number=bridge.Begin(Environment.TickCount64)!.Value;
        CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new{type="frames",epoch=bridge.Epoch,batch=number,frames=batch.Select(Convert.ToBase64String)}));
        frameWatchdog.Start();
    }
    void ResetEpoch()
    {
        bridge.Reset();LastPresented=0;armed=false;frameWatchdog.Stop();VideoInvalidated?.Invoke();
        if(ready){CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new{type="clear",epoch=bridge.Epoch}));PostConfiguration();}
    }
    // Late callbacks (a session ending during shutdown) must not reach a disposed WebView.
    protected override void Dispose(bool disposing){ready=false;frameWatchdog.Stop();base.Dispose(disposing);}
    public void SetArmed(bool value)
    {
        armed=value&&bridge.Ready&&LastPresented>0&&currentStream?.Invoke()==true;
        if(!ready||postedArmed==armed&&postedArmedEpoch==bridge.Epoch)return;
        postedArmed=armed;postedArmedEpoch=bridge.Epoch;
        CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new{type="armed",epoch=bridge.Epoch,active=armed}));
    }
    public void Clear(){frames?.Clear();frames=null;currentStream=null;ResetEpoch();}
}
