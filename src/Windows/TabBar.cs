using System.Runtime.InteropServices;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MacDow.Core;

namespace MacDow.Windows;

// A dedicated AppBar owns the reservation. Setup and video windows never resize it.
internal sealed class TabBar : Window,IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct Rect {public int Left,Top,Right,Bottom;}
    [StructLayout(LayoutKind.Sequential)] struct BarData {public uint Size;public nint Window;public uint Callback,Edge;public Rect Bounds;public nint Param;}
    [DllImport("shell32.dll")] static extern nuint SHAppBarMessage(uint message,ref BarData data);
    [DllImport("user32.dll",SetLastError=true)] static extern bool SetWindowPos(nint hwnd,nint after,int x,int y,int width,int height,uint flags);
    [StructLayout(LayoutKind.Sequential)] struct Point {public int X,Y;}
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    const int CallbackMessage=0x8000+724;
    const double SegmentWidth=84;
    // Honors the Windows "Animation effects" setting.
    static bool Animations=>SystemParameters.ClientAreaAnimation;
    readonly Button local,mac,insecure;
    readonly Border segmentBox,transferTrack,transferFill;
    readonly SolidColorBrush localInk=new(Glass.Ink.Color),macInk=new(Glass.Muted.Color),dotBrush=new(Glass.Muted.Color),hintBrush=new(HintRest);
    readonly TranslateTransform slide=new(),thumbShift=new(),menuShift=new();
    readonly Border hint;
    static readonly Color HintRest=Color.FromArgb(240,28,29,33);
    bool? windowsMode;
    int motion;
    bool insecureAutoApprove;
    public bool InsecureAutoApprove=>insecureAutoApprove;
    readonly BarPreferencesStore preferences;
    readonly TabBarAutoHide autoHide;
    readonly DispatcherTimer hideTimer=new(){Interval=TimeSpan.FromMilliseconds(50)};
    readonly ContextMenu barMenu=new();
    readonly MenuItem autoHideToggle,matchToggle;
    public bool MatchDisplay{get;private set;}
    public event Action? MatchDisplayChanged;
    readonly FrameworkElement barContent;
    readonly DisplaySelector displaySelector=new();
    Rect barBounds,screenBounds;
    int fullHeight;
    uint currentDpi=96;
    bool keyboardNavigation;
    public bool AutoHide=>autoHide.Enabled;
    public double VideoTopInset=>AutoHide?2*96.0/currentDpi:TabBarLayout.Dip;
    public event Action? AutoHideChanged;
    public event Action? HiddenWhileActive;
    readonly System.Windows.Shapes.Ellipse connectionDot=new(){Width=7,Height=7,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,7,0)};
    readonly TextBlock displayLabel=new(){Text="Display",Foreground=Glass.Muted,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(14,0,6,0)};
    static readonly SolidColorBrush ConnectedDot=Dot(0xFF34C759),ControllingDot=Dot(0xFF0A84FF),Danger=Dot(0xFFFF453A),DangerFill=Dot(0x33FF453A);
    static SolidColorBrush Dot(uint argb){var b=new SolidColorBrush(Color.FromArgb((byte)(argb>>24),(byte)(argb>>16),(byte)(argb>>8),(byte)argb));b.Freeze();return b;}
    readonly TextBlock connection=new(){Foreground=Glass.Muted,VerticalAlignment=VerticalAlignment.Center,FontSize=12,Text="Mac disconnected",TextWrapping=TextWrapping.NoWrap,TextTrimming=TextTrimming.CharacterEllipsis};
    bool registered,positioning,queued,disposed,draggingFiles;
    string? monitor;
    HwndSource? source;
    public TabBar(Action windows,Action macbook,Action setup,Action updates,Action quit,Action<MonitorArea> selectMonitor,Button updateButton,Action? controlMac=null,Action? release=null,Action? disconnect=null,Func<bool>? canControl=null,Action? files=null,Action? terminal=null,BarPreferencesStore? barPreferences=null,Action<IReadOnlyList<string>>? filesDropped=null,Action? createAfterEffectsShortcut=null,Action? bundleAfterEffectsProject=null,Action? clipLibrary=null)
    {
        preferences=barPreferences??BarPreferencesStore.CurrentUser();
        autoHide=new(preferences.LoadAutoHide());MatchDisplay=preferences.LoadMatchDisplay();insecureAutoApprove=preferences.LoadInsecureAutoApprove();
        Title="mac-lan Tabs";WindowStyle=WindowStyle.None;ResizeMode=ResizeMode.NoResize;ShowInTaskbar=false;Topmost=true;Height=TabBarLayout.Dip;AllowDrop=true;
        // Keep the softened edge inside the AppBar reservation. A native glass frame
        // casts its shadow outside the window, across the Mac's own menu bar.
        AllowsTransparency=true;FontSize=12;Background=Brushes.Transparent;
        FontFamily=new FontFamily("Segoe UI");Foreground=Glass.Ink;
        var fade=new LinearGradientBrush{StartPoint=new System.Windows.Point(0,0),EndPoint=new System.Windows.Point(0,1)};
        fade.GradientStops.Add(new(HintRest,0));
        fade.GradientStops.Add(new(HintRest,0.72));
        fade.GradientStops.Add(new(Color.FromArgb(48,HintRest.R,HintRest.G,HintRest.B),1));
        fade.Freeze();
        var ghost=(Style)FindResource("BarButton");
        var grid=new DockPanel{LastChildFill=true,Margin=new Thickness(10,2,8,4)};
        var right=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center};DockPanel.SetDock(right,Dock.Right);
        Button ActionButton(string label,Action action){var b=new Button{Content=label,Style=ghost,Margin=new Thickness(2,0,0,0)};b.Click+=(_,_)=>action();return b;}
        // Everyday tools stay on the bar; settings and Quit live in one More menu.
        if(files!=null){var filesButton=ActionButton("Files",files);filesButton.ToolTip="Send files to your Mac";right.Children.Add(filesButton);}
        if(terminal!=null){var terminalButton=ActionButton("Terminal",terminal);terminalButton.ToolTip="Run commands on your Mac";right.Children.Add(terminalButton);}
        updateButton.Style=ghost;updateButton.Margin=new Thickness(2,0,0,0);
        right.Children.Add(updateButton);
        // Deliberately loud and reversible: while it is on, every request that would ask the
        // person here for approval is answered automatically.
        insecure=new Button{Content="INSECURE",Style=ghost,MinWidth=108,Margin=new Thickness(6,0,0,0),FontSize=11,FontWeight=FontWeights.SemiBold};
        insecure.Click+=(_,_)=>SetInsecureAutoApprove(!insecureAutoApprove);
        System.Windows.Automation.AutomationProperties.SetName(insecure,"INSECURE automatic approvals");
        right.Children.Add(insecure);UpdateInsecure();
        // The update button appears only when it has news ("Update ready", "Updating…").
        void ShowUpdateNews()=>updateButton.Visibility=updateButton.Content as string is null or "Updates"?Visibility.Collapsed:Visibility.Visible;
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(ContentControl.ContentProperty,typeof(Button)).AddValueChanged(updateButton,(_,_)=>ShowUpdateNews());ShowUpdateNews();
        MenuItem MenuAction(string header,Action action){var item=new MenuItem{Header=header};item.Click+=(_,_)=>action();return item;}
        barMenu.Items.Add(MenuAction("Connection…",setup));
        barMenu.Items.Add(MenuAction("Updates…",updates));
        barMenu.Items.Add(new Separator());
        autoHideToggle=new MenuItem{IsCheckable=true,IsChecked=AutoHide};UpdateAutoHideLabel();
        autoHideToggle.Click+=(_,_)=>SetAutoHide(autoHideToggle.IsChecked);
        matchToggle=new MenuItem{IsCheckable=true,IsChecked=MatchDisplay,ToolTip="While you view it, your Mac's desktop takes the shape of this display, so the picture fills the screen with no bars and no stretching. The Mac's own screen shows the same desktop and returns to normal when you stop."};UpdateMatchLabel();
        matchToggle.Click+=(_,_)=>SetMatchDisplay(matchToggle.IsChecked);
        barMenu.Items.Add(matchToggle);barMenu.Items.Add(autoHideToggle);
        if(bundleAfterEffectsProject!=null||createAfterEffectsShortcut!=null||clipLibrary!=null)
        {
            barMenu.Items.Add(new Separator());
            if(bundleAfterEffectsProject!=null)
            {
                var bundleItem=MenuAction("After Effects projects (package)…",bundleAfterEffectsProject);
                bundleItem.ToolTip="Scan your MacBook for .aep projects, open them in After Effects, or package their clips + project files together for Google Drive.";
                barMenu.Items.Add(bundleItem);
            }
            if(clipLibrary!=null)
            {
                var clipItem=MenuAction("Clip library…",clipLibrary);
                clipItem.ToolTip="Browse the clips in your MacBook's AE Projects with thumbnails and copy them into Edit CLips by game.";
                barMenu.Items.Add(clipItem);
            }
            if(createAfterEffectsShortcut!=null)
            {
                var shortcutItem=MenuAction("Create After Effects shortcut…",createAfterEffectsShortcut);
                shortcutItem.ToolTip="Put an After Effects (MacBook) shortcut on your Desktop and Start Menu so double-clicking it opens After Effects right in mac-lan.";
                barMenu.Items.Add(shortcutItem);
            }
        }
        barMenu.Items.Add(new Separator());
        barMenu.Items.Add(MenuAction("Quit mac-lan",quit));ContextMenu=barMenu;
        // The menu drops a few pixels into place as it fades in.
        barMenu.RenderTransform=menuShift;
        barMenu.Opened+=(_,_)=>
        {
            if(!Animations)return;
            barMenu.BeginAnimation(OpacityProperty,new DoubleAnimation(0,1,TimeSpan.FromMilliseconds(140)));
            menuShift.BeginAnimation(TranslateTransform.YProperty,new DoubleAnimation(-6,0,TimeSpan.FromMilliseconds(200)){EasingFunction=new CubicEase{EasingMode=EasingMode.EaseOut}});
        };
        Button? more=null;more=ActionButton("More",()=>{barMenu.PlacementTarget=more;barMenu.Placement=PlacementMode.Bottom;barMenu.IsOpen=true;});more.ToolTip="Connection, updates, display fit, auto-hide and Quit";
        System.Windows.Automation.AutomationProperties.SetName(more,"More");
        right.Children.Add(more);grid.Children.Add(right);
        var left=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};DockPanel.SetDock(left,Dock.Left);
        left.Children.Add(new TextBlock{Text="mac-lan",FontWeight=FontWeights.SemiBold,FontSize=12,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(2,0,14,0)});
        // Segmented control: one pill slides behind the visible desktop.
        Button Segment(string label,Brush ink,Action action){var b=new Button{Content=label,Style=ghost,Width=SegmentWidth,MinHeight=22,Height=22,Padding=new Thickness(8,0,8,0),Foreground=ink};b.Click+=(_,_)=>action();return b;}
        local=Segment("Windows",localInk,windows);mac=Segment("MacBook",macInk,macbook);
        mac.ToolTip="Switch to your MacBook, or drop clips / .aep files here to send straight into After Effects";
        var thumb=new Border{Width=SegmentWidth,Background=Glass.Selected,BorderBrush=Glass.Line,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(6),HorizontalAlignment=HorizontalAlignment.Left,RenderTransform=thumbShift,IsHitTestVisible=false};
        var segments=new Grid();segments.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});segments.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        Grid.SetColumnSpan(thumb,2);Grid.SetColumn(mac,1);segments.Children.Add(thumb);segments.Children.Add(local);segments.Children.Add(mac);
        segmentBox=new Border{Background=Glass.Fill,BorderBrush=Glass.Line,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8),Padding=new Thickness(1),VerticalAlignment=VerticalAlignment.Center,Child=segments};
        left.Children.Add(segmentBox);
        left.Children.Add(displayLabel);
        displaySelector.MonitorSelected+=selectMonitor;left.Children.Add(displaySelector);
        grid.Children.Add(left);
        connectionDot.Fill=dotBrush;
        var status=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(16,0,12,0),VerticalAlignment=VerticalAlignment.Center};status.Children.Add(connectionDot);status.Children.Add(connection);
        grid.Children.Add(status);
        // The bar slides down into view and back up when it auto-hides; the thin line left at
        // the screen edge turns blue while the pointer rests there and the bar is about to open.
        transferFill=new Border{Height=2,Width=0,HorizontalAlignment=HorizontalAlignment.Left,Background=Glass.Accent,CornerRadius=new CornerRadius(1)};
        transferTrack=new Border{Height=2,VerticalAlignment=VerticalAlignment.Bottom,Background=Brushes.Transparent,Child=transferFill,Visibility=Visibility.Collapsed,IsHitTestVisible=false};
        var surfaceLayers=new Grid();surfaceLayers.Children.Add(grid);surfaceLayers.Children.Add(transferTrack);
        var surface=new Border{Name="Surface",Background=fade,Child=surfaceLayers,RenderTransform=slide};
        hint=new Border{Height=2,VerticalAlignment=VerticalAlignment.Top,Background=hintBrush,Opacity=0};
        var layers=new Grid();layers.Children.Add(hint);layers.Children.Add(surface);
        barContent=surface;Content=layers;SetMode(true);
        // Dropping clips, folders or .aep projects onto the bar / MacBook tab sends them straight into After Effects.
        void SetDropHighlight(bool active)
        {
            if(draggingFiles==active)return;
            draggingFiles=active;
            segmentBox.BorderBrush=active?Glass.Accent:Glass.Line;
            if(active){connection.Text="Drop to send to After Effects";connection.ToolTip=connection.Text;}
        }
        PreviewDragEnter+=(_,e)=>
        {
            if(!e.Data.GetDataPresent(DataFormats.FileDrop)){e.Effects=DragDropEffects.None;e.Handled=true;return;}
            if(registered&&AutoHide&&!autoHide.Revealed&&autoHide.Update(false,false,true,Environment.TickCount64))ApplyBarBounds();
            SetDropHighlight(true);e.Effects=DragDropEffects.Copy;e.Handled=true;
        };
        PreviewDragOver+=(_,e)=>
        {
            if(!e.Data.GetDataPresent(DataFormats.FileDrop)){e.Effects=DragDropEffects.None;e.Handled=true;return;}
            SetDropHighlight(true);e.Effects=DragDropEffects.Copy;e.Handled=true;
        };
        PreviewDragLeave+=(_,_)=>SetDropHighlight(false);
        PreviewDrop+=(_,e)=>
        {
            SetDropHighlight(false);
            if(e.Data.GetData(DataFormats.FileDrop) is string[] dropped&&dropped.Length>0)filesDropped?.Invoke(dropped);
            e.Handled=true;
        };
        hideTimer.Tick+=(_,_)=>PollAutoHide();
        PreviewKeyDown+=(_,_)=>keyboardNavigation=true;
        // A click on the tucked strip itself opens the bar right away.
        PreviewMouseDown+=(_,_)=>{keyboardNavigation=false;if(registered&&AutoHide&&!autoHide.Revealed&&autoHide.Update(false,false,true,Environment.TickCount64))ApplyBarBounds();};
        // When the shell declines to dock the strip, its empty background acts as a drag handle.
        MouseLeftButtonDown+=(_,_)=>{if(!registered)DragMove();};
        Deactivated+=(_,_)=>keyboardNavigation=false;
        SourceInitialized+=(_,_)=>{source=HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);source.AddHook(Hook);};
        Closing+=(_,_)=>{hideTimer.Stop();Undock();source?.RemoveHook(Hook);};
    }
    public void SetMode(bool windows)
    {
        int ms=windowsMode!=windows&&windowsMode!=null&&Animations&&IsVisible?240:0;
        windowsMode=windows;
        Glide(thumbShift,TranslateTransform.XProperty,windows?0:SegmentWidth,ms);
        Tint(localInk,windows?Glass.Ink.Color:Glass.Muted.Color,ms);
        Tint(macInk,windows?Glass.Muted.Color:Glass.Ink.Color,ms);
        local.FontWeight=windows?FontWeights.SemiBold:FontWeights.Normal;
        mac.FontWeight=windows?FontWeights.Normal:FontWeights.SemiBold;
    }
    // Eases a value to its target; with no duration it lands there at once.
    static void Glide(IAnimatable target,DependencyProperty property,double to,int ms,bool accelerate=false,Action? done=null)
    {
        if(ms<=0){target.BeginAnimation(property,null);((DependencyObject)target).SetValue(property,to);done?.Invoke();return;}
        var animation=new DoubleAnimation(to,TimeSpan.FromMilliseconds(ms)){EasingFunction=new CubicEase{EasingMode=accelerate?EasingMode.EaseIn:EasingMode.EaseOut}};
        if(done!=null)animation.Completed+=(_,_)=>done();
        target.BeginAnimation(property,animation);
    }
    static void Tint(SolidColorBrush brush,Color to,int ms)
    {
        if(ms<=0){brush.BeginAnimation(SolidColorBrush.ColorProperty,null);brush.Color=to;return;}
        brush.BeginAnimation(SolidColorBrush.ColorProperty,new ColorAnimation(to,TimeSpan.FromMilliseconds(ms)){EasingFunction=new CubicEase{EasingMode=EasingMode.EaseOut}});
    }
    // With one display there is nothing to choose, so the selector stays off the bar.
    public void SetMonitors(IReadOnlyList<MonitorArea> all,string? selected){displaySelector.Update(all,selected);displayLabel.Visibility=displaySelector.Visibility=all.Count>1?Visibility.Visible:Visibility.Collapsed;}
    public void SetConnection(bool connected,bool controlling,string? detail=null,double? transferProgress=null)
    {
        if(!draggingFiles)
        {
            string text=!string.IsNullOrWhiteSpace(detail)?detail:controlling?"Controlling Mac":connected?"Mac connected":"Mac disconnected";
            bool animate=Animations&&IsVisible;
            if(connection.Text!=text)
            {
                connection.Text=text;connection.ToolTip=text;
                if(animate)connection.BeginAnimation(OpacityProperty,new DoubleAnimation(0.3,1,TimeSpan.FromMilliseconds(260)){EasingFunction=new CubicEase{EasingMode=EasingMode.EaseOut}});
            }
            var dot=(controlling?ControllingDot:connected?ConnectedDot:Glass.Muted).Color;
            if(dot!=dotTarget){dotTarget=dot;Tint(dotBrush,dot,animate?300:0);}
        }
        if(transferProgress is double progress&&ActualWidth>0)
        {
            transferTrack.Visibility=Visibility.Visible;
            transferFill.Width=Math.Clamp(progress,0,1)*ActualWidth;
        }
        else transferTrack.Visibility=Visibility.Collapsed;
    }
    Color dotTarget=Glass.Muted.Color;
    BarData Data()=>new(){Size=(uint)Marshal.SizeOf<BarData>(),Window=new WindowInteropHelper(this).Handle,Callback=CallbackMessage,Edge=1};
    void UpdateMatchLabel()=>matchToggle.Header=MatchDisplay?"✓ Fit Mac to this display (no bars)":"Fit Mac to this display (no bars)";
    void SetMatchDisplay(bool enabled)
    {
        MatchDisplay=enabled;UpdateMatchLabel();
        try{preferences.SaveMatchDisplay(enabled);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or System.Security.SecurityException){Telemetry.Log.Record("bar-preference-failed","save",error:error);}
        MatchDisplayChanged?.Invoke();
    }
    void UpdateInsecure()
    {
        insecure.Content=insecureAutoApprove?"INSECURE ON":"INSECURE";
        insecure.Background=insecureAutoApprove?DangerFill:Brushes.Transparent;
        insecure.BorderBrush=insecureAutoApprove?Danger:Brushes.Transparent;
        insecure.Foreground=insecureAutoApprove?Danger:Glass.Muted;
        insecure.ToolTip=insecureAutoApprove
            ?"On. Every request that would ask for approval here, including commands, file replacements and deployments, is allowed without a prompt. Click to ask again."
            :"Automatically allow every request that needs approval, including commands, file replacements and deployments. This removes mac-lan's approval prompt and stays on until you turn it off.";
        System.Windows.Automation.AutomationProperties.SetHelpText(insecure,insecure.ToolTip as string??"");
    }
    internal void SetInsecureAutoApprove(bool enabled)
    {
        if(insecureAutoApprove==enabled)return;
        insecureAutoApprove=enabled;UpdateInsecure();
        try{preferences.SaveInsecureAutoApprove(enabled);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            insecure.ToolTip="INSECURE applies until mac-lan closes; the setting could not be saved.";
            Telemetry.Log.Record("bar-preference-failed","save",error:error);
        }
        Telemetry.Report("insecure-auto-approve",enabled?"on":"off");
    }
    void UpdateAutoHideLabel()=>autoHideToggle.Header=AutoHide?"✓ Auto-hide top bar":"Auto-hide top bar";
    void SetAutoHide(bool enabled)
    {
        autoHide.Configure(enabled);UpdateAutoHideLabel();
        try{preferences.SaveAutoHide(enabled);autoHideToggle.ToolTip=null;}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {autoHideToggle.ToolTip="This setting applies for this session; it could not be saved.";Telemetry.Log.Record("bar-preference-failed","save",error:error);}
        Reposition();if(AutoHide&&registered)hideTimer.Start();else hideTimer.Stop();
        AutoHideChanged?.Invoke();
    }
    void PollAutoHide()
    {
        if(!registered||!AutoHide||!IsVisible||!GetCursorPos(out var point))return;
        bool atEdge=point.X>=screenBounds.Left&&point.X<screenBounds.Right&&point.Y>=screenBounds.Top&&point.Y<screenBounds.Top+2;
        bool inside=autoHide.Revealed&&point.X>=barBounds.Left&&point.X<barBounds.Right&&point.Y>=barBounds.Top&&point.Y<barBounds.Top+fullHeight;
        bool interacting=draggingFiles||barMenu.IsOpen||displaySelector.IsDropDownOpen||IsMouseCaptureWithin||keyboardNavigation&&IsKeyboardFocusWithin;
        // A held button means a drag or selection is sliding along the edge, not a reach for the bar.
        bool pressing=GetAsyncKeyState(0x01)<0||GetAsyncKeyState(0x02)<0||GetAsyncKeyState(0x04)<0;
        bool wasArming=autoHide.Arming;
        if(autoHide.Update(atEdge,inside,interacting,Environment.TickCount64,pressing))ApplyBarBounds();
        else if(autoHide.Arming!=wasArming)Tint(hintBrush,autoHide.Arming?Glass.Accent.Color:HintRest,Animations?(autoHide.Arming?TabBarAutoHide.RevealDelay:150):0);
    }
    void ApplyBarBounds(bool animate=true)
    {
        bool tucked=AutoHide&&!autoHide.Revealed;
        int generation=++motion,ms=animate&&Animations&&IsVisible?1:0;
        var hwnd=new WindowInteropHelper(this).Handle;
        void Resize(int height)=>SetWindowPos(hwnd,Topmost?-1:-2,barBounds.Left,barBounds.Top,barBounds.Right-barBounds.Left,height,0x0010|0x0040);
        Tint(hintBrush,HintRest,0);
        if(!tucked)
        {
            Resize(fullHeight);barContent.Visibility=Visibility.Visible;
            Glide(slide,TranslateTransform.YProperty,0,ms*220);
            Glide(barContent,OpacityProperty,1,ms*160);
            Glide(hint,OpacityProperty,0,ms*120);
            return;
        }
        bool restoreFocus=IsActive;
        if(restoreFocus)System.Windows.Input.Keyboard.ClearFocus();
        // The window keeps its full height until the slide finishes, then shrinks to the strip.
        Glide(slide,TranslateTransform.YProperty,-TabBarLayout.Dip,ms*170,accelerate:true);
        Glide(barContent,OpacityProperty,0,ms*170,accelerate:true,done:()=>{if(generation!=motion)return;barContent.Visibility=Visibility.Collapsed;Resize(2);});
        Glide(hint,OpacityProperty,1,ms*170);
        if(restoreFocus)HiddenWhileActive?.Invoke();
    }
    public void DockTo(MonitorArea selected)
    {
        if(disposed)return;
        monitor=selected.Id;
        if(!IsVisible)Show();
        if(!registered){var data=Data();registered=SHAppBarMessage(0,ref data)!=0;if(!registered){Topmost=false;Width=640;Height=80;autoHide.Configure(false);autoHideToggle.IsChecked=false;UpdateAutoHideLabel();autoHideToggle.IsEnabled=false;Telemetry.Report("bar-failed","registration");return;}Telemetry.Report("bar-docked","ok");}
        Reposition();
        if(AutoHide)hideTimer.Start();
    }
    void Reposition()
    {
        if(!registered||positioning||monitor==null)return;
        positioning=true;
        try
        {
            var screen=Native.ScreenBounds(monitor);if(screen==null)return;
            var current=Native.Monitors().FirstOrDefault(m=>m.Id==monitor);if(current==null)return;
            currentDpi=current.Dpi;fullHeight=TabBarLayout.HeightPixels(current.Dpi);
            screenBounds=new(){Left=screen.Value.Left,Top=screen.Value.Top,Right=screen.Value.Left+screen.Value.Width,Bottom=screen.Value.Top+screen.Value.Height};
            int height=AutoHide?2:fullHeight;
            var data=Data();data.Bounds=new Rect{Left=screen.Value.Left,Top=screen.Value.Top,Right=screen.Value.Left+screen.Value.Width,Bottom=screen.Value.Top+height};
            SHAppBarMessage(2,ref data);data.Bounds.Bottom=data.Bounds.Top+height;SHAppBarMessage(3,ref data);
            barBounds=data.Bounds;ApplyBarBounds(false);
        }
        finally{positioning=false;}
    }
    nint Hook(nint hwnd,int message,nint w,nint l,ref bool handled)
    {
        if(message==CallbackMessage&&w==1&&!queued&&!positioning){queued=true;Dispatcher.BeginInvoke(()=>{queued=false;Reposition();},DispatcherPriority.Background);}
        // A full-screen window normally sends the bar below it; mac-lan's own Mac view must not.
        if(message==CallbackMessage&&w==2)Topmost=l==0||Native.ForegroundIsOwnProcess();
        if(message==0x0006&&registered){var d=Data();d.Param=w==0?0:1;SHAppBarMessage(6,ref d);}
        return 0;
    }
    void Undock(){if(!registered)return;var data=Data();SHAppBarMessage(1,ref data);registered=false;Telemetry.Report("bar-restored","ok");}
    public void Suspend(){hideTimer.Stop();barMenu.IsOpen=false;displaySelector.IsDropDownOpen=false;Undock();Hide();}
    public void KeepAbove(){if(IsVisible){Topmost=true;Native.KeepAbove(this);}}
    public void Dispose(){if(disposed)return;disposed=true;Close();}
}
