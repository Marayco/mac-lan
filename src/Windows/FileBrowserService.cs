using System.IO;
using System.Text;
using System.Text.Json;

namespace MacDow.Windows;

internal sealed record BrowserEntry(string Name,string Path,bool Folder,long Bytes,DateTimeOffset? Modified);
internal sealed record BrowserListing(string Path,IReadOnlyList<BrowserEntry> Entries,bool More=false);
internal sealed record BrowserCopyProgress(int Completed,int Total,string Name,long BytesDone,long BytesTotal);

// Uses the same authenticated, permission-checked helper operations as Terminal.
// It never runs a shell command or changes access settings.
internal sealed class FileBrowserService(Func<Dictionary<string,object?>,int,Task<JsonElement>> call)
{
    public static string ParentMac(string path)
    {
        ValidateMacPath(path);path=path.TrimEnd('/');
        if(path.Length==0)return "/";
        if(path=="~")return "~";
        int slash=path.LastIndexOf('/');return slash<=0?"/":path[..slash];
    }
    public static string JoinMac(string directory,string name)
    {
        ValidateMacPath(directory);ValidateName(name,false);
        string joined=directory.TrimEnd('/')+"/"+name;ValidateMacPath(joined);return joined;
    }
    public async Task<BrowserListing> ListMacAsync(string path,CancellationToken token)
    {
        ValidateMacPath(path);token.ThrowIfCancellationRequested();
        var reply=await call(new(){["op"]="dir",["path"]=path},0).WaitAsync(token);
        try
        {
            string canonical=RequiredText(reply,"path");ValidateMacPath(canonical);
            var entries=new List<BrowserEntry>();
            if(reply.TryGetProperty("entries",out var array)&&array.ValueKind!=JsonValueKind.Null)
            {
                if(array.ValueKind!=JsonValueKind.Array||array.GetArrayLength()>2000)throw new IOException("The Mac returned an invalid folder listing.");
                var names=new HashSet<string>(StringComparer.Ordinal);
                foreach(var item in array.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();string name=RequiredText(item,"name");ValidateName(name,false);
                    if(!names.Add(name))throw new IOException("The Mac returned duplicate folder entries.");
                    long bytes=0;
                    if(item.TryGetProperty("size",out var size)&&(!size.TryGetInt64(out bytes)||bytes<0))throw new IOException("The Mac returned an invalid file size.");
                    DateTimeOffset? modified=DateTimeOffset.TryParse(Text(item,"modified"),out var date)?date:null;
                    entries.Add(new(name,JoinMac(canonical,name),Flag(item,"folder"),bytes,modified));
                }
            }
            return new(canonical,Sort(entries),Flag(reply,"more"));
        }
        catch(Exception e)when(e is JsonException or InvalidOperationException or KeyNotFoundException)
        {throw new IOException("The Mac returned an invalid folder listing. Reconnect or update mac-lan on the Mac.",e);}
    }
    public static Task<BrowserListing> ListLocalAsync(string path,CancellationToken token)=>Task.Run(()=>
    {
        token.ThrowIfCancellationRequested();string directory=System.IO.Path.GetFullPath(path);
        if(!Directory.Exists(directory))throw new DirectoryNotFoundException("That folder is not available on this PC.");
        var entries=new List<BrowserEntry>();
        foreach(string entryPath in Directory.EnumerateFileSystemEntries(directory))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var info=new FileInfo(entryPath);var attributes=info.Attributes;
                // Links cannot be copied by the transfer protocol; do not offer them as selections.
                if((attributes&FileAttributes.ReparsePoint)!=0)continue;
                bool folder=(attributes&FileAttributes.Directory)!=0;
                entries.Add(new(info.Name,info.FullName,folder,folder?0:info.Length,info.LastWriteTimeUtc));
            }
            catch(Exception e)when(e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException){/* Entry changed or is private; the rest of the folder remains useful. */}
        }
        return new BrowserListing(directory,Sort(entries));
    },token);

    public async Task<int> CopyAsync(bool toMac,IReadOnlyList<BrowserEntry> entries,string destination,IProgress<BrowserCopyProgress>? progress,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();if(entries.Count==0)return 0;
        if(entries.Count>1000)throw new IOException("Select up to 1,000 files or folders at once.");
        int completed=0;
        try
        {
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var entry in entries)
            {
                ValidateName(entry.Name,!toMac);
                if(!names.Add(entry.Name))throw new IOException("Two selected items have the same destination name. Copy them separately.");
                if(!toMac)
                {
                    ValidateMacPath(entry.Path);
                    if(!entry.Path.EndsWith("/"+entry.Name,StringComparison.Ordinal))throw new IOException("The Mac returned an invalid source path.");
                }
            }
            string targetDirectory=destination;
            if(toMac)
            {
                await Task.Run(()=>
                {
                    foreach(var entry in entries)
                    {
                        token.ThrowIfCancellationRequested();string source=System.IO.Path.GetFullPath(entry.Path);
                        if(!string.Equals(System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(source)),entry.Name,StringComparison.OrdinalIgnoreCase))throw new IOException("The selected source changed. Refresh the folder and select it again.");
                        ValidateLocalPath(source);var attributes=File.GetAttributes(source);
                        if(((attributes&FileAttributes.Directory)!=0)!=entry.Folder)throw new IOException("The selected source changed. Refresh the folder and select it again.");
                    }
                },token);
                var listing=await ListMacAsync(destination,token);targetDirectory=listing.Path;
                if(listing.More)throw new IOException("This Mac folder has more than 2,000 entries. Choose a smaller destination folder so existing names can be checked.");
                foreach(var entry in entries)
                    if(listing.Entries.Any(existing=>string.Equals(existing.Name,entry.Name,StringComparison.OrdinalIgnoreCase)))throw new IOException(entry.Name+" already exists on the Mac. Choose a different folder; existing files and folders are not replaced or merged.");
            }
            else
            {
                targetDirectory=System.IO.Path.GetFullPath(destination);
                await Task.Run(()=>
                {
                    if(!Directory.Exists(targetDirectory))throw new IOException("Choose an existing destination folder on this PC.");
                    ValidateLocalPath(targetDirectory);
                    foreach(var entry in entries)
                    {
                        string target=System.IO.Path.Combine(targetDirectory,entry.Name);
                        if(File.Exists(target)||Directory.Exists(target))throw new IOException(entry.Name+" already exists on this PC. Choose a different folder; existing files and folders are not replaced or merged.");
                    }
                },token);
            }
            foreach(var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                string local=toMac?entry.Path:System.IO.Path.Combine(targetDirectory,entry.Name);
                string remote=toMac?JoinMac(targetDirectory,entry.Name):entry.Path;
                progress?.Report(new(completed,entries.Count,entry.Name,0,0));
                await CopyOneAsync(new(){["op"]="transfer",["direction"]=toMac?"push":"pull",["local"]=local,["remote"]=remote,["overwrite"]=false},entry.Name,completed,entries.Count,progress,token);
                completed++;progress?.Report(new(completed,entries.Count,entry.Name,entry.Folder?0:entry.Bytes,entry.Folder?0:entry.Bytes));
            }
            return completed;
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidOperationException or KeyNotFoundException)
        {throw new IOException($"Copied {completed} of {entries.Count} items. {e.Message} Earlier verified copies stay saved.",e);}
    }
    async Task CopyOneAsync(Dictionary<string,object?> request,string name,int completed,int total,IProgress<BrowserCopyProgress>? progress,CancellationToken token)
    {
        // Do not abandon this request when cancellation wins: it may have started a
        // server job whose id we still need in order to cancel it.
        var job=Job(await call(request,0));string id=RequiredText(job,"execution_id");
        bool finished=Flag(job,"finished");
        try
        {
            while(true)
            {
                if(token.IsCancellationRequested)
                {
                    if(!finished)await CancelAndSettleAsync(id);
                    token.ThrowIfCancellationRequested();
                }
                progress?.Report(new(completed,total,name,Number(job,"bytes_done"),Number(job,"bytes_total")));
                if(finished)
                {
                    if(Text(job,"state")!="succeeded")throw new IOException(Text(job,"error") is {Length:>0} reason?reason:"The Mac transfer "+Text(job,"state")+". Check the connection and retry.");
                    return;
                }
                job=Job(await call(new(){["op"]="status",["id"]=id,["since"]=Number(job,"next_offset")},1));
                if(RequiredText(job,"execution_id")!=id)throw new IOException("The helper returned a different transfer job.");
                finished=Flag(job,"finished");
            }
        }
        catch(Exception e)when(e is IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            if(!finished)await CancelAndSettleAsync(id);
            token.ThrowIfCancellationRequested();throw;
        }
    }
    async Task CancelAndSettleAsync(string id)
    {
        try
        {
            await call(new(){["op"]="cancel",["id"]=id},0);
            while(true)
            {
                var job=Job(await call(new(){["op"]="status",["id"]=id,["since"]=0},1));
                if(RequiredText(job,"execution_id")!=id)throw new IOException("The helper returned a different transfer job.");
                if(Flag(job,"finished"))return;
            }
        }
        catch(IOException)
        {
            // A broken link terminates file transfers; unlike commands, they do not
            // survive reconnect. The helper's own pending-request timeout bounds this.
        }
    }
    static BrowserEntry[] Sort(IEnumerable<BrowserEntry> entries)=>entries.OrderByDescending(e=>e.Folder).ThenBy(e=>e.Name,StringComparer.OrdinalIgnoreCase).ToArray();
    static JsonElement Job(JsonElement reply)=>reply.TryGetProperty("job",out var job)&&job.ValueKind==JsonValueKind.Object?job:throw new IOException("The helper returned an invalid transfer job.");
    static string RequiredText(JsonElement value,string name)=>Text(value,name) is {Length:>0} text?text:throw new IOException("The helper returned an invalid "+name+".");
    static string Text(JsonElement value,string name)=>value.TryGetProperty(name,out var item)&&item.ValueKind==JsonValueKind.String?item.GetString()??"":"";
    static bool Flag(JsonElement value,string name)=>value.TryGetProperty(name,out var item)&&item.ValueKind==JsonValueKind.True;
    static long Number(JsonElement value,string name)=>value.TryGetProperty(name,out var item)&&item.TryGetInt64(out long number)&&number>=0?number:0;
    static void ValidateMacPath(string path)
    {
        if(string.IsNullOrWhiteSpace(path)||path.Length>4096||path.Any(char.IsControl)||!(path.StartsWith('/')||path=="~"||path.StartsWith("~/",StringComparison.Ordinal)))throw new IOException("Choose an absolute Mac folder path or a path beginning with ~/.");
    }
    static void ValidateName(string name,bool windows)
    {
        if(string.IsNullOrWhiteSpace(name)||name is "." or ".."||name.Any(c=>char.IsControl(c)||c is '/' or '\\')||Encoding.UTF8.GetByteCount(name)>255)throw new IOException("This file or folder has an unsupported name. Rename it on its computer and retry.");
        if(!windows)return;
        string stem=name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if(name.EndsWith('.')||name.EndsWith(' ')||name.Any(c=>"<>:\"|?*".Contains(c))||stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"||stem.Length==4&&(stem.StartsWith("COM")||stem.StartsWith("LPT"))&&"123456789¹²³".Contains(stem[3]))throw new IOException("The Mac item "+name+" cannot be named safely on Windows. Rename it on the Mac and retry.");
    }
    static void ValidateLocalPath(string path)
    {
        for(string? current=path;current!=null;current=System.IO.Path.GetDirectoryName(current))
            if((File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)throw new IOException("Choose an original local file or folder, without linked folders in its path.");
    }
}
