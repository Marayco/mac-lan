using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace MacDow.Windows;

// Game folders (Desktop/Edit CLips) and the clip library (Desktop/AE Projects/*/Footage)
// on the paired Mac, over the same pinned connection as the shared folder.
internal sealed partial class SharedFolderClient
{
    const string OlderMacClips="Update mac-lan on your Mac to use game folders and the clip library.";

    async Task<byte[]> SendClipsAsync(HttpMethod method,string path,object? body,TimeSpan timeout,CancellationToken token,int limit=16*1024*1024)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,target.SessionEnded);linked.CancelAfter(timeout);
        using var request=Request(method,path,null);
        if(body!=null)request.Content=new StringContent(JsonSerializer.Serialize(body),Encoding.UTF8,"application/json");
        using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,linked.Token);
        if(OlderMac(response))throw new IOException(OlderMacClips);
        if(!response.IsSuccessStatusCode)throw new IOException(await Problem(response,linked.Token));
        if(response.Content.Headers.ContentLength>limit)throw new IOException("Your Mac sent more data than expected.");
        byte[] data=await response.Content.ReadAsByteArrayAsync(linked.Token);
        if(data.Length>limit)throw new IOException("Your Mac sent more data than expected.");
        return data;
    }

    public async Task<IReadOnlyList<ClipGameInfo>> ListGamesAsync(CancellationToken token)=>
        ClipGames.ParseGames(await SendClipsAsync(HttpMethod.Get,"/app/clips/games",null,TimeSpan.FromSeconds(15),token));

    // Finds the game folder a name or alias means, or creates it.
    public async Task<(ClipGameInfo Game,bool Created)> EnsureGameAsync(string name,CancellationToken token)
    {
        byte[] data=await SendClipsAsync(HttpMethod.Post,"/app/clips/games",new{name},TimeSpan.FromSeconds(15),token);
        try
        {
            using var json=JsonDocument.Parse(data);var root=json.RootElement;
            return (ClipGames.ParseGame(root.GetProperty("game")),root.TryGetProperty("created",out var c)&&c.ValueKind==JsonValueKind.True);
        }
        catch(Exception e)when(e is JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException)
        {throw new IOException("Your Mac returned an invalid game folder.",e);}
    }

    public async Task<ClipLibraryScan> ClipLibraryAsync(string? game,CancellationToken token)
    {
        string query=string.IsNullOrEmpty(game)?"":"?game="+ClipGames.Encode(game);
        return ClipGames.ParseLibrary(await SendClipsAsync(HttpMethod.Get,"/app/clips/library"+query,null,TimeSpan.FromMinutes(3),token,64*1024*1024));
    }

    public async Task<ClipCopyResult> CopyClipsAsync(string game,IReadOnlyList<string> paths,CancellationToken token)
    {
        byte[] data=await SendClipsAsync(HttpMethod.Post,"/app/clips/copy",new{game,paths},TimeSpan.FromHours(2),token);
        try{using var json=JsonDocument.Parse(data);return ClipGames.ParseResult(json.RootElement.GetProperty("result"));}
        catch(Exception e)when(e is JsonException or KeyNotFoundException or InvalidOperationException)
        {throw new IOException("Your Mac returned an invalid copy result.",e);}
    }

    // Opens the game folder (or Edit CLips itself when game is empty) in Finder.
    public async Task RevealGameAsync(string? game,CancellationToken token)=>
        await SendClipsAsync(HttpMethod.Post,"/app/clips/reveal",new{game=game??""},TimeSpan.FromSeconds(10),token);

    public async Task<ClipBatchStatus> BatchAsync(string batch,CancellationToken token)=>
        ClipGames.ParseBatch(await SendClipsAsync(HttpMethod.Get,"/app/clips/batch?id="+Uri.EscapeDataString(batch),null,TimeSpan.FromSeconds(10),token));

    // A real frame from the clip as JPEG or PNG; null when the Mac has no preview for it.
    public async Task<byte[]?> ThumbnailAsync(string path,int width,CancellationToken token)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,target.SessionEnded);linked.CancelAfter(TimeSpan.FromSeconds(60));
        using var request=Request(HttpMethod.Get,$"/app/clips/thumbnail?path={ClipGames.Encode(path)}&w={width}",null);
        using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,linked.Token);
        if(!response.IsSuccessStatusCode)return null;
        byte[] data=await response.Content.ReadAsByteArrayAsync(linked.Token);
        return data.Length is > 0 and <= 8*1024*1024?data:null;
    }
}
