using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Shell;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MacDow.Windows;

// GUI window for scanning After Effects projects on the paired MacBook, opening them
// directly in AE (with swift Mac cleanup) and packaging their clips + .aep together
// into Google Drive-ready bundles.
internal sealed class AfterEffectsProjectsWindow : Window
{
    const string Page="https://maclan-ae.local/ae-projects.html";
    readonly SharedFolder shared;
    readonly Action switchToMac;
    readonly WebView2 view=new(){DefaultBackgroundColor=System.Drawing.Color.FromArgb(255,30,30,30)};
    IReadOnlyList<AfterEffectsProjectItem> projects=Array.Empty<AfterEffectsProjectItem>();
    string activeProject="";
    bool aeRunning;
    int aeInstances;
    bool ready,scanning,busy,wasConnected,closed;
    string busyPath="";
    string? bannerText,bannerKind,bannerRevealPath;

    public AfterEffectsProjectsWindow(SharedFolder shared,Action switchToMac)
    {
        this.shared=shared;this.switchToMac=switchToMac;
        Title="mac-lan · After Effects Projects";Width=860;Height=640;MinWidth=600;MinHeight=460;WindowStartupLocation=WindowStartupLocation.CenterScreen;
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
        Closed+=(_,_)=>{closed=true;ready=false;shared.Changed-=OnSharedChanged;view.Dispose();};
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
        double frame=(GetSystemMetrics(32)+GetSystemMetrics(92))/scale;
        view.Margin=new Thickness(frame);
    }

    void SystemCommand(int command)
    {
        var hwnd=new WindowInteropHelper(this).Handle;if(hwnd==0)return;
        ReleaseCapture();PostMessage(hwnd,WM_SYSCOMMAND,command,0);
    }

    void OnSharedChanged()=>Dispatcher.BeginInvoke(()=>
    {
        if(closed)return;
        bool nowConnected=shared.Connected;
        Push();
        if(nowConnected&&!wasConnected&&ready&&!scanning)_=ScanAsync();
        wasConnected=nowConnected;
    });

    void PushWindow()
    {
        if(closed||!ready)return;
        try{view.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new{type="window",active=IsActive,maximized=WindowState==WindowState.Maximized}));}
        catch(Exception e)when(e is InvalidOperationException or COMException or ObjectDisposedException){}
    }

    void Push()
    {
        if(closed||!ready)return;
        var items=projects.Select(p=>new
        {
            name=p.Name,path=p.Path,folder=p.Folder,bytes=p.Bytes,
            modified=p.Modified.ToUnixTimeMilliseconds(),active=p.Active,bundled=p.Bundled,bundlePath=p.BundlePath
        }).ToArray();
        var payload=new
        {
            type="state",connected=shared.Connected,macName=shared.MacName,scanning,busy,busyPath,
            projects=items,
            banner=bannerText==null?null:new{text=bannerText,kind=bannerKind??"info",revealPath=bannerRevealPath??""}
        };
        try{view.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload));}
        catch(Exception e)when(e is InvalidOperationException or COMException or ObjectDisposedException){}
    }

    void SetBanner(string? text,string kind="info",string? revealPath=null)
    {
        bannerText=text;bannerKind=kind;bannerRevealPath=revealPath;Push();
    }

    async Task StartAsync()
    {
        try
        {
            string cache=Path.Combine(Path.GetTempPath(),"mac-lan-WebView-ae",Environment.ProcessId.ToString());
            var environment=await CoreWebView2Environment.CreateAsync(null,cache);
            await view.EnsureCoreWebView2Async(environment);
            var core=view.CoreWebView2;
            core.Settings.AreDevToolsEnabled=false;core.Settings.AreDefaultContextMenusEnabled=false;core.Settings.IsStatusBarEnabled=false;
            core.Settings.IsZoomControlEnabled=false;core.Settings.AreBrowserAcceleratorKeysEnabled=false;core.Settings.IsPasswordAutosaveEnabled=false;core.Settings.IsGeneralAutofillEnabled=false;
            core.PermissionRequested+=(_,e)=>e.State=CoreWebView2PermissionState.Deny;
            core.NewWindowRequested+=(_,e)=>e.Handled=true;
            core.DownloadStarting+=(_,e)=>e.Cancel=true;
            core.NavigationStarting+=(_,e)=>{if(e.Uri!=Page)e.Cancel=true;};
            core.SetVirtualHostNameToFolderMapping("maclan-ae.local",Payloads.Root,CoreWebView2HostResourceAccessKind.Deny);
            core.WebMessageReceived+=Received;
            core.Navigate(Page);
        }
        catch(Exception e)when(e is not OutOfMemoryException)
        {
            Telemetry.Log.Record("ae-projects-window","webview-failed",error:e);
            WindowChrome.SetWindowChrome(this,null);Glass.Apply(this);
            Content=new TextBlock{Text="After Effects Projects needs the Microsoft Edge WebView2 Runtime.",Margin=new Thickness(24),TextWrapping=TextWrapping.Wrap};
        }
    }

    void Received(object? sender,CoreWebView2WebMessageReceivedEventArgs e)
    {
        if(e.Source!=Page)return;
        try
        {
            using var json=JsonDocument.Parse(e.WebMessageAsJson);var m=json.RootElement;
            string type=m.GetProperty("type").GetString()??"";
            string? name=m.TryGetProperty("name",out var n)&&n.ValueKind==JsonValueKind.String?n.GetString():null;
            string? path=m.TryGetProperty("path",out var p)&&p.ValueKind==JsonValueKind.String?p.GetString():null;
            string destination=m.TryGetProperty("destination",out var d)&&d.ValueKind==JsonValueKind.String?d.GetString()??"drive":"drive";
            switch(type)
            {
                case "ready":ready=true;wasConnected=shared.Connected;Push();PushWindow();if(shared.Connected)_=ScanAsync();break;
                case "window-drag":if(WindowState!=WindowState.Minimized)SystemCommand(SC_MOVE_CAPTION);break;
                case "window-resize":if(WindowState==WindowState.Normal&&name!=null&&Edges.TryGetValue(name,out int edge))SystemCommand(SC_SIZE+edge);break;
                case "window-close":Close();break;
                case "window-minimize":WindowState=WindowState.Minimized;break;
                case "window-zoom":WindowState=WindowState==WindowState.Maximized?WindowState.Normal:WindowState.Maximized;break;
                case "scan":_=ScanAsync();break;
                case "new-project":_=NewProjectAsync(name);break;
                case "open-project":if(!string.IsNullOrEmpty(path))_=OpenProjectAsync(path);break;
                case "bundle-open":_=BundleBatchAsync(new[]{""},destination);break;
                case "bundle-paths":
                {
                    var paths=new List<string>();
                    if(m.TryGetProperty("paths",out var arr)&&arr.ValueKind==JsonValueKind.Array)
                        foreach(var item in arr.EnumerateArray())if(item.GetString() is {Length:>0} itemPath)paths.Add(itemPath);
                    if(paths.Count>0)_=BundleBatchAsync(paths,destination);
                    break;
                }
                case "reveal":_=RevealAsync(path);break;
            }
        }
        catch(Exception ex)when(ex is JsonException or InvalidOperationException or KeyNotFoundException){}
    }

    async Task ScanAsync()
    {
        if(scanning||!shared.Connected)return;
        scanning=true;Push();
        try
        {
            var (scan,error)=await shared.ListAfterEffectsProjectsAsync();
            if(error!=null){SetBanner(error,"err");return;}
            projects=scan?.Projects??Array.Empty<AfterEffectsProjectItem>();
            activeProject=scan?.ActiveProject??"";
            aeRunning=scan?.AeRunning==true;
            aeInstances=scan?.AeInstances??0;
            if(bannerKind=="err")SetBanner(null);
        }
        finally{scanning=false;Push();}
    }

    // Prompts the user before closing a currently open After Effects project so there is
    // always a single clean After Effects instance with only their chosen project open.
    bool ConfirmCloseCurrentProject(string? targetPath)
    {
        if(!aeRunning)return true;
        bool sameProject=!string.IsNullOrEmpty(targetPath)&&!string.IsNullOrEmpty(activeProject)&&string.Equals(targetPath,activeProject,StringComparison.OrdinalIgnoreCase);
        if(sameProject&&aeInstances<=1)return true;
        string currentLabel=!string.IsNullOrEmpty(activeProject)?Path.GetFileName(activeProject):"the open After Effects project";
        string extraNote=aeInstances>1?$"\n\n({aeInstances} After Effects windows are currently open on your Mac — extra copies will be closed so only 1 remains.)":"";
        var answer=MessageBox.Show(this,
            $"Close \"{currentLabel}\" in After Effects?{extraNote}\n\nClick Yes to save and close it so only your chosen project opens in a single After Effects window.",
            "mac-lan · Close open After Effects project?",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        return answer==MessageBoxResult.Yes;
    }

    async Task NewProjectAsync(string? name)
    {
        if(busy||!shared.Connected)return;
        if(!ConfirmCloseCurrentProject(null))return;
        busy=true;busyPath="__new__";
        string trimmed=(name??"").Trim();
        SetBanner(trimmed.Length>0?$"Cleaning Mac & creating \"{trimmed}\" in After Effects…":"Cleaning Mac & starting a new After Effects project…","info");
        try
        {
            var (ok,message)=await shared.CreateNewAfterEffectsProjectAsync(trimmed,closeCurrent:aeRunning);
            shared.ShowBarBanner(message,ok?6:10);
            if(!ok){SetBanner(message,"err");return;}
            Close();
            switchToMac();
        }
        finally{busy=false;busyPath="";Push();}
    }

    async Task OpenProjectAsync(string path)
    {
        if(busy||!shared.Connected)return;
        if(!ConfirmCloseCurrentProject(path))return;
        busy=true;busyPath=path;SetBanner($"Cleaning Mac & opening {Path.GetFileName(path)} in After Effects…","info");
        try
        {
            var (ok,message)=await shared.OpenAfterEffectsProjectAsync(path,closeCurrent:aeRunning);
            shared.ShowBarBanner(message,ok?6:10);
            if(!ok){SetBanner(message,"err");return;}
            Close();
            switchToMac();
        }
        finally{busy=false;busyPath="";Push();}
    }

    async Task BundleBatchAsync(IReadOnlyList<string> paths,string destination)
    {
        if(busy||!shared.Connected)return;
        busy=true;
        int succeeded=0,totalClips=0,totalMissing=0;
        string? lastBundleDir=null;
        try
        {
            for(int i=0;i<paths.Count;i++)
            {
                string current=paths[i];
                busyPath=current;
                string label=string.IsNullOrEmpty(current)?"open After Effects project":Path.GetFileName(current);
                SetBanner(paths.Count>1?$"Packaging {i+1}/{paths.Count}: {label} (clips + pf)…":$"Packaging {label} (clips + pf)…","info");
                var (receipt,error)=await shared.BundleAfterEffectsAsync(string.IsNullOrEmpty(current)?null:current,destination);
                if(error!=null||receipt==null)
                {
                    SetBanner($"Stopped on {label}: {error??"Could not package project."}","err",lastBundleDir);
                    return;
                }
                succeeded++;
                totalClips+=receipt.CopiedClips;
                totalMissing+=receipt.Missing.Count;
                lastBundleDir=string.IsNullOrEmpty(receipt.BundleDir)?null:receipt.BundleDir;
            }
            string destLabel=destination=="drive"?"Desktop/AE Drive Bundles":"beside each project";
            string missingNote=totalMissing>0?$" ({totalMissing} already-missing clip(s) skipped)":"";
            string done=succeeded==1
                ?$"Packaged project + {totalClips} {(totalClips==1?"clip":"clips")} into {destLabel}{missingNote}. Ready for Google Drive!"
                :$"Packaged {succeeded} projects + {totalClips} clips into {destLabel}{missingNote}. Ready for Google Drive!";
            SetBanner(done,totalMissing>0?"info":"ok",lastBundleDir);
            shared.ShowBarBanner(done,10);
            await ScanAsync();
        }
        finally{busy=false;busyPath="";Push();}
    }

    async Task RevealAsync(string? path)
    {
        if(!shared.Connected)return;
        string? error=await shared.RevealAfterEffectsPathAsync(path);
        if(error!=null)SetBanner(error,"err");
        else switchToMac();
    }
}
