using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using MacDow.Core;

namespace MacDow.Windows;

internal enum SharedJobKind{Send,Receive,Offer}

internal sealed class SharedJob(int id,SharedJobKind kind,string name,bool folder)
{
    public int Id {get;}=id;
    public SharedJobKind Kind {get;}=kind;
    public string Name {get;}=name;
    public bool Folder {get;}=folder;
    public string? Source {get;init;}
    public SharedItem? MacItem {get;init;}
    public FileOffer? Offer {get;init;}
    // Created by the folder sync rather than by a drop, a pick or Send to.
    public bool Automatic {get;init;}
    // Direct drop onto the MacBook tab (or --ae launcher): hand off to After Effects
    // without creating a duplicate local copy in Windows Desktop\mac-lan.
    public string? Action {get;init;}
    public bool SkipLocalCopy {get;init;}
    // Game folder in Desktop/Edit CLips on the Mac that the clips of this drop are also copied to.
    public string? Game {get;init;}
    public string? Batch {get;init;}
    public bool Failed {get;set;}
    public bool Running {get;set;}
    public string Text {get;set;}="";
    public long Done {get;set;}
    public long Total {get;set;}
    public DateTime RetryAfter {get;set;}
}

// The two-way shared folder: Desktop\mac-lan on this PC and Desktop/mac-lan on the Mac.
// New items on either side are copied to the other while the Mac is connected. Items
// dropped on the Files window, picked there or sent from Explorer go to the Mac first,
// then are copied into this PC's folder. Deleting never propagates.
// All state changes happen on the thread that created it (the UI thread).
internal sealed class SharedFolder : IDisposable
{
    static readonly TimeSpan PollInterval=TimeSpan.FromSeconds(2);
    readonly string statePath;
    readonly SharedFolderMemory memory=new();
    readonly List<SharedJob> jobs=new();
    readonly Dictionary<string,(string Direction,DateTime At)> recent=new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string,SharedItem>? previousMac,previousPc;
    TransferTarget? target;
    CancellationTokenSource? attached;
    CancellationTokenSource? current;
    TaskCompletionSource? currentDone;
    TaskCompletionSource kick=new(TaskCreationOptions.RunContinuationsAsynchronously);
    string? lastOffer;
    int nextId;
    long lastRaise;
    bool disposed;

    public string LocalRoot {get;}
    public string? MacName {get;private set;}
    public bool Connected=>target!=null;
    // False when the connected Mac app is too old to list its folder.
    public bool MacListing {get;private set;}=true;
    public string? Problem {get;private set;}
    public bool RevealOnSend {get;private set;}=true;
    public bool SendToMenu {get;private set;}=true;
    // The Files window floats above other windows unless the user unpins it.
    public bool KeepOnTop {get;private set;}=true;
    // The game chosen last for clips, offered first next time, and the Mac's game
    // folders as last seen, so the question can be asked before the Mac answers.
    public string? LastGame {get;private set;}
    public IReadOnlyList<ClipGameInfo> KnownGames {get;private set;}=Array.Empty<ClipGameInfo>();
    internal TransferTarget? Target=>target;
    public IReadOnlyList<SharedItem> MacItems {get;private set;}=Array.Empty<SharedItem>();
    public IReadOnlyList<SharedItem> PcItems {get;private set;}=Array.Empty<SharedItem>();
    public IReadOnlyList<SharedJob> Jobs=>jobs;
    public bool IsBusy=>current!=null;
    public event Action? Changed;
    string? notice;
    DateTime noticeAt;
    string? barBanner;
    DateTime barBannerUntil;
    // A one-off message, such as an item that could not be added. It fades after a while.
    public string? Notice=>notice!=null&&DateTime.UtcNow-noticeAt<TimeSpan.FromSeconds(12)?notice:null;
    public void Note(string text){notice=text;noticeAt=DateTime.UtcNow;Raise();}
    public void ShowBarBanner(string text,int seconds=6){barBanner=text;barBannerUntil=DateTime.UtcNow.AddSeconds(seconds);Raise();}

    // Compact status shown right on the top bar while a direct drop/AE transfer runs.
    public (string Text,double? Progress)? DirectTransferStatus()
    {
        var active=jobs.FirstOrDefault(j=>j.SkipLocalCopy&&j.Running);
        if(active!=null)
        {
            double? fraction=active.Total>0?Math.Clamp((double)active.Done/active.Total,0,1):(double?)null;
            int queued=jobs.Count(j=>j.SkipLocalCopy&&!j.Failed);
            string label=queued>1?$"Sending {active.Name} (+{queued-1} more)":$"Sending {active.Name}";
            string pct=fraction!=null?$" · {(int)Math.Round(fraction.Value*100)}%":"";
            return (label+pct,fraction);
        }
        int waiting=jobs.Count(j=>j.SkipLocalCopy&&!j.Failed);
        if(waiting>0)
        {
            string label=waiting==1?"1 item queued for After Effects":$"{waiting} items queued for After Effects";
            return (Connected?label:label+" (waiting for Mac)",null);
        }
        if(barBanner!=null&&DateTime.UtcNow<barBannerUntil)return (barBanner,null);
        return null;
    }

    public SharedFolder(string? localRoot=null,string? statePath=null)
    {
        LocalRoot=localRoot??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),"mac-lan");
        this.statePath=statePath??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MAC-DOW","shared-folder.json");
        Load();
        try{PcItems=SharedFolderFiles.List(LocalRoot);}catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
    }

    public (string Direction,DateTime At)? Recent(string name)=>recent.TryGetValue(name,out var value)&&DateTime.UtcNow-value.At<TimeSpan.FromMinutes(2)?value:null;

    void Load()
    {
        try
        {
            if(!File.Exists(statePath))return;
            using var json=JsonDocument.Parse(File.ReadAllBytes(statePath));var root=json.RootElement;
            foreach(var (property,set) in new[]{("mac",memory.Mac),("pc",memory.Pc)})
                if(root.TryGetProperty(property,out var names)&&names.ValueKind==JsonValueKind.Array)
                    foreach(var name in names.EnumerateArray())if(name.GetString() is {Length:>0} text)set.Add(text);
            if(root.TryGetProperty("revealOnSend",out var reveal)&&reveal.ValueKind is JsonValueKind.True or JsonValueKind.False)RevealOnSend=reveal.GetBoolean();
            if(root.TryGetProperty("sendToMenu",out var menu)&&menu.ValueKind is JsonValueKind.True or JsonValueKind.False)SendToMenu=menu.GetBoolean();
            if(root.TryGetProperty("keepOnTop",out var top)&&top.ValueKind is JsonValueKind.True or JsonValueKind.False)KeepOnTop=top.GetBoolean();
            if(root.TryGetProperty("lastGame",out var last)&&last.ValueKind==JsonValueKind.String&&last.GetString() is {Length:>0 and <=256} game)LastGame=game;
            if(root.TryGetProperty("games",out var games)&&games.ValueKind==JsonValueKind.Array)
            {
                var known=new List<ClipGameInfo>();
                foreach(var g in games.EnumerateArray())try{known.Add(ClipGames.ParseGame(g));}catch(InvalidDataException){}
                KnownGames=known;
            }
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException){}
    }
    void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
            string temporary=statePath+"."+Guid.NewGuid().ToString("N")+".tmp";
            File.WriteAllBytes(temporary,JsonSerializer.SerializeToUtf8Bytes(new{mac=memory.Mac.Order(),pc=memory.Pc.Order(),revealOnSend=RevealOnSend,sendToMenu=SendToMenu,keepOnTop=KeepOnTop,
                lastGame=LastGame,games=KnownGames.Select(g=>new{name=g.Name,aliases=g.Aliases})}));
            File.Move(temporary,statePath,true);
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
    }

    void Raise(bool throttle=false)
    {
        long now=Environment.TickCount64;
        if(throttle&&now-lastRaise<120)return;
        lastRaise=now;Changed?.Invoke();
    }
    void Kick()=>kick.TrySetResult();

    public void SetRevealOnSend(bool value){RevealOnSend=value;Save();Raise();}
    public void SetKeepOnTop(bool value){KeepOnTop=value;Save();}
    public void SetSendToMenu(bool value){SendToMenu=value;Save();SendToShortcut.Apply(value);Raise();}
    public void SetLastGame(string? game){LastGame=string.IsNullOrWhiteSpace(game)?LastGame:game.Trim();Save();}
    public void RememberGames(IReadOnlyList<ClipGameInfo> games){KnownGames=games;Save();}

    public void Attach(TransferTarget transfer,string? macName)
    {
        if(disposed)return;
        Detach();
        target=transfer;MacName=macName;MacListing=true;Problem=null;previousMac=null;lastOffer=null;
        attached=CancellationTokenSource.CreateLinkedTokenSource(transfer.SessionEnded);
        _=RunAsync(transfer,attached.Token);
        Raise();
    }
    public void Detach()
    {
        attached?.Cancel();attached=null;target=null;current?.Cancel();
        jobs.RemoveAll(job=>job.Automatic&&!job.Running||job.Kind==SharedJobKind.Offer&&!job.Running);
        foreach(var job in jobs.Where(j=>!j.Running)){job.Failed=false;job.Text="";}
        Raise();
    }
    public Task CancelAndWaitAsync(){current?.Cancel();return currentDone?.Task??Task.CompletedTask;}

    // Items the user dropped, picked or sent from Explorer. They go ahead of folder sync.
    public string? Send(IEnumerable<string> paths)=>SendInternal(paths,action:null,skipLocalCopy:false);

    // Direct handoff to After Effects (drop onto the MacBook tab or --ae shortcut):
    // uploads straight to the Mac without duplicating large footage on Windows Desktop.
    // With a game, the drop is one batch: its videos are also copied to that game's folder.
    public string? SendToAfterEffects(IEnumerable<string> paths,string? game=null)=>
        SendInternal(paths,action:"after-effects",skipLocalCopy:true,game:string.IsNullOrWhiteSpace(game)?null:game.Trim(),batch:string.IsNullOrWhiteSpace(game)?null:ClipGames.NewBatchId());

    string? SendInternal(IEnumerable<string> paths,string? action,bool skipLocalCopy,string? game=null,string? batch=null)
    {
        string? problem=null;int added=0;
        int insertAt=jobs.FindIndex(job=>job.Automatic&&!job.Running);if(insertAt<0)insertAt=jobs.Count;
        foreach(string selected in paths)
        {
            try
            {
                string path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(selected));
                var attributes=File.GetAttributes(path);
                if((attributes&FileAttributes.ReparsePoint)!=0){problem="Shortcuts and linked folders can't be sent. Choose the original file instead.";continue;}
                string name=Path.GetFileName(path);FileTransferPackage.ValidateName(name);
                if(jobs.Any(job=>job.Source!=null&&string.Equals(job.Source,path,StringComparison.OrdinalIgnoreCase)&&!job.Failed))continue;
                jobs.Insert(insertAt++,new SharedJob(++nextId,SharedJobKind.Send,name,(attributes&FileAttributes.Directory)!=0){Source=path,Action=action,SkipLocalCopy=skipLocalCopy,Game=game,Batch=batch,Text=Connected?"Waiting":"Waiting for your Mac"});
                added++;
            }
            catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or NotSupportedException)
            {problem=e is InvalidDataException?e.Message:"One of these items can't be read. Check that it still exists and you can open it.";}
        }
        if(problem!=null){Note(problem);if(skipLocalCopy)ShowBarBanner(problem,7);}
        if(added>0){Kick();Raise();}
        return problem;
    }
    public void Cancel(int id)
    {
        var job=jobs.FirstOrDefault(j=>j.Id==id);if(job==null)return;
        if(job.Running){current?.Cancel();return;}
        jobs.Remove(job);Raise();
    }
    public void Retry(int id)
    {
        var job=jobs.FirstOrDefault(j=>j.Id==id);if(job==null||!job.Failed)return;
        job.Failed=false;job.Text="Waiting";job.RetryAfter=default;Kick();Raise();
    }

    public async Task<string?> RevealOnMacAsync(string? name)
    {
        if(target is not TransferTarget transfer)return "Connect to your Mac first.";
        try{using var client=new SharedFolderClient(transfer);await client.RevealAsync(name,CancellationToken.None);return null;}
        catch(Exception e)when(e is IOException or HttpRequestException or OperationCanceledException)
        {return e is IOException?e.Message:"Your Mac didn't respond. Check the connection and try again.";}
    }
    public async Task<(bool Ok,string Message)> OpenAfterEffectsAsync()
    {
        if(target is not TransferTarget transfer)return (false,"Connect to your Mac first.");
        try
        {
            using var client=new SharedFolderClient(transfer);
            var (app,closed)=await client.OpenAfterEffectsAsync(CancellationToken.None);
            string summary=closed.Count==0?$"Opened {app}":$"Opened {app} · closed {string.Join(", ",closed.Take(3))}{(closed.Count>3?$" (+{closed.Count-3})":"")}";
            return (true,summary);
        }
        catch(Exception e)when(e is IOException or HttpRequestException or OperationCanceledException)
        {return (false,e is IOException?e.Message:"Your Mac didn't respond. Check the connection and try again.");}
    }
    public async Task<(AfterEffectsScanResult? Scan,string? Error)> ListAfterEffectsProjectsAsync()
    {
        if(target is not TransferTarget transfer)return (null,"Connect to your Mac first.");
        try{using var client=new SharedFolderClient(transfer);return (await client.ListAfterEffectsProjectsAsync(CancellationToken.None),null);}
        catch(Exception e)when(e is IOException or HttpRequestException or OperationCanceledException)
        {return (null,e is IOException?e.Message:"Your Mac didn't respond. Check the connection and try again.");}
    }
    public async Task<(bool Ok,string Message)> CreateNewAfterEffectsProjectAsync(string? name,bool closeCurrent=false)
    {
        if(target is not TransferTarget transfer)return (false,"Connect to your Mac first.");
        try
        {
            using var client=new SharedFolderClient(transfer);
            var (app,projectPath,closed)=await client.CreateNewAfterEffectsProjectAsync(name,closeCurrent,CancellationToken.None);
            string created=string.IsNullOrEmpty(projectPath)?$"Started new project in {app}":$"Created {Path.GetFileName(projectPath)} (+ Footage/) in {app}";
            string summary=closed.Count==0?created:$"{created} · closed {string.Join(", ",closed.Take(3))}{(closed.Count>3?$" (+{closed.Count-3})":"")}";
            return (true,summary);
        }
        catch(Exception e)when(e is IOException or HttpRequestException or OperationCanceledException)
        {return (false,e is IOException?e.Message:"Your Mac didn't respond. Check the connection and try again.");}
    }
    public async Task<(bool Ok,string Message)> OpenAfterEffectsProjectAsync(string projectPath,bool closeCurrent=false)
    {
        if(target is not TransferTarget transfer)return (false,"Connect to your Mac first.");
        try
        {
            using var client=new SharedFolderClient(transfer);
            var (app,closed)=await client.OpenAfterEffectsProjectAsync(projectPath,closeCurrent,CancellationToken.None);
            string summary=closed.Count==0?$"Opened {Path.GetFileName(projectPath)} in {app}":$"Opened {Path.GetFileName(projectPath)} · closed {string.Join(", ",closed.Take(3))}{(closed.Count>3?$" (+{closed.Count-3})":"")}";
            return (true,summary);
        }
        catch(Exception e)when(e is IOException or HttpRequestException or OperationCanceledException)
        {return (false,e is IOException?e.Message:"Your Mac didn't respond. Check the connection and try again.");}
    }
    public async Task<string?> RevealAfterEffectsPathAsync(string? path)
    {
        if(target is not TransferTarget transfer)return "Connect to your Mac first.";
        try{using var client=new SharedFolderClient(transfer);await client.RevealAfterEffectsPathAsync(path,CancellationToken.None);return null;}
        catch(Exception e)when(e is IOException or HttpRequestException or OperationCanceledException)
        {return e is IOException?e.Message:"Your Mac didn't respond. Check the connection and try again.";}
    }
    public async Task<(AfterEffectsBundleReceipt? Receipt,string? Error)> BundleAfterEffectsAsync(string? projectPath=null,string destination="drive")
    {
        if(target is not TransferTarget transfer)return (null,"Connect to your Mac first.");
        try{using var client=new SharedFolderClient(transfer);return (await client.BundleAfterEffectsAsync(projectPath,destination,CancellationToken.None),null);}
        catch(Exception e)when(e is IOException or HttpRequestException or OperationCanceledException)
        {return (null,e is IOException?e.Message:"Your Mac didn't respond. Check the connection and try again.");}
    }
    public void ShowOnPc(string? name)
    {
        try
        {
            Directory.CreateDirectory(LocalRoot);
            string path=name==null?LocalRoot:Path.Combine(LocalRoot,name);
            if(name!=null&&(Path.GetFileName(path)!=name||!File.Exists(path)&&!Directory.Exists(path))){path=LocalRoot;name=null;}
            var start=new ProcessStartInfo("explorer.exe"){UseShellExecute=false};
            if(name==null)start.ArgumentList.Add(path);else start.ArgumentList.Add("/select,"+path);
            Process.Start(start)?.Dispose();
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception){}
    }

    async Task RunAsync(TransferTarget transfer,CancellationToken token)
    {
        using var shared=new SharedFolderClient(transfer);
        using var offers=new FileReceiveClient(transfer);
        while(!token.IsCancellationRequested&&!disposed)
        {
            try
            {
                await PollAsync(shared,offers,token);
                if(token.IsCancellationRequested)break;
                var job=jobs.FirstOrDefault(j=>!j.Failed&&!j.Running&&j.RetryAfter<=DateTime.UtcNow);
                if(job!=null){await ExecuteAsync(job,transfer,shared,offers,token);continue;}
            }
            catch(Exception e)when(e is not OutOfMemoryException){Telemetry.Log.Record("shared-folder","loop-failed",error:e);}
            var wake=kick.Task;
            try{await Task.WhenAny(wake,Task.Delay(PollInterval,token));}catch(OperationCanceledException){}
            if(wake.IsCompleted)kick=new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    async Task PollAsync(SharedFolderClient shared,FileReceiveClient offers,CancellationToken token)
    {
        IReadOnlyList<SharedItem>? mac=null;
        try
        {
            if(MacListing)
            {
                mac=await shared.ListAsync(token);
                if(mac==null)MacListing=false;
                Problem=null;
            }
        }
        catch(OperationCanceledException){return;}
        catch(Exception e)when(e is IOException or HttpRequestException){mac=null;Problem=e is IOException?e.Message:null;}
        IReadOnlyList<SharedItem> pc;
        try{pc=await Task.Run(()=>SharedFolderFiles.List(LocalRoot),token);}
        catch(OperationCanceledException){return;}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){Problem="This PC's shared folder can't be opened: "+LocalRoot;Raise();return;}
        if(token.IsCancellationRequested)return;
        var busy=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var job in jobs){busy.Add(job.Name);if(job.MacItem!=null)busy.Add(job.MacItem.Name);}
        var actions=SharedFolderPlan.Compute(memory,mac,pc,previousMac,previousPc,DateTimeOffset.UtcNow,busy,SharedFolderPlan.LocalName);
        foreach(var item in actions.Upload)
            jobs.Add(new SharedJob(++nextId,SharedJobKind.Send,item.Name,item.Folder){Source=Path.Combine(LocalRoot,item.Name),Automatic=true,Text="Waiting",Total=item.Bytes});
        foreach(var item in actions.Download)
            jobs.Add(new SharedJob(++nextId,SharedJobKind.Receive,item.Name,item.Folder){MacItem=item,Automatic=true,Text="Waiting",Total=item.Bytes});
        if(mac!=null){MacItems=mac;previousMac=SharedFolderPlan.Index(mac);}
        PcItems=pc;previousPc=SharedFolderPlan.Index(pc);
        if(actions.Upload.Count+actions.Download.Count>0)Save();
        // A file chosen with Send File to Windows in the Mac menu arrives in the shared folder too.
        try
        {
            var offer=await offers.GetOfferAsync(token);
            if(offer.Id!=lastOffer&&!jobs.Any(j=>j.Offer?.Id==offer.Id)){lastOffer=offer.Id;jobs.Insert(0,new SharedJob(++nextId,SharedJobKind.Offer,offer.Name,false){Offer=offer,Text="Waiting",Total=offer.Bytes});}
        }
        catch(Exception e)when(e is InvalidDataException or IOException or HttpRequestException or JsonException or OperationCanceledException){}
        Raise();
    }

    async Task ExecuteAsync(SharedJob job,TransferTarget transfer,SharedFolderClient shared,FileReceiveClient offers,CancellationToken session)
    {
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(session);
        current=cancel;currentDone=new(TaskCreationOptions.RunContinuationsAsynchronously);job.Running=true;job.Done=0;Raise();
        var progress=new Progress<TransferProgress>(p=>{job.Done=p.Sent;job.Total=p.Total;Raise(true);});
        try
        {
            switch(job.Kind)
            {
                case SharedJobKind.Send:await SendAsync(job,transfer,progress,cancel.Token);break;
                case SharedJobKind.Receive:
                {
                    job.Text="Copying from your Mac";Raise();
                    string saved=await shared.DownloadAsync(job.MacItem!,LocalRoot,progress,cancel.Token);
                    memory.Mac.Add(job.MacItem!.Name);memory.Pc.Add(saved);recent[saved]=("from-mac",DateTime.UtcNow);
                    break;
                }
                case SharedJobKind.Offer:
                {
                    job.Text="Copying from your Mac";Raise();
                    var offer=job.Offer!;string local=SharedFolderPlan.LocalName(offer.Name);string saved="";
                    Directory.CreateDirectory(LocalRoot);
                    for(int index=1;index<=10000&&saved.Length==0;index++)
                    {
                        string candidate=SharedFolderPlan.Numbered(local,index,false),path=Path.Combine(LocalRoot,candidate);
                        if(!File.Exists(path)&&!Directory.Exists(path))saved=candidate;
                    }
                    memory.Pc.Add(saved);
                    await offers.ReceiveAsync(offer,Path.Combine(LocalRoot,saved),progress,cancel.Token);
                    recent[saved]=("from-mac",DateTime.UtcNow);
                    break;
                }
            }
            jobs.Remove(job);Save();
        }
        catch(OperationCanceledException)
        {
            if(session.IsCancellationRequested&&!job.Automatic&&job.Kind==SharedJobKind.Send){job.Text="Waiting for your Mac";job.Done=0;}
            else jobs.Remove(job);
        }
        catch(TransferBusyException){job.Text="Your Mac is finishing another transfer";job.RetryAfter=DateTime.UtcNow.AddSeconds(3);}
        catch(Exception e)when(e is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException or JsonException or ArgumentException)
        {
            job.Failed=true;
            job.Text=e is IOException or InvalidDataException?e.Message:e is HttpRequestException?"Your Mac didn't respond. Check the connection, then retry.":"This item can't be read. Check that it still exists, then retry.";
            if(job.SkipLocalCopy)ShowBarBanner(job.Text,10);
        }
        finally{job.Running=false;current=null;currentDone.TrySetResult();Raise();}
    }

    async Task SendAsync(SharedJob job,TransferTarget transfer,IProgress<TransferProgress> progress,CancellationToken token)
    {
        string source=job.Source!;
        bool inside=string.Equals(Path.GetDirectoryName(source),Path.TrimEndingDirectorySeparator(Path.GetFullPath(LocalRoot)),StringComparison.OrdinalIgnoreCase);
        job.Text=job.Folder?"Packing folder":job.Action=="after-effects"?"Sending to After Effects":"Sending to your Mac";Raise();
        using var package=job.Folder?await FileTransferPackage.CreateFolderAsync(source,null,token):FileTransferPackage.CreateFile(source);
        job.Text=job.Action=="after-effects"?"Sending to After Effects":"Sending to your Mac";job.Total=package.Length;Raise();
        var receipt=await new FileTransferClient(transfer).SendAsync(package,progress,token,reveal:job.Action==null&&RevealOnSend,action:job.Action,game:job.Game,batch:job.Batch);
        memory.Mac.Add(receipt.Name);
        if(job.SkipLocalCopy)
        {
            if(inside)memory.Pc.Add(job.Name);
            recent[receipt.Name]=("to-mac",DateTime.UtcNow);
            if(job.Action=="after-effects")ShowBarBanner(job.Game==null?$"Sent {job.Name} to After Effects":$"Sent {job.Name} to After Effects · copying clips to {job.Game}");
            if(job.Batch!=null)
            {
                sentInBatch[job.Batch]=sentInBatch.GetValueOrDefault(job.Batch)+1;
                // The last item of the drop: ask the Mac how copying into the game folder went.
                if(!jobs.Any(j=>j!=job&&j.Batch==job.Batch&&!j.Failed))
                {
                    int sent=sentInBatch[job.Batch];sentInBatch.Remove(job.Batch);
                    _=ReportClipBatchAsync(transfer,job.Batch,job.Game!,sent);
                }
            }
            return;
        }
        if(inside){memory.Pc.Add(job.Name);recent[job.Name]=("to-mac",DateTime.UtcNow);return;}
        job.Text="Adding to this PC's folder";Raise();
        try
        {
            string saved=await Task.Run(()=>SharedFolderFiles.CopyIn(source,LocalRoot,token),token);
            memory.Pc.Add(saved);recent[saved]=("to-mac",DateTime.UtcNow);
        }
        // The Mac already has it; a failed local copy must not send it again on retry.
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){Note($"{job.Name} is on your Mac, but it couldn't be copied into this PC's folder.");}
    }

    readonly Dictionary<string,int> sentInBatch=new(StringComparer.Ordinal);

    // The Mac imports each clip, then copies it into the game folder. That can take a
    // while for large files, so this waits up to ten minutes for the drop to finish there.
    async Task ReportClipBatchAsync(TransferTarget transfer,string batch,string game,int sent)
    {
        try
        {
            using var client=new SharedFolderClient(transfer);
            var deadline=DateTime.UtcNow.AddMinutes(10);
            while(DateTime.UtcNow<deadline&&!transfer.SessionEnded.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2),transfer.SessionEnded);
                var status=await client.BatchAsync(batch,CancellationToken.None);
                if(!status.Known){ShowBarBanner($"Sent to After Effects, but your Mac did not report copying the clips to {game}.",10);return;}
                if(status.Finished<Math.Min(sent,status.Received))continue;
                var result=status.Result??new ClipCopyResult(game,0,0,0,Array.Empty<string>());
                string summary=ClipGames.Summary(result);
                if(result.Errors.Count>0){Note(summary+": "+result.Errors[0]);ShowBarBanner(summary,12);}
                else ShowBarBanner(summary,8);
                return;
            }
        }
        catch(IOException e){ShowBarBanner(e.Message,10);}
        catch(Exception e)when(e is HttpRequestException or OperationCanceledException){}
    }

    public async Task<(IReadOnlyList<ClipGameInfo>? Games,string? Error)> ListGamesAsync()
    {
        if(target is not TransferTarget transfer)return (null,"Connect to your Mac first.");
        try
        {
            using var client=new SharedFolderClient(transfer);
            var games=await client.ListGamesAsync(CancellationToken.None);
            RememberGames(games);
            return (games,null);
        }
        catch(Exception e)when(e is IOException or HttpRequestException or OperationCanceledException)
        {return (null,e is IOException?e.Message:"Your Mac didn't respond. Check the connection and try again.");}
    }
    public async Task<(ClipGameInfo? Game,bool Created,string? Error)> EnsureGameAsync(string name)
    {
        if(target is not TransferTarget transfer)return (null,false,"Connect to your Mac first.");
        try{using var client=new SharedFolderClient(transfer);var (game,created)=await client.EnsureGameAsync(name,CancellationToken.None);return (game,created,null);}
        catch(Exception e)when(e is IOException or HttpRequestException or OperationCanceledException)
        {return (null,false,e is IOException?e.Message:"Your Mac didn't respond. Check the connection and try again.");}
    }
    public async Task<(ClipLibraryScan? Scan,string? Error)> ClipLibraryAsync(string? game)
    {
        if(target is not TransferTarget transfer)return (null,"Connect to your Mac first.");
        try
        {
            using var client=new SharedFolderClient(transfer);
            var scan=await client.ClipLibraryAsync(game,CancellationToken.None);
            RememberGames(scan.Games);
            return (scan,null);
        }
        catch(Exception e)when(e is IOException or HttpRequestException or OperationCanceledException)
        {return (null,e is IOException?e.Message:"Your Mac didn't respond. Check the connection and try again.");}
    }
    public async Task<(ClipCopyResult? Result,string? Error)> CopyClipsAsync(string game,IReadOnlyList<string> paths)
    {
        if(target is not TransferTarget transfer)return (null,"Connect to your Mac first.");
        try{using var client=new SharedFolderClient(transfer);return (await client.CopyClipsAsync(game,paths,CancellationToken.None),null);}
        catch(Exception e)when(e is IOException or HttpRequestException or OperationCanceledException)
        {return (null,e is IOException?e.Message:"Your Mac didn't respond. Check the connection and try again.");}
    }
    public async Task<string?> RevealGameAsync(string? game)
    {
        if(target is not TransferTarget transfer)return "Connect to your Mac first.";
        try{using var client=new SharedFolderClient(transfer);await client.RevealGameAsync(game,CancellationToken.None);return null;}
        catch(Exception e)when(e is IOException or HttpRequestException or OperationCanceledException)
        {return e is IOException?e.Message:"Your Mac didn't respond. Check the connection and try again.";}
    }

    public void Dispose(){disposed=true;Detach();}
}
