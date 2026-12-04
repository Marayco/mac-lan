using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MacDow.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;

namespace MacDow.Windows;

// The Files window: the shared folder drawn as a local web page (files.html) in WebView2.
// The page only asks for actions; every file operation happens in SharedFolder.
internal sealed class FilesWindow : Window
{
    const string Page="https://maclan-files.local/files.html";
    readonly SharedFolder shared;
    readonly Func<Session?> session;
    readonly RemoteAgent agent;
    readonly WebView2 view=new(){DefaultBackgroundColor=System.Drawing.Color.FromArgb(255,23,24,27)};
    readonly DispatcherTimer refresh=new(){Interval=TimeSpan.FromSeconds(20)};
    FileBrowserWindow? browser;
    bool ready,pushQueued;
    public bool IsBusy=>browser?.IsBusy==true;
    public Task CancelAndWaitAsync()=>browser?.CancelAndWaitAsync()??Task.CompletedTask;

    public FilesWindow(SharedFolder shared,Func<Session?> session,RemoteAgent agent)
    {
        this.shared=shared;this.session=session;this.agent=agent;
        Title="mac-lan · Shared folder";Width=780;Height=640;MinWidth=480;MinHeight=460;WindowStartupLocation=WindowStartupLocation.CenterScreen;
        Glass.Apply(this);Background=Glass.Solid;
        Content=view;
        Loaded+=async(_,_)=>await StartAsync();
        shared.Changed+=QueuePush;
        // Relative times ("2 min ago") and fading notices stay current without activity.
        refresh.Tick+=(_,_)=>QueuePush();refresh.Start();
        Closed+=(_,_)=>{shared.Changed-=QueuePush;refresh.Stop();view.Dispose();};
    }

    async Task StartAsync()
    {
        try
        {
            string cache=Path.Combine(Path.GetTempPath(),"mac-lan-WebView-files",Environment.ProcessId.ToString());
            var environment=await CoreWebView2Environment.CreateAsync(null,cache);
            await view.EnsureCoreWebView2Async(environment);
            var core=view.CoreWebView2;
            core.Settings.AreDevToolsEnabled=false;core.Settings.AreDefaultContextMenusEnabled=false;core.Settings.IsStatusBarEnabled=false;
            core.Settings.IsZoomControlEnabled=false;core.Settings.AreBrowserAcceleratorKeysEnabled=false;core.Settings.IsPasswordAutosaveEnabled=false;core.Settings.IsGeneralAutofillEnabled=false;
            core.PermissionRequested+=(_,e)=>e.State=CoreWebView2PermissionState.Deny;
            core.NewWindowRequested+=(_,e)=>e.Handled=true;
            core.DownloadStarting+=(_,e)=>e.Cancel=true;
            // A file dropped outside the page's drop handling must not open in the window.
            core.NavigationStarting+=(_,e)=>{if(e.Uri!=Page)e.Cancel=true;};
            core.SetVirtualHostNameToFolderMapping("maclan-files.local",Payloads.Root,CoreWebView2HostResourceAccessKind.Deny);
            core.WebMessageReceived+=Received;
            core.Navigate(Page);
        }
        catch(Exception e)when(e is not OutOfMemoryException)
        {
            Telemetry.Log.Record("files-window","webview-failed",error:e);
            var fallback=new StackPanel{Margin=new Thickness(28)};
            fallback.Children.Add(new TextBlock{Text="The Files window needs the Microsoft Edge WebView2 Runtime.",FontSize=18,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,10)});
            fallback.Children.Add(new TextBlock{Text="Your shared folder still syncs in the background: "+shared.LocalRoot,Foreground=Glass.Muted,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,16)});
            var open=new Button{Content="Open the shared folder",HorizontalAlignment=HorizontalAlignment.Left,Padding=new Thickness(14,8,14,8)};open.Click+=(_,_)=>shared.ShowOnPc(null);
            fallback.Children.Add(open);Content=fallback;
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
            int id=m.TryGetProperty("id",out var i)&&i.ValueKind==JsonValueKind.Number?i.GetInt32():0;
            bool value=m.TryGetProperty("value",out var v)&&v.ValueKind==JsonValueKind.True;
            switch(type)
            {
                case "ready":ready=true;Push();break;
                case "drop":
                {
                    var paths=new List<string>();
                    if(e.AdditionalObjects!=null)foreach(var item in e.AdditionalObjects)if(item is CoreWebView2File file&&file.Path.Length>0)paths.Add(file.Path);
                    if(paths.Count>0)shared.Send(paths);
                    break;
                }
                case "pick-files":
                {
                    var picker=new OpenFileDialog{Title="Choose files to send to your Mac",Multiselect=true,CheckFileExists=true};
                    if(picker.ShowDialog(this)==true)shared.Send(picker.FileNames);
                    break;
                }
                case "pick-folder":
                {
                    var picker=new OpenFolderDialog{Title="Choose folders to send to your Mac",Multiselect=true};
                    if(picker.ShowDialog(this)==true)shared.Send(picker.FolderNames);
                    break;
                }
                case "paste":Paste();break;
                case "cancel":shared.Cancel(id);break;
                case "retry":shared.Retry(id);break;
                case "show-pc":shared.ShowOnPc(name);break;
                case "show-mac":_=ShowOnMacAsync(name);break;
                case "reveal-setting":shared.SetRevealOnSend(value);break;
                case "sendto-setting":shared.SetSendToMenu(value);break;
                case "advanced":OpenAdvanced();break;
            }
        }
        catch(Exception ex)when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException){}
    }

    async Task ShowOnMacAsync(string? name)
    {
        string? problem=await shared.RevealOnMacAsync(name);
        if(problem!=null)shared.Note(problem);
    }

    void Paste()
    {
        try
        {
            if(!Clipboard.ContainsFileDropList()){shared.Note("Copy files in File Explorer first, then paste them here.");return;}
            var list=Clipboard.GetFileDropList();var paths=new List<string>();
            foreach(string? path in list)if(path!=null)paths.Add(path);
            shared.Send(paths);
        }
        catch(System.Runtime.InteropServices.COMException){shared.Note("The clipboard is busy. Try pasting again.");}
    }

    void OpenAdvanced()
    {
        if(browser!=null){browser.Activate();return;}
        var window=new FileBrowserWindow(session(),agent){Owner=this};
        browser=window;
        try{window.ShowDialog();}finally{browser=null;}
    }

    void QueuePush()
    {
        if(!ready||pushQueued)return;
        pushQueued=true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background,()=>{pushQueued=false;Push();});
    }

    void Push()
    {
        if(!ready||view.CoreWebView2==null)return;
        try{view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(State(shared)));}
        catch(Exception e)when(e is InvalidOperationException or System.Runtime.InteropServices.COMException){}
    }

    // Everything the page draws. Items are matched across computers by their Windows name.
    internal static object State(SharedFolder shared)
    {
        var rows=new Dictionary<string,Row>(StringComparer.OrdinalIgnoreCase);
        foreach(var item in shared.PcItems)
        {
            if(SharedFolderPlan.Hidden(item.Name))continue;
            rows[item.Name]=new Row{Name=item.Name,Folder=item.Folder,Bytes=item.Bytes,Modified=item.Modified,Pc=true};
        }
        if(shared.Connected&&shared.MacListing)
            foreach(var item in shared.MacItems)
            {
                if(SharedFolderPlan.Hidden(item.Name))continue;
                string key=SharedFolderPlan.LocalName(item.Name);
                if(rows.TryGetValue(key,out var row)){row.Mac=true;row.MacName=item.Name;}
                else rows[key]=new Row{Name=item.Name,MacName=item.Name,Folder=item.Folder,Bytes=item.Bytes,Modified=item.Modified,Mac=true};
            }
        var items=rows.Values.OrderByDescending(r=>r.Modified).Take(500).Select(r=>
        {
            var recent=shared.Recent(r.Name);
            return new{name=r.Name,macName=r.MacName,folder=r.Folder,bytes=r.Bytes,modified=r.Modified.ToUnixTimeMilliseconds(),pc=r.Pc,mac=shared.Connected&&shared.MacListing?r.Mac:(bool?)null,recent=recent?.Direction};
        }).ToArray();
        var jobs=shared.Jobs.Select(j=>new{id=j.Id,name=j.Name,folder=j.Folder,toMac=j.Kind==SharedJobKind.Send,running=j.Running,failed=j.Failed,text=j.Text,done=j.Done,total=j.Total,automatic=j.Automatic}).ToArray();
        return new
        {
            type="state",connected=shared.Connected,macName=shared.MacName,macListing=shared.MacListing,problem=shared.Problem,notice=shared.Notice,
            pcPath=shared.LocalRoot,revealOnSend=shared.RevealOnSend,sendToMenu=shared.SendToMenu,items,jobs,now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
    }
    sealed class Row{public string Name="";public string? MacName;public bool Folder,Pc,Mac;public long Bytes;public DateTimeOffset Modified;}
}
