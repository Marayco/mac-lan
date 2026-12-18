using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MacDow.Core;

namespace MacDow.Windows;

internal sealed record AfterEffectsBundleReceipt(string BundleName,string BundleDir,string ProjectFile,int CopiedClips,IReadOnlyList<string> Missing);
internal sealed record AfterEffectsProjectItem(string Name,string Path,string Folder,long Bytes,DateTimeOffset Modified,bool Active,bool Bundled,string BundlePath);
internal sealed record AfterEffectsScanResult(IReadOnlyList<AfterEffectsProjectItem> Projects,string ActiveProject,bool AeRunning,int AeInstances);

// Reads the Mac's Desktop/mac-lan folder over the paired, certificate-pinned transfer
// connection. Requests carry top-level item names only, never paths.
internal sealed partial class SharedFolderClient : IDisposable
{
    readonly TransferTarget target;
    readonly HttpClient client;
    public SharedFolderClient(TransferTarget target)
    {
        _=new FileTransferClient(target); // Same endpoint and capability validation as uploads.
        this.target=target;
        var handler=new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.None};
        byte[] expected=Convert.FromHexString(target.Fingerprint);
        handler.ServerCertificateCustomValidationCallback=(_,certificate,_,_)=>certificate!=null&&CryptographicOperations.FixedTimeEquals(SHA256.HashData(certificate.RawData),expected);
        client=new HttpClient(handler){Timeout=Timeout.InfiniteTimeSpan};
    }
    static string Encode(string name)=>Convert.ToBase64String(Encoding.UTF8.GetBytes(name)).TrimEnd('=').Replace('+','-').Replace('/','_');
    HttpRequestMessage Request(HttpMethod method,string path,string? name)
    {
        string query=name==null?"":"?name="+Encode(name);
        var request=new HttpRequestMessage(method,new Uri(target.Endpoint,path+query)){Version=HttpVersion.Version11,VersionPolicy=HttpVersionPolicy.RequestVersionExact};
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",target.Token);
        return request;
    }
    // A Mac app without the shared folder answers its paths with a plain-text refusal.
    static bool OlderMac(HttpResponseMessage response)=>response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden&&response.Content.Headers.ContentType?.MediaType!="application/json";
    static async Task<string> Problem(HttpResponseMessage response,CancellationToken token)
    {
        try
        {
            string text=await response.Content.ReadAsStringAsync(token);
            if(text.Length<=4096){using var json=JsonDocument.Parse(text);if(json.RootElement.TryGetProperty("message",out var message)&&message.ValueKind==JsonValueKind.String)return message.GetString()!;}
        }
        catch(Exception e)when(e is JsonException or HttpRequestException){}
        return "Your Mac could not open its shared folder.";
    }

    // Null means the Mac app predates the shared folder.
    public async Task<IReadOnlyList<SharedItem>?> ListAsync(CancellationToken token)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,target.SessionEnded);linked.CancelAfter(TimeSpan.FromSeconds(15));
        using var request=Request(HttpMethod.Get,"/shared",null);
        using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,linked.Token);
        if(OlderMac(response))return null;
        if(!response.IsSuccessStatusCode)throw new IOException(await Problem(response,linked.Token));
        byte[] data=await response.Content.ReadAsByteArrayAsync(linked.Token);
        if(data.Length>2*1024*1024)throw new IOException("Your Mac returned an invalid shared folder listing.");
        return ParseListing(data);
    }
    internal static IReadOnlyList<SharedItem> ParseListing(byte[] data)
    {
        try
        {
            using var json=JsonDocument.Parse(data);var items=new List<SharedItem>();
            if(!json.RootElement.TryGetProperty("entries",out var entries)||entries.ValueKind==JsonValueKind.Null)return items;
            if(entries.ValueKind!=JsonValueKind.Array||entries.GetArrayLength()>2000)throw new IOException("Your Mac returned an invalid shared folder listing.");
            foreach(var entry in entries.EnumerateArray())
            {
                string name=entry.GetProperty("name").GetString()??"";FileTransferPackage.ValidateName(name);
                long bytes=entry.TryGetProperty("bytes",out var size)?size.GetInt64():0;
                bool folder=entry.TryGetProperty("folder",out var kind)&&kind.ValueKind==JsonValueKind.True;
                var modified=entry.TryGetProperty("modified",out var date)&&date.TryGetDateTimeOffset(out var when)?when:DateTimeOffset.MinValue;
                if(bytes<0)throw new IOException("Your Mac returned an invalid shared folder listing.");
                items.Add(new(name,bytes,modified,folder));
            }
            return items;
        }
        catch(Exception e)when(e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or InvalidDataException)
        {throw new IOException("Your Mac returned an invalid shared folder listing.",e);}
    }

    // Shows an item in Finder, or opens the folder itself when name is null.
    public async Task RevealAsync(string? name,CancellationToken token)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,target.SessionEnded);linked.CancelAfter(TimeSpan.FromSeconds(10));
        using var request=Request(HttpMethod.Post,"/shared/reveal",name);
        using var response=await client.SendAsync(request,linked.Token);
        if(OlderMac(response))throw new IOException("Update mac-lan on your Mac to open its shared folder from here.");
        if(!response.IsSuccessStatusCode)throw new IOException(await Problem(response,linked.Token));
    }

    // Launches or focuses Adobe After Effects on the paired Mac (after swiftly closing heavy background apps).
    public async Task<(string App,IReadOnlyList<string> Closed)> OpenAfterEffectsAsync(CancellationToken token)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,target.SessionEnded);linked.CancelAfter(TimeSpan.FromSeconds(20));
        using var request=Request(HttpMethod.Post,"/app/after-effects",null);
        using var response=await client.SendAsync(request,linked.Token);
        if(OlderMac(response))throw new IOException("Update mac-lan on your Mac to open After Effects from here.");
        if(!response.IsSuccessStatusCode)throw new IOException(await Problem(response,linked.Token));
        string appName="Adobe After Effects";
        var closed=new List<string>();
        try
        {
            using var json=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(linked.Token));
            if(json.RootElement.TryGetProperty("app",out var app)&&app.ValueKind==JsonValueKind.String&&app.GetString() is {Length:>0} name)appName=name;
            if(json.RootElement.TryGetProperty("closed",out var list)&&list.ValueKind==JsonValueKind.Array)
                foreach(var entry in list.EnumerateArray())
                    if(entry.GetString() is {Length:>0} item)closed.Add(item);
        }
        catch(JsonException){}
        return (appName,closed);
    }

    // Scans the MacBook for .aep/.aet/.aepx projects across Desktop, Documents, Movies and Downloads.
    public async Task<AfterEffectsScanResult> ListAfterEffectsProjectsAsync(CancellationToken token)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,target.SessionEnded);linked.CancelAfter(TimeSpan.FromSeconds(30));
        using var request=Request(HttpMethod.Get,"/app/after-effects/projects",null);
        using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,linked.Token);
        if(OlderMac(response))throw new IOException("Update mac-lan on your Mac to scan After Effects projects.");
        if(!response.IsSuccessStatusCode)throw new IOException(await Problem(response,linked.Token));
        byte[] data=await response.Content.ReadAsByteArrayAsync(linked.Token);
        return ParseAfterEffectsScan(data);
    }

    internal static IReadOnlyList<AfterEffectsProjectItem> ParseAfterEffectsProjects(byte[] data)=>ParseAfterEffectsScan(data).Projects;

    internal static AfterEffectsScanResult ParseAfterEffectsScan(byte[] data)
    {
        try
        {
            using var json=JsonDocument.Parse(data);var root=json.RootElement;var items=new List<AfterEffectsProjectItem>();
            string activeProject=root.TryGetProperty("activeProject",out var ap)&&ap.ValueKind==JsonValueKind.String?ap.GetString()??"":"";
            bool aeRunning=root.TryGetProperty("aeRunning",out var ar)&&ar.ValueKind==JsonValueKind.True;
            int aeInstances=root.TryGetProperty("aeInstances",out var ai)&&ai.ValueKind==JsonValueKind.Number?ai.GetInt32():(aeRunning?1:0);
            if(!root.TryGetProperty("projects",out var list)||list.ValueKind==JsonValueKind.Null)return new(items,activeProject,aeRunning,aeInstances);
            if(list.ValueKind!=JsonValueKind.Array)throw new IOException("Your Mac returned an invalid After Effects project list.");
            foreach(var entry in list.EnumerateArray())
            {
                string name=entry.TryGetProperty("name",out var n)&&n.ValueKind==JsonValueKind.String?n.GetString()??"":"";
                string path=entry.TryGetProperty("path",out var p)&&p.ValueKind==JsonValueKind.String?p.GetString()??"":"";
                if(name.Length==0||path.Length==0)continue;
                string folder=entry.TryGetProperty("folder",out var f)&&f.ValueKind==JsonValueKind.String?f.GetString()??"":"";
                long bytes=entry.TryGetProperty("bytes",out var b)&&b.ValueKind==JsonValueKind.Number?b.GetInt64():0;
                var modified=entry.TryGetProperty("modified",out var m)&&m.TryGetDateTimeOffset(out var dt)?dt:DateTimeOffset.MinValue;
                bool active=entry.TryGetProperty("active",out var a)&&a.ValueKind==JsonValueKind.True;
                bool bundled=entry.TryGetProperty("bundled",out var bd)&&bd.ValueKind==JsonValueKind.True;
                string bundlePath=entry.TryGetProperty("bundlePath",out var bp)&&bp.ValueKind==JsonValueKind.String?bp.GetString()??"":"";
                items.Add(new(name,path,folder,Math.Max(0,bytes),modified,active,bundled,bundlePath));
            }
            return new(items,activeProject,aeRunning,aeInstances);
        }
        catch(Exception e)when(e is JsonException or InvalidOperationException or FormatException)
        {throw new IOException("Your Mac returned an invalid After Effects project list.",e);}
    }

    // Creates a fresh After Effects project on the paired Mac (with swift Mac cleanup and optional named folder + Footage/).
    public async Task<(string App,string ProjectPath,IReadOnlyList<string> Closed)> CreateNewAfterEffectsProjectAsync(string? name,bool closeCurrent,CancellationToken token)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,target.SessionEnded);linked.CancelAfter(TimeSpan.FromSeconds(45));
        using var request=Request(HttpMethod.Post,"/app/after-effects/new-project",null);
        request.Content=new StringContent(JsonSerializer.Serialize(new{name=name??"",closeCurrent}),Encoding.UTF8,"application/json");
        using var response=await client.SendAsync(request,linked.Token);
        if(OlderMac(response))throw new IOException("Update mac-lan on your Mac to start new projects from here.");
        if(!response.IsSuccessStatusCode)throw new IOException(await Problem(response,linked.Token));
        string appName="Adobe After Effects",projectPath="";var closed=new List<string>();
        try
        {
            using var json=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(linked.Token));
            if(json.RootElement.TryGetProperty("app",out var app)&&app.ValueKind==JsonValueKind.String&&app.GetString() is {Length:>0} a)appName=a;
            if(json.RootElement.TryGetProperty("projectPath",out var pp)&&pp.ValueKind==JsonValueKind.String)projectPath=pp.GetString()??"";
            if(json.RootElement.TryGetProperty("closed",out var list)&&list.ValueKind==JsonValueKind.Array)
                foreach(var entry in list.EnumerateArray())
                    if(entry.GetString() is {Length:>0} item)closed.Add(item);
        }
        catch(JsonException){}
        return (appName,projectPath,closed);
    }

    // Launches or focuses a specific .aep project on the paired Mac (with swift Mac cleanup).
    public async Task<(string App,IReadOnlyList<string> Closed)> OpenAfterEffectsProjectAsync(string projectPath,bool closeCurrent,CancellationToken token)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,target.SessionEnded);linked.CancelAfter(TimeSpan.FromSeconds(45));
        using var request=Request(HttpMethod.Post,"/app/after-effects/open-project",null);
        request.Content=new StringContent(JsonSerializer.Serialize(new{projectPath,closeCurrent}),Encoding.UTF8,"application/json");
        using var response=await client.SendAsync(request,linked.Token);
        if(OlderMac(response))throw new IOException("Update mac-lan on your Mac to open projects from here.");
        if(!response.IsSuccessStatusCode)throw new IOException(await Problem(response,linked.Token));
        string appName="Adobe After Effects";var closed=new List<string>();
        try
        {
            using var json=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(linked.Token));
            if(json.RootElement.TryGetProperty("app",out var app)&&app.ValueKind==JsonValueKind.String&&app.GetString() is {Length:>0} name)appName=name;
            if(json.RootElement.TryGetProperty("closed",out var list)&&list.ValueKind==JsonValueKind.Array)
                foreach(var entry in list.EnumerateArray())
                    if(entry.GetString() is {Length:>0} item)closed.Add(item);
        }
        catch(JsonException){}
        return (appName,closed);
    }

    // Reveals a project or bundle folder in Finder on the Mac (or opens Desktop/AE Drive Bundles when path is empty).
    public async Task RevealAfterEffectsPathAsync(string? path,CancellationToken token)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,target.SessionEnded);linked.CancelAfter(TimeSpan.FromSeconds(10));
        using var request=Request(HttpMethod.Post,"/app/after-effects/reveal",null);
        request.Content=new StringContent(JsonSerializer.Serialize(new{path=path??""}),Encoding.UTF8,"application/json");
        using var response=await client.SendAsync(request,linked.Token);
        if(OlderMac(response))throw new IOException("Update mac-lan on your Mac to reveal bundles from here.");
        if(!response.IsSuccessStatusCode)throw new IOException(await Problem(response,linked.Token));
    }

    // Collects the active (or specified) After Effects project file and all referenced clips into one folder on the Mac.
    public async Task<AfterEffectsBundleReceipt> BundleAfterEffectsAsync(string? projectPath,string destination,CancellationToken token)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,target.SessionEnded);linked.CancelAfter(TimeSpan.FromMinutes(10));
        using var request=Request(HttpMethod.Post,"/app/after-effects/bundle",null);
        request.Content=new StringContent(JsonSerializer.Serialize(new{projectPath=projectPath??"",destination=string.IsNullOrEmpty(destination)?"drive":destination}),Encoding.UTF8,"application/json");
        using var response=await client.SendAsync(request,linked.Token);
        if(OlderMac(response))throw new IOException("Update mac-lan on your Mac to bundle After Effects projects.");
        if(!response.IsSuccessStatusCode)throw new IOException(await Problem(response,linked.Token));
        byte[] data=await response.Content.ReadAsByteArrayAsync(linked.Token);
        return ParseBundleReceipt(data);
    }

    internal static AfterEffectsBundleReceipt ParseBundleReceipt(byte[] data)
    {
        try
        {
            using var json=JsonDocument.Parse(data);var root=json.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("ok",out var ok)||ok.ValueKind!=JsonValueKind.True)
                throw new IOException("Your Mac returned an invalid project bundle response.");
            string bundleName=root.TryGetProperty("bundleName",out var bn)&&bn.ValueKind==JsonValueKind.String?bn.GetString()??"":"Project Bundle";
            string bundleDir=root.TryGetProperty("bundleDir",out var bd)&&bd.ValueKind==JsonValueKind.String?bd.GetString()??"":"";
            string projectFile=root.TryGetProperty("projectFile",out var pf)&&pf.ValueKind==JsonValueKind.String?pf.GetString()??"":"";
            int copied=root.TryGetProperty("copiedClips",out var cc)&&cc.ValueKind==JsonValueKind.Number?cc.GetInt32():0;
            var missing=new List<string>();
            if(root.TryGetProperty("missing",out var miss)&&miss.ValueKind==JsonValueKind.Array)
                foreach(var entry in miss.EnumerateArray())
                    if(entry.GetString() is {Length:>0} name)missing.Add(name);
            return new(bundleName,bundleDir,projectFile,copied,missing);
        }
        catch(Exception e)when(e is JsonException or InvalidOperationException or FormatException)
        {throw new IOException("Your Mac returned an invalid project bundle response.",e);}
    }

    // Copies one Mac item into root and returns the name it was saved under. Nothing appears
    // under its final name until the whole item has arrived.
    public async Task<string> DownloadAsync(SharedItem item,string root,IProgress<TransferProgress>? progress,CancellationToken token)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,target.SessionEnded);
        using var request=Request(HttpMethod.Get,"/shared/item",item.Name);
        using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,linked.Token);
        if(!response.IsSuccessStatusCode)throw new IOException(await Problem(response,linked.Token));
        string kind=response.Headers.TryGetValues("X-MacDow-Kind",out var values)?values.FirstOrDefault()??"":"";
        string local=SharedFolderPlan.LocalName(item.Name);
        Directory.CreateDirectory(root);
        if(kind=="file")
        {
            long length=response.Content.Headers.ContentLength??-1;
            if(length<0||length>FileTransferPackage.MaxBytes)throw new IOException("Your Mac sent an invalid file.");
            string staging=Path.Combine(root,".mac-lan-"+Guid.NewGuid().ToString("N")+".partial");
            try
            {
                await using(var input=await response.Content.ReadAsStreamAsync(linked.Token))
                await using(var output=new FileStream(staging,FileMode.CreateNew,FileAccess.Write,FileShare.None,256*1024,FileOptions.Asynchronous|FileOptions.SequentialScan))
                {
                    long received=await CopyAsync(input,output,length,length,progress,linked.Token);
                    if(received!=length)throw new IOException("The file from your Mac was incomplete. It will be tried again.");
                    await output.FlushAsync(linked.Token);
                }
                File.SetLastWriteTimeUtc(staging,item.Modified>DateTimeOffset.MinValue?item.Modified.UtcDateTime:DateTime.UtcNow);
                return SharedFolderFiles.Publish(staging,root,local,false);
            }
            finally{SharedFolderFiles.TryDelete(staging);}
        }
        if(kind!="folder")throw new IOException("Update mac-lan on your Mac to copy this item.");
        string archive=Path.Combine(Path.GetTempPath(),"mac-lan-"+Guid.NewGuid().ToString("N")+".zip");
        string folder=Path.Combine(root,".mac-lan-"+Guid.NewGuid().ToString("N")+".partial");
        try
        {
            await using(var input=await response.Content.ReadAsStreamAsync(linked.Token))
            await using(var output=new FileStream(archive,FileMode.CreateNew,FileAccess.Write,FileShare.None,256*1024,FileOptions.Asynchronous|FileOptions.SequentialScan))
                await CopyAsync(input,output,FileTransferPackage.MaxBytes+64L*1024*1024,item.Bytes,progress,linked.Token);
            await Task.Run(()=>SharedFolderFiles.Extract(archive,folder,linked.Token),linked.Token);
            return SharedFolderFiles.Publish(folder,root,local,true);
        }
        finally{SharedFolderFiles.TryDelete(archive);SharedFolderFiles.TryDelete(folder);}
    }
    static async Task<long> CopyAsync(Stream input,Stream output,long limit,long expected,IProgress<TransferProgress>? progress,CancellationToken token)
    {
        byte[] buffer=new byte[256*1024];long received=0,reported=0;
        while(true)
        {
            int count=await input.ReadAsync(buffer,token);if(count==0)break;
            if(count>limit-received)throw new IOException("The item from your Mac is larger than expected.");
            await output.WriteAsync(buffer.AsMemory(0,count),token);received+=count;
            if(received-reported>=1024*1024){reported=received;progress?.Report(new(Math.Min(received,Math.Max(expected,received)),Math.Max(expected,received)));}
        }
        progress?.Report(new(received,Math.Max(expected,received)));
        return received;
    }
    public void Dispose()=>client.Dispose();
}

internal static class SharedFolderFiles
{
    public static void TryDelete(string path)
    {
        try{if(File.Exists(path))File.Delete(path);else if(Directory.Exists(path))Directory.Delete(path,true);}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
    }

    // Moves a finished staging file or folder to its visible name without replacing anything.
    public static string Publish(string staging,string root,string name,bool folder)
    {
        for(int index=1;index<=10000;index++)
        {
            string candidate=SharedFolderPlan.Numbered(name,index,folder),destination=Path.Combine(root,candidate);
            if(File.Exists(destination)||Directory.Exists(destination))continue;
            try
            {
                if(folder)Directory.Move(staging,destination);else File.Move(staging,destination,false);
                return candidate;
            }
            catch(IOException)when(File.Exists(destination)||Directory.Exists(destination)){}
        }
        throw new IOException("Too many items with this name are already in the shared folder.");
    }

    // Extracts a folder from the Mac. Every entry name is checked and made valid for Windows,
    // and nothing can be written outside destination.
    public static void Extract(string archive,string destination,CancellationToken token)
    {
        using var zip=ZipFile.OpenRead(archive);
        if(zip.Entries.Count>10000)throw new IOException("This folder has more than 10,000 items.");
        string root=Path.GetFullPath(destination)+Path.DirectorySeparatorChar;
        Directory.CreateDirectory(destination);
        long total=0;
        foreach(var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            var parts=entry.FullName.Split('/',StringSplitOptions.RemoveEmptyEntries);
            if(parts.Length==0)continue;
            if(parts.Length>32||parts.Any(p=>p is "." or ".."||p.Contains('\\')))throw new IOException("The folder from your Mac contains an invalid item name.");
            string path=Path.GetFullPath(Path.Combine(destination,Path.Combine(parts.Select(SharedFolderPlan.LocalName).ToArray())));
            if(!path.StartsWith(root,StringComparison.OrdinalIgnoreCase))throw new IOException("The folder from your Mac contains an invalid item name.");
            if(entry.FullName.EndsWith('/')){Directory.CreateDirectory(path);continue;}
            if((total+=entry.Length)>FileTransferPackage.MaxBytes)throw new IOException("The folder from your Mac is larger than 100 GB.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if(File.Exists(path)||Directory.Exists(path))continue; // Two Mac names that map to one Windows name keep the first.
            using var input=entry.Open();
            using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,256*1024);
            byte[] buffer=new byte[256*1024];long written=0;int count;
            while((count=input.Read(buffer,0,buffer.Length))>0)
            {
                token.ThrowIfCancellationRequested();
                if(count>entry.Length-written)throw new IOException("The folder from your Mac changed while it was copied.");
                output.Write(buffer,0,count);written+=count;
            }
            if(written!=entry.Length)throw new IOException("The folder from your Mac was incomplete.");
            output.Close();
            try{File.SetLastWriteTime(path,entry.LastWriteTime.DateTime);}catch(ArgumentOutOfRangeException){}
        }
    }

    // Copies a file or folder from elsewhere on this PC into the shared folder.
    public static string CopyIn(string source,string root,CancellationToken token)
    {
        source=Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        bool folder=Directory.Exists(source);string name=Path.GetFileName(source);
        string staging=Path.Combine(root,".mac-lan-"+Guid.NewGuid().ToString("N")+".partial");
        try
        {
            Directory.CreateDirectory(root);
            if(!folder)File.Copy(source,staging,false);
            else CopyFolder(source,staging,0,token);
            return Publish(staging,root,name,folder);
        }
        finally{TryDelete(staging);}
    }
    static void CopyFolder(string source,string destination,int depth,CancellationToken token)
    {
        if(depth>32)throw new IOException("This folder has more than 32 levels.");
        Directory.CreateDirectory(destination);
        foreach(string child in Directory.EnumerateFileSystemEntries(source))
        {
            token.ThrowIfCancellationRequested();
            var attributes=File.GetAttributes(child);
            if((attributes&FileAttributes.ReparsePoint)!=0)continue;
            string target=Path.Combine(destination,Path.GetFileName(child));
            if((attributes&FileAttributes.Directory)!=0)CopyFolder(child,target,depth+1,token);
            else File.Copy(child,target,false);
        }
    }

    // Lists the top level of the PC's shared folder. Folder sizes and dates cover their contents,
    // so a folder that is still being filled is not sent early.
    public static IReadOnlyList<SharedItem> List(string root)
    {
        Directory.CreateDirectory(root);
        var items=new List<SharedItem>();
        foreach(string path in Directory.EnumerateFileSystemEntries(root))
        {
            try
            {
                var info=new FileInfo(path);var attributes=info.Attributes;
                if((attributes&FileAttributes.ReparsePoint)!=0)continue;
                if((attributes&FileAttributes.Directory)!=0)
                {
                    long bytes=0;var newest=info.LastWriteTimeUtc;int count=0;
                    foreach(var child in new DirectoryInfo(path).EnumerateFileSystemInfos("*",new EnumerationOptions{RecurseSubdirectories=true,IgnoreInaccessible=true,AttributesToSkip=FileAttributes.ReparsePoint}))
                    {
                        if(++count>10000)break;
                        if(child.LastWriteTimeUtc>newest)newest=child.LastWriteTimeUtc;
                        if(child is FileInfo file)bytes+=file.Length;
                    }
                    items.Add(new(info.Name,bytes,new DateTimeOffset(newest,TimeSpan.Zero),true));
                }
                else items.Add(new(info.Name,info.Length,new DateTimeOffset(info.LastWriteTimeUtc,TimeSpan.Zero),false));
            }
            catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
            if(items.Count>=2000)break;
        }
        return items;
    }
}
