using System.IO;
using System.Text;
using System.Text.Json;

namespace MacDow.Windows;

// A game folder in Desktop/Edit CLips on the Mac and the names it answers to
// (normalized: lower case letters and digits only, e.g. "cs2", "counterstrike").
internal sealed record ClipGameInfo(string Name,IReadOnlyList<string> Aliases);
internal sealed record ClipItem(string Path,string Rel,string Name,string Ext,long Bytes,DateTimeOffset Modified,bool Copied);
internal sealed record ClipProject(string Name,string Path,IReadOnlyList<ClipItem> Clips);
internal sealed record ClipLibraryScan(string Game,string GamesRoot,string ProjectsRoot,bool Vlc,IReadOnlyList<ClipGameInfo> Games,IReadOnlyList<ClipProject> Projects);
internal sealed record ClipCopyResult(string Game,int Added,int Existing,int Skipped,IReadOnlyList<string> Errors);
internal sealed record ClipBatchStatus(bool Known,int Received,int Finished,ClipCopyResult? Result);

// The game picker shown when clips are sent to After Effects.
internal sealed record ClipGameChoice(string? Game);

internal static class ClipGames
{
    // Same list as the Mac (host/clips.go). Audio, JSON and project files are not clips.
    internal static readonly HashSet<string> VideoExtensions=new(StringComparer.OrdinalIgnoreCase)
    {".mp4",".mov",".m4v",".webm",".mkv",".avi",".mpg",".mpeg",".mts",".m2ts",".mxf",".wmv",".flv",".3gp",".ts",".hevc",".prores"};

    public static bool IsVideo(string path)=>VideoExtensions.Contains(Path.GetExtension(path));

    // Same folding as the Mac: "Counter-Strike 2" -> "counterstrike2".
    public static string Normalize(string? name)
    {
        var b=new StringBuilder();
        foreach(char c in (name??"").ToLowerInvariant())if(char.IsLetterOrDigit(c))b.Append(c);
        return b.ToString();
    }

    // The folder a typed or chosen name means: exact name, then the same name
    // ignoring case and punctuation, then an alias. Null when nothing matches.
    public static ClipGameInfo? Match(IEnumerable<ClipGameInfo> games,string? input)
    {
        string text=(input??"").Trim();if(text.Length==0)return null;
        var list=games.ToList();
        var exact=list.FirstOrDefault(g=>g.Name==text);if(exact!=null)return exact;
        string key=Normalize(text);if(key.Length==0)return null;
        return list.FirstOrDefault(g=>Normalize(g.Name)==key)??list.FirstOrDefault(g=>g.Aliases.Contains(key));
    }

    // Games whose name or alias starts with what was typed, best match first.
    public static IReadOnlyList<ClipGameInfo> Filter(IEnumerable<ClipGameInfo> games,string? input)
    {
        string key=Normalize(input);
        var list=games.ToList();
        if(key.Length==0)return list;
        var match=Match(list,input);
        return list.Where(g=>g==match||Normalize(g.Name).Contains(key,StringComparison.Ordinal)||g.Aliases.Any(a=>a.StartsWith(key,StringComparison.Ordinal)))
            .OrderBy(g=>g==match?0:1).ThenBy(g=>g.Name,StringComparer.OrdinalIgnoreCase).ToList();
    }

    // True when what was dropped includes a video, directly or anywhere in a dropped folder.
    // Only then is there anything to file under a game.
    public static bool ContainsClips(IEnumerable<string> paths,int limit=20000)
    {
        int seen=0;
        foreach(string path in paths)
        {
            try
            {
                if(File.Exists(path)){if(IsVideo(path))return true;continue;}
                if(!Directory.Exists(path))continue;
                foreach(string file in Directory.EnumerateFiles(path,"*",new EnumerationOptions{RecurseSubdirectories=true,IgnoreInaccessible=true,AttributesToSkip=FileAttributes.ReparsePoint|FileAttributes.Hidden|FileAttributes.System}))
                {
                    if(IsVideo(file))return true;
                    if(++seen>=limit)return false;
                }
            }
            catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){}
        }
        return false;
    }

    public static string NewBatchId()=>"b"+Guid.NewGuid().ToString("N")[..23];

    // Header value: UTF-8, base64url without padding (as X-MacDow-Name).
    public static string Encode(string value)=>Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+','-').Replace('/','_');

    public static string Summary(ClipCopyResult result)
    {
        var parts=new List<string>();
        if(result.Added>0)parts.Add(result.Added==1?"1 clip copied":$"{result.Added} clips copied");
        if(result.Existing>0)parts.Add(result.Existing==1?"1 already there":$"{result.Existing} already there");
        if(result.Errors.Count>0)parts.Add(result.Errors.Count==1?"1 could not be copied":$"{result.Errors.Count} could not be copied");
        if(parts.Count==0)parts.Add("no clips to copy");
        return $"{(result.Game.Length>0?result.Game:"Game folder")}: {string.Join(" · ",parts)}";
    }

    static string Text(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
    static long Number(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt64(out long n)?Math.Max(0,n):0;
    static bool Flag(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.True;

    internal static ClipGameInfo ParseGame(JsonElement e)
    {
        var aliases=new List<string>();
        if(e.TryGetProperty("aliases",out var list)&&list.ValueKind==JsonValueKind.Array)
            foreach(var a in list.EnumerateArray())if(a.ValueKind==JsonValueKind.String&&a.GetString() is {Length:>0} alias)aliases.Add(alias);
        string name=Text(e,"name");
        if(name.Length==0||name.Length>256)throw new InvalidDataException("Your Mac returned an invalid game folder.");
        return new(name,aliases);
    }

    internal static IReadOnlyList<ClipGameInfo> ParseGames(JsonElement root)
    {
        var games=new List<ClipGameInfo>();
        if(root.TryGetProperty("games",out var list)&&list.ValueKind==JsonValueKind.Array)
            foreach(var g in list.EnumerateArray())games.Add(ParseGame(g));
        return games;
    }

    internal static IReadOnlyList<ClipGameInfo> ParseGames(byte[] data)
    {
        try{using var json=JsonDocument.Parse(data);return ParseGames(json.RootElement);}
        catch(Exception e)when(e is JsonException or InvalidOperationException or InvalidDataException)
        {throw new IOException("Your Mac returned an invalid list of game folders.",e);}
    }

    internal static ClipLibraryScan ParseLibrary(byte[] data)
    {
        try
        {
            using var json=JsonDocument.Parse(data);var root=json.RootElement;
            var projects=new List<ClipProject>();
            if(root.TryGetProperty("projects",out var list)&&list.ValueKind==JsonValueKind.Array)
                foreach(var p in list.EnumerateArray())
                {
                    var clips=new List<ClipItem>();
                    if(p.TryGetProperty("clips",out var items)&&items.ValueKind==JsonValueKind.Array)
                        foreach(var c in items.EnumerateArray())
                        {
                            string path=Text(c,"path");if(path.Length==0)continue;
                            var modified=c.TryGetProperty("modified",out var m)&&m.TryGetDateTimeOffset(out var when)?when:DateTimeOffset.MinValue;
                            clips.Add(new(path,Text(c,"rel"),Text(c,"name"),Text(c,"ext"),Number(c,"bytes"),modified,Flag(c,"copied")));
                        }
                    projects.Add(new(Text(p,"name"),Text(p,"path"),clips));
                }
            return new(Text(root,"game"),Text(root,"gamesRoot"),Text(root,"projectsRoot"),Flag(root,"vlc"),ParseGames(root),projects);
        }
        catch(Exception e)when(e is JsonException or InvalidOperationException or InvalidDataException or FormatException)
        {throw new IOException("Your Mac returned an invalid clip library.",e);}
    }

    internal static ClipCopyResult ParseResult(JsonElement r)
    {
        var errors=new List<string>();
        if(r.TryGetProperty("errors",out var list)&&list.ValueKind==JsonValueKind.Array)
            foreach(var e in list.EnumerateArray())if(e.ValueKind==JsonValueKind.String&&e.GetString() is {Length:>0} text)errors.Add(text);
        return new(Text(r,"game"),(int)Number(r,"added"),(int)Number(r,"existing"),(int)Number(r,"skipped"),errors);
    }

    internal static ClipBatchStatus ParseBatch(byte[] data)
    {
        try
        {
            using var json=JsonDocument.Parse(data);var root=json.RootElement;
            ClipCopyResult? result=root.TryGetProperty("result",out var r)&&r.ValueKind==JsonValueKind.Object?ParseResult(r):null;
            return new(Flag(root,"known"),(int)Number(root,"received"),(int)Number(root,"finished"),result);
        }
        catch(Exception e)when(e is JsonException or InvalidOperationException)
        {throw new IOException("Your Mac returned an invalid clip status.",e);}
    }
}
