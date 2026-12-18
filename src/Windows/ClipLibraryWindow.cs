using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Shell;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MacDow.Windows;

// The clip library: every video in the Mac's Desktop/AE Projects/<Project>/Footage
// folders, grouped by project with a real frame from each clip, and copying selected
// clips into a game folder in Desktop/Edit CLips. Clips already in the chosen game's
// folder are hidden unless Show copied is on.
internal sealed class ClipLibraryWindow : Window
{
    const string Page="https://maclan-clips.local/clip-library.html";
    const string ThumbHost="maclan-thumbs.local";
    readonly SharedFolder shared;
    readonly Action switchToMac;
    readonly WebView2 view=new(){DefaultBackgroundColor=System.Drawing.Color.FromArgb(255,30,30,30)};
    readonly Dictionary<string,string> thumbPaths=new(StringComparer.Ordinal);
    readonly Dictionary<string,(byte[] Data,string Type)> thumbCache=new(StringComparer.Ordinal);
    ClipLibraryScan? scan;
    string? game;
    int version;
    bool ready,scanning,busy,wasConnected,closed;
    string? bannerText,bannerKind;
    SharedFolderClient? thumbClient;
    TransferTarget? thumbTarget;

    public ClipLibraryWindow(SharedFolder shared,Action switchToMac)
    {
        this.shared=shared;this.switchToMac=switchToMac;game=shared.LastGame;
        Title="mac-lan · Clip Library";Width=1040;Height=720;MinWidth=720;MinHeight=480;WindowStartupLocation=WindowStartupLocation.CenterScreen;
        FontFamily=new System.Windows.Media.FontFamily("Segoe UI");Foreground=Glass.Ink;
        Background=new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30,30,30));
        WindowChrome.SetWindowChrome(this,new WindowChrome{CaptionHeight=0,ResizeBorderThickness=new Thickness(0),GlassFrameThickness=new Thickness(0,0,0,1),UseAeroCaptionButtons=false,CornerRadius=new CornerRadius(0)});
        Content=view;
        SourceInitialized+=(_,_)=>
        {
            var hwnd=new WindowInteropHelper(this).Handle;int dark=1,round=2;
            try{DwmSetWindowAttribute(hwnd,20,ref dark,sizeof(int));DwmSetWindowAttribute(hwnd,33,ref round,sizeof(int));}catch(DllNotFoundException){}
        };
        Loaded+=async(_,_)=>await StartAsync();
        Activated+=(_,_)=>PushWindow();Deactivated+=(_,_)=>PushWindow();
        StateChanged+=(_,_)=>{FitMaximized();PushWindow();};
        shared.Changed+=OnSharedChanged;
        Closed+=(_,_)=>{closed=true;ready=false;shared.Changed-=OnSharedChanged;thumbClient?.Dispose();view.Dispose();};
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint hwnd,int attribute,ref int value,int size);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern bool PostMessage(nint hwnd,int message,nint wParam,nint lParam);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    const int WM_SYSCOMMAND=0x0112,SC_SIZE=0xF000,SC_MOVE_CAPTION=0xF012;
    static readonly Dictionary<string,int> Edges=new(){["left"]=1,["right"]=2,["top"]=3,["bottom"]=6};

    void FitMaximized()
    {
        if(WindowState!=WindowState.Maximized){view.Margin=new Thickness(0);return;}
        double scale=System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;
        view.Margin=new Thickness((GetSystemMetrics(32)+GetSystemMetrics(92))/scale);
    }
    void SystemCommand(int command)
    {
        var hwnd=new WindowInteropHelper(this).Handle;if(hwnd==0)return;
        ReleaseCapture();PostMessage(hwnd,WM_SYSCOMMAND,command,0);
    }

    void OnSharedChanged()=>Dispatcher.BeginInvoke(()=>
    {
        if(closed)return;
        bool now=shared.Connected;
        PushState();
        if(now&&!wasConnected&&ready&&!scanning)_=ScanAsync();
        wasConnected=now;
    });

    void Post(object payload)
    {
        if(closed||!ready)return;
        try{view.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload));}
        catch(Exception e)when(e is InvalidOperationException or COMException or ObjectDisposedException){}
    }
    void PushWindow()=>Post(new{type="window",active=IsActive,maximized=WindowState==WindowState.Maximized});
    void PushState()=>Post(new
    {
        type="state",connected=shared.Connected,macName=shared.MacName,scanning,busy,game=game??"",
        games=(scan?.Games??shared.KnownGames).Select(g=>g.Name).ToArray(),
        vlc=scan?.Vlc??true,
        banner=bannerText==null?null:new{text=bannerText,kind=bannerKind??"info"}
    });

    static string ThumbId(string path)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..20].ToLowerInvariant();

    // The clip list goes to the page only when it changes, so thumbnails are not reloaded.
    void PushLibrary()
    {
        if(scan==null)return;
        thumbPaths.Clear();
        var projects=scan.Projects.Select(p=>new
        {
            name=p.Name,
            clips=p.Clips.Select(c=>{string id=ThumbId(c.Path);thumbPaths[id]=c.Path;return new{id,path=c.Path,rel=c.Rel,name=c.Name,ext=c.Ext,bytes=c.Bytes,modified=c.Modified.ToUnixTimeMilliseconds(),copied=c.Copied};}).ToArray()
        }).ToArray();
        Post(new{type="library",version=++version,game=scan.Game,projectsRoot=scan.ProjectsRoot,gamesRoot=scan.GamesRoot,projects});
    }

    void SetBanner(string? text,string kind="info"){bannerText=text;bannerKind=kind;PushState();}

    async Task StartAsync()
    {
        try
        {
            string cache=Path.Combine(Path.GetTempPath(),"mac-lan-WebView-clips",Environment.ProcessId.ToString());
            var environment=await CoreWebView2Environment.CreateAsync(null,cache);
            await view.EnsureCoreWebView2Async(environment);
            var core=view.CoreWebView2;
            core.Settings.AreDevToolsEnabled=false;core.Settings.AreDefaultContextMenusEnabled=false;core.Settings.IsStatusBarEnabled=false;
            core.Settings.IsZoomControlEnabled=false;core.Settings.AreBrowserAcceleratorKeysEnabled=false;core.Settings.IsPasswordAutosaveEnabled=false;core.Settings.IsGeneralAutofillEnabled=false;
            core.PermissionRequested+=(_,e)=>e.State=CoreWebView2PermissionState.Deny;
            core.NewWindowRequested+=(_,e)=>e.Handled=true;
            core.DownloadStarting+=(_,e)=>e.Cancel=true;
            core.NavigationStarting+=(_,e)=>{if(e.Uri!=Page)e.Cancel=true;};
            core.SetVirtualHostNameToFolderMapping("maclan-clips.local",Payloads.Root,CoreWebView2HostResourceAccessKind.Deny);
            core.AddWebResourceRequestedFilter($"https://{ThumbHost}/*",CoreWebView2WebResourceContext.Image);
            core.WebResourceRequested+=ServeThumbnail;
            core.WebMessageReceived+=Received;
            core.Navigate(Page);
        }
        catch(Exception e)when(e is not OutOfMemoryException)
        {
            Telemetry.Log.Record("clip-library-window","webview-failed",error:e);
            WindowChrome.SetWindowChrome(this,null);Glass.Apply(this);
            Content=new TextBlock{Text="The clip library needs the Microsoft Edge WebView2 Runtime.",Margin=new Thickness(24),TextWrapping=TextWrapping.Wrap};
        }
    }

    // Thumbnails are fetched from the Mac here, with the pairing's credentials, so
    // the page itself never holds them and can only ask for clips the Mac listed.
    async void ServeThumbnail(object? sender,CoreWebView2WebResourceRequestedEventArgs e)
    {
        if(!Uri.TryCreate(e.Request.Uri,UriKind.Absolute,out var uri)||uri.Host!=ThumbHost)return;
        var core=view.CoreWebView2;if(core==null)return;
        var deferral=e.GetDeferral();
        try
        {
            string id=uri.AbsolutePath.TrimStart('/');
            int width=uri.Query.Contains("w=1280",StringComparison.Ordinal)?1280:320;
            string key=id+":"+width;
            if(!thumbCache.TryGetValue(key,out var image))
            {
                byte[]? data=null;
                if(thumbPaths.TryGetValue(id,out string? path)&&shared.Target is TransferTarget target)
                {
                    if(!ReferenceEquals(target,thumbTarget)){thumbClient?.Dispose();thumbClient=new SharedFolderClient(target);thumbTarget=target;}
                    try{data=await thumbClient!.ThumbnailAsync(path,width,CancellationToken.None);}
                    catch(Exception ex)when(ex is IOException or System.Net.Http.HttpRequestException or OperationCanceledException){}
                }
                if(closed)return;
                if(data==null){e.Response=core.Environment.CreateWebResourceResponse(null,404,"Not Found","Cache-Control: no-store");return;}
                string type=data.Length>3&&data[0]==0x89&&data[1]==(byte)'P'?"image/png":"image/jpeg";
                if(thumbCache.Count>600)thumbCache.Clear();
                image=(data,type);thumbCache[key]=image;
            }
            e.Response=core.Environment.CreateWebResourceResponse(new MemoryStream(image.Data,false),200,"OK",$"Content-Type: {image.Type}\nCache-Control: private, max-age=3600");
        }
        catch(Exception ex)when(ex is InvalidOperationException or COMException or ObjectDisposedException or ArgumentException){}
        finally{try{deferral.Complete();}catch(Exception ex)when(ex is InvalidOperationException or COMException or ObjectDisposedException){}}
    }

    void Received(object? sender,CoreWebView2WebMessageReceivedEventArgs e)
    {
        if(e.Source!=Page)return;
        try
        {
            using var json=JsonDocument.Parse(e.WebMessageAsJson);var m=json.RootElement;
            string type=m.GetProperty("type").GetString()??"";
            string? Text(string name)=>m.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
            switch(type)
            {
                case "ready":ready=true;wasConnected=shared.Connected;PushState();PushWindow();PushLibrary();if(shared.Connected)_=ScanAsync();break;
                case "window-drag":if(WindowState!=WindowState.Minimized)SystemCommand(SC_MOVE_CAPTION);break;
                case "window-resize":if(WindowState==WindowState.Normal&&Text("name") is string edgeName&&Edges.TryGetValue(edgeName,out int edge))SystemCommand(SC_SIZE+edge);break;
                case "window-close":Close();break;
                case "window-minimize":WindowState=WindowState.Minimized;break;
                case "window-zoom":WindowState=WindowState==WindowState.Maximized?WindowState.Normal:WindowState.Maximized;break;
                case "refresh":_=ScanAsync();break;
                case "game":
                    game=string.IsNullOrWhiteSpace(Text("game"))?null:Text("game")!.Trim();
                    if(game!=null)shared.SetLastGame(game);
                    _=ScanAsync();break;
                case "create-game":if(Text("name") is {Length:>0} name)_=CreateGameAsync(name);break;
                case "reveal-game":_=RevealAsync();break;
                case "copy":
                {
                    var paths=new List<string>();
                    if(m.TryGetProperty("paths",out var list)&&list.ValueKind==JsonValueKind.Array)
                        foreach(var item in list.EnumerateArray())if(item.GetString() is {Length:>0} p)paths.Add(p);
                    if(paths.Count>0)_=CopyAsync(paths);
                    break;
                }
            }
        }
        catch(Exception ex)when(ex is JsonException or InvalidOperationException or KeyNotFoundException){}
    }

    bool rescan;
    async Task ScanAsync()
    {
        if(!shared.Connected)return;
        if(scanning){rescan=true;return;}
        scanning=true;rescan=false;PushState();
        try
        {
            var (result,error)=await shared.ClipLibraryAsync(game);
            if(closed)return;
            if(error!=null){SetBanner(error,"err");return;}
            scan=result;
            if(scan!=null&&game!=null&&scan.Game.Length>0&&scan.Game!=game){game=scan.Game;shared.SetLastGame(game);}
            if(scan!=null&&game!=null&&scan.Game.Length==0)game=null; // the remembered game folder is gone
            if(bannerKind=="err")bannerText=null;
            PushLibrary();
        }
        finally{scanning=false;PushState();if(rescan&&!closed)_=ScanAsync();}
    }

    async Task CreateGameAsync(string name)
    {
        if(busy||!shared.Connected)return;
        busy=true;PushState();
        try
        {
            var (created,isNew,error)=await shared.EnsureGameAsync(name);
            if(created==null){SetBanner(error??"Could not create the game folder.","err");return;}
            game=created.Name;shared.SetLastGame(game);
            SetBanner(isNew?$"Created {created.Name} in Edit CLips.":$"\u201C{name}\u201D is your existing {created.Name} folder.","ok");
        }
        finally{busy=false;PushState();}
        await ScanAsync();
    }

    async Task CopyAsync(IReadOnlyList<string> paths)
    {
        if(busy||!shared.Connected||game==null)return;
        busy=true;SetBanner(paths.Count==1?$"Copying 1 clip to {game}\u2026":$"Copying {paths.Count} clips to {game}\u2026","info");
        try
        {
            var (result,error)=await shared.CopyClipsAsync(game,paths);
            if(result==null){SetBanner(error??"Could not copy the clips.","err");return;}
            string summary=ClipGames.Summary(result);
            SetBanner(result.Errors.Count>0?summary+": "+string.Join("; ",result.Errors.Take(3)):summary,result.Errors.Count>0?"err":"ok");
        }
        finally{busy=false;PushState();}
        await ScanAsync();
    }

    async Task RevealAsync()
    {
        if(!shared.Connected)return;
        string? error=await shared.RevealGameAsync(game);
        if(error!=null)SetBanner(error,"err");
        else switchToMac();
    }
}
