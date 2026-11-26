using System.Text.Json;
using MacDow.Windows;

int checks=0;
void Check(bool condition,string text){if(!condition)throw new Exception(text);checks++;Console.WriteLine("PASS "+text);}
async Task<Exception> Fails(Func<Task> action){try{await action();}catch(Exception e){return e;}throw new Exception("Expected rejection");}
JsonElement Json(object value)=>JsonSerializer.SerializeToElement(value);
JsonElement Job(string id="j1",bool finished=true,string state="succeeded",string error="")=>Json(new{job=new{execution_id=id,finished,state,error,bytes_done=4,bytes_total=4,next_offset=0}});
BrowserEntry Entry(string name,string path,bool folder=false)=>new(name,path,folder,4,null);
var root=Path.Combine(Path.GetTempPath(),"maclan-browser-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
try
{
    string favoritesPath=Path.Combine(root,"settings","favorites.json");
    var favorites=new BrowserFavorites(favoritesPath);
    Check(favorites.Get("pc").Count==0&&!File.Exists(favoritesPath),"First use leaves settings untouched until a favorite is added");
    favorites.Set("pc",@"C:\Projects\café",true);
    favorites.Set("mac-a","/Users/sam/Cuts",true);
    favorites.Set("mac-a","/Users/sam/cuts",true);
    var reopened=new BrowserFavorites(favoritesPath);
    Check(reopened.Get("pc").SequenceEqual([@"C:\Projects\café"])&&reopened.Get("mac-a").SequenceEqual(["/Users/sam/Cuts","/Users/sam/cuts"])&&reopened.Get("mac-b").Count==0,"Reopening restores separate, ordered favorites for this PC and each Mac");
    reopened.Set("pc","c:/projects/CAFÉ/",false);
    reopened.Set("mac-a","/Users/sam/cuts/",false);
    favorites.Set("mac-a","/Users/sam/cuts/",false);
    Check(favorites.Get("pc").Count==0&&favorites.Get("mac-a").SequenceEqual(["/Users/sam/Cuts"]),"Removing a favorite respects each platform's path comparison");
    await Task.WhenAll(Enumerable.Range(0,8).Select(i=>Task.Run(()=>new BrowserFavorites(favoritesPath).Set("mac-b","/Volumes/"+i,true))));
    Check(reopened.Get("mac-b").Count==8&&reopened.Get("mac-a").Count==1,"Concurrent saves preserve other folders and scopes");
    File.WriteAllText(favoritesPath,"{damaged");
    var damaged=await Fails(()=>Task.Run(()=>favorites.Set("pc",@"C:\Work",true)));
    Check(favorites.Get("pc").Count==0&&damaged is IOException&&File.ReadAllText(favoritesPath)=="{damaged","Damaged favorites allow browsing and report save failure without overwriting the file");

    Check(FileBrowserService.ParentMac("/Users/sam/Downloads/")=="/Users/sam"&&FileBrowserService.ParentMac("/")=="/"&&FileBrowserService.ParentMac("~/Downloads")=="~","Mac parent navigation preserves absolute and home roots");
    Check(FileBrowserService.JoinMac("/","café file.txt")=="/café file.txt"&&FileBrowserService.JoinMac("~/Downloads/","x")=="~/Downloads/x","Mac joins preserve Unicode and root separators");
    foreach(string unsafeName in new[]{"..","a/b","a\\b","x\0y",""})Check(await Fails(()=>Task.FromResult(FileBrowserService.JoinMac("~",unsafeName))) is IOException,"Mac basename rejects "+JsonSerializer.Serialize(unsafeName));

    var source=Path.Combine(root,"source");Directory.CreateDirectory(source);Directory.CreateDirectory(Path.Combine(source,"folder"));await File.WriteAllTextAsync(Path.Combine(source,"z.txt"),"data");
    var local=await FileBrowserService.ListLocalAsync(source,CancellationToken.None);
    Check(local.Path==source&&local.Entries.Count==2&&local.Entries[0].Folder&&local.Entries[1].Bytes==4&&local.Entries[1].Modified!=null,"Local listing reads real entries, sorts folders first, and exposes size/date");
    Check((await FileBrowserService.ListLocalAsync(Path.Combine(source,"folder"),CancellationToken.None)).Entries.Count==0,"An empty local folder lists successfully");
    using(var cancelled=new CancellationTokenSource()){cancelled.Cancel();Check(await Fails(()=>FileBrowserService.ListLocalAsync(source,cancelled.Token)) is OperationCanceledException,"Cancelled local listing stops");}
    var service=new FileBrowserService((request,wait)=>Task.FromResult(Json(new{path="/Users/sam/Downloads",entries=new object[]{new{name="z.txt",size=4},new{name="folder",folder=true,size=0}},more=true})));
    var listing=await service.ListMacAsync("~/Downloads",CancellationToken.None);
    Check(listing.Path=="/Users/sam/Downloads"&&listing.More&&listing.Entries[0].Folder&&listing.Entries[1].Path=="/Users/sam/Downloads/z.txt","Mac directory metadata maps to sorted safe paths and preserves the truncation flag");
    service=new((request,wait)=>Task.FromResult(Json(new{path="/Users/sam",entries=(object?)null,more=false})));
    Check((await service.ListMacAsync("~",CancellationToken.None)).Entries.Count==0,"Null remote entry array represents an empty directory");
    foreach(object bad in new object[]{new{path="/Users/sam",entries=new[]{new{name="../escape",size=0}}},new{path="/Users/sam",entries=new[]{new{name="x",size=-1}}},new{path="/Users/sam",entries="bad"}})
    {service=new((request,wait)=>Task.FromResult(Json(bad)));Check(await Fails(()=>service.ListMacAsync("~",CancellationToken.None)) is IOException,"Malformed or unsafe Mac listings are controlled errors");}

    var calls=new List<Dictionary<string,object?>>();
    service=new(async(request,wait)=>{calls.Add(new(request));await Task.Yield();return (string)request["op"]! =="dir"?Json(new{path="/Users/sam/Downloads",entries=Array.Empty<object>(),more=false}):Job();});
    var folderEntry=local.Entries[0];var fileEntry=local.Entries[1];var progress=new Recorder();
    Check(await service.CopyAsync(true,new[]{folderEntry,fileEntry},"/Users/sam/Downloads",progress,CancellationToken.None)==2,"A selected folder and file copy as a sequential batch");
    var transfers=calls.Where(c=>(string)c["op"]! =="transfer").ToArray();
    Check(transfers.Length==2&&(string)transfers[0]["remote"]! =="/Users/sam/Downloads/folder"&&(string)transfers[1]["remote"]! =="/Users/sam/Downloads/z.txt"&&transfers.All(c=>c["overwrite"] is false),"Folder and file basenames are appended exactly once and overwrite stays false");
    Check(progress.Values.Last().Completed==2&&progress.Values.All(p=>p.Total==2),"Batch progress reports completed selections");

    calls.Clear();service=new((request,wait)=>{calls.Add(new(request));return Task.FromResult(Json(new{path="/Users/sam/Downloads",entries=new[]{new{name="folder",folder=true,size=0}},more=false}));});
    Check(await Fails(()=>service.CopyAsync(true,new[]{folderEntry},"/Users/sam/Downloads",null,CancellationToken.None)) is IOException&&calls.All(c=>(string)c["op"]! !="transfer"),"Existing remote folders cannot be silently merged");
    calls.Clear();service=new((request,wait)=>{calls.Add(new(request));return Task.FromResult(Json(new{path="/Users/sam/Downloads",entries=Array.Empty<object>(),more=true}));});
    Check(await Fails(()=>service.CopyAsync(true,new[]{folderEntry},"/Users/sam/Downloads",null,CancellationToken.None)) is IOException&&calls.All(c=>(string)c["op"]! !="transfer"),"Incomplete destination listing refuses ambiguous folder conflicts");

    var destination=Path.Combine(root,"destination");Directory.CreateDirectory(destination);
    calls.Clear();service=new((request,wait)=>{calls.Add(new(request));return Task.FromResult(Job());});
    Check(await service.CopyAsync(false,new[]{Entry("project","/Users/sam/project",true),Entry("clip.mp4","/Users/sam/clip.mp4")},destination,null,CancellationToken.None)==2,"Mac selections copy to the local destination");
    transfers=calls.Where(c=>(string)c["op"]! =="transfer").ToArray();
    Check((string)transfers[0]["local"]! ==Path.Combine(destination,"project")&&(string)transfers[1]["local"]! ==Path.Combine(destination,"clip.mp4"),"Mac folders keep their own name instead of spilling contents into the PC folder");
    await File.WriteAllTextAsync(Path.Combine(destination,"existing.txt"),"keep");
    calls.Clear();Check(await Fails(()=>service.CopyAsync(false,new[]{Entry("existing.txt","/Users/sam/existing.txt")},destination,null,CancellationToken.None)) is IOException&&calls.Count==0,"Local file conflicts are refused before remote work starts");
    foreach(string badName in new[]{"CON.txt","aux","LPT1.log","COM¹.txt","CONIN$","CONOUT$","trailing.","trailing ","a:b","a?b","a\\b"})
    {calls.Clear();Check(await Fails(()=>service.CopyAsync(false,new[]{Entry(badName,"/Users/sam/"+badName)},destination,null,CancellationToken.None)) is IOException&&calls.Count==0,"Windows destination refuses "+JsonSerializer.Serialize(badName));}

    int started=0;service=new((request,wait)=>Task.FromResult((string)request["op"]! =="transfer"?Job("job"+(++started),true,started==1?"succeeded":"failed","disk full"):Json(new{})));
    var partial=await Fails(()=>service.CopyAsync(false,new[]{Entry("one","/Users/sam/one"),Entry("two","/Users/sam/two"),Entry("three","/Users/sam/three")},destination,null,CancellationToken.None));
    Check(partial is IOException&&partial.Message.Contains("1 of 3")&&partial.Message.Contains("disk full")&&started==2,"A failed job stops the batch and reports already completed items");

    using(var cancel=new CancellationTokenSource())
    {
        var startReply=new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);var wasStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);bool cancelSent=false,settled=false;calls.Clear();
        service=new(async(request,wait)=>{calls.Add(new(request));switch((string)request["op"]!){case "transfer":wasStarted.SetResult();return await startReply.Task;case "cancel":cancelSent=true;return Json(new{});case "status":settled=true;return Job("owned-job",true,"cancelled");default:throw new Exception("Unexpected operation");}});
        var copy=service.CopyAsync(false,new[]{Entry("late","/Users/sam/late")},destination,null,cancel.Token);await wasStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));cancel.Cancel();
        Check(!copy.IsCompleted,"Cancellation waits for a late transfer start reply so it can cancel the correct job");startReply.SetResult(Job("owned-job",false,"running"));
        Check(await Fails(()=>copy) is OperationCanceledException&&cancelSent&&settled&&calls.Where(c=>(string)c["op"]! is "cancel" or "status").All(c=>(string)c["id"]! =="owned-job"),"Cancellation targets and settles only its own late-started job");
    }
    using(var cancel=new CancellationTokenSource()){cancel.Cancel();calls.Clear();Check(await Fails(()=>service.CopyAsync(false,new[]{Entry("never","/Users/sam/never")},destination,null,cancel.Token)) is OperationCanceledException&&calls.Count==0,"A cancelled batch never starts a transfer");}

    calls.Clear();service=new((request,wait)=>{calls.Add(new(request));return (string)request["op"]! =="transfer"?Task.FromResult(Job("lost-job",false,"running")):Task.FromException<JsonElement>(new IOException("The Mac disconnected"));});
    var disconnected=await Fails(()=>service.CopyAsync(false,new[]{Entry("lost","/Users/sam/lost")},destination,null,CancellationToken.None));
    Check(disconnected is IOException&&disconnected.Message.Contains("0 of 1")&&disconnected.Message.Contains("disconnected")&&calls.Any(c=>(string)c["op"]! =="cancel"),"A disconnected transfer reports incomplete batch and attempts to cancel its job");
    calls.Clear();Check(await Fails(()=>service.CopyAsync(false,new[]{Entry("same","/Users/sam/same"),Entry("SAME","/Users/sam/SAME")},destination,null,CancellationToken.None)) is IOException&&calls.Count==0,"Case-colliding Mac selections cannot alias the same Windows destination");
}
finally{Directory.Delete(root,true);}
Console.WriteLine($"{checks} file browser service checks passed; no UI or physical Mac used.");

sealed class Recorder:IProgress<BrowserCopyProgress>{public List<BrowserCopyProgress> Values {get;}=[];public void Report(BrowserCopyProgress value)=>Values.Add(value);}
