using System.Text;
using MacDow.Windows;

// Offline checks for choosing a game folder and reading the Mac's clip library answers.
internal static class ClipChecks
{
    public static void Run()
    {
        int checks=0;
        void Check(bool ok,string why){if(!ok)throw new Exception(why);checks++;Console.WriteLine("PASS "+why);}
        bool Rejects(Action action){try{action();return false;}catch(IOException){return true;}}

        var games=new List<ClipGameInfo>
        {
            new("csgo",["csgo","cs","cs2","counterstrike","counterstrike2","counterstrikeglobaloffensive"]),
            new("Black Ops II",["blackopsii","bo2","blackops2"]),
            new("Arc Raiders",["arcraiders","arc"]),
        };
        Check(ClipGames.Normalize("Counter-Strike 2")=="counterstrike2"&&ClipGames.Normalize(null)=="","game names fold to lower-case letters and digits");
        Check(new[]{"CS","cs2","Counter-Strike","counter strike 2","csgo"}.All(n=>ClipGames.Match(games,n)?.Name=="csgo"),"CS, CS2 and Counter-Strike all mean the existing csgo folder");
        Check(ClipGames.Match(games,"black ops ii")?.Name=="Black Ops II"&&ClipGames.Match(games,"BO2")?.Name=="Black Ops II","a game matches ignoring case, spaces and by alias");
        Check(ClipGames.Match(games,"Apex Legends")==null&&ClipGames.Match(games,"  ")==null&&ClipGames.Match(games,"--")==null,"an unknown or empty name matches no folder");
        var filtered=ClipGames.Filter(games,"cs");
        Check(filtered.Count==1&&filtered[0].Name=="csgo"&&ClipGames.Filter(games,"").Count==3,"typing filters the game list with the best match first");

        string root=Path.Combine(Path.GetTempPath(),"clip-checks-"+Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root,"drop","Music"));Directory.CreateDirectory(Path.Combine(root,"drop","Clips","Round 1"));
            File.WriteAllText(Path.Combine(root,"drop","Music","song.mp3"),"a");
            File.WriteAllText(Path.Combine(root,"drop","meta.json"),"{}");
            File.WriteAllText(Path.Combine(root,"notes.txt"),"x");
            Check(!ClipGames.ContainsClips([Path.Combine(root,"drop"),Path.Combine(root,"notes.txt")]),"music, JSON and other files alone are not clips");
            File.WriteAllText(Path.Combine(root,"drop","Clips","Round 1","ace.MOV"),"v");
            Check(ClipGames.ContainsClips([Path.Combine(root,"drop")]),"a clip deep inside a dropped folder is found");
            Check(ClipGames.ContainsClips([Path.Combine(root,"missing"),Path.Combine(root,"drop","Clips","Round 1","ace.MOV")]),"a dropped clip file is found and a missing path is ignored");
        }
        finally{try{Directory.Delete(root,true);}catch(IOException){}}

        string id=ClipGames.NewBatchId();
        Check(id.Length is >=8 and <=64&&id.All(c=>char.IsAsciiLetterOrDigit(c)||c=='-')&&id!=ClipGames.NewBatchId(),"batch ids are unique and fit the Mac's id rules");
        Check(ClipGames.Encode("csgo")=="Y3Nnbw"&&!ClipGames.Encode("Black Ops II ✓?").Any(c=>c is '+' or '/' or '='),"game names travel as base64url like file names");

        var library=ClipGames.ParseLibrary(Encoding.UTF8.GetBytes("""
            {"ok":true,"game":"csgo","gamesRoot":"/Users/u/Desktop/Edit CLips","projectsRoot":"/Users/u/Desktop/AE Projects","vlc":true,
             "games":[{"name":"csgo","path":"/x","aliases":["cs","cs2"]}],
             "projects":[{"name":"Montage","path":"/p","footage":"/p/Footage","clips":[
               {"path":"/p/Footage/a.mp4","rel":"a.mp4","name":"a.mp4","ext":"mp4","bytes":10,"modified":"2026-12-18T10:11:12.123456789-08:00","copied":true},
               {"path":"/p/Footage/raw/b.webm","rel":"raw/b.webm","name":"b.webm","ext":"webm","bytes":-4,"modified":"bad","copied":false},
               {"rel":"no-path.mp4"}]}]}
            """));
        Check(library.Game=="csgo"&&library.Vlc&&library.Games[0].Aliases.Contains("cs2")&&library.Projects.Count==1,"the Mac's clip library is read with its games and projects");
        var clips=library.Projects[0].Clips;
        Check(clips.Count==2&&clips[0].Copied&&clips[0].Modified.Year==2026&&clips[1].Rel=="raw/b.webm"&&clips[1].Bytes==0&&!clips[1].Copied,"clips keep their copied state and bad sizes or dates are made harmless");
        Check(Rejects(()=>ClipGames.ParseLibrary(Encoding.UTF8.GetBytes("not json")))&&Rejects(()=>ClipGames.ParseGames(Encoding.UTF8.GetBytes("{\"games\":[{\"name\":\"\"}]}"))),"malformed answers from the Mac are refused");

        var batch=ClipGames.ParseBatch(Encoding.UTF8.GetBytes("{\"ok\":true,\"known\":true,\"received\":3,\"finished\":2,\"result\":{\"game\":\"csgo\",\"added\":1,\"existing\":1,\"skipped\":4,\"errors\":[\"x.mp4: could not be copied\"]}}"));
        Check(batch.Known&&batch.Received==3&&batch.Finished==2&&batch.Result is {Added:1,Existing:1,Skipped:4}&&batch.Result.Errors.Count==1,"a transfer batch's progress and copy result are read");
        Check(!ClipGames.ParseBatch(Encoding.UTF8.GetBytes("{\"ok\":true,\"known\":false}")).Known,"an unknown batch is reported as unknown");
        Check(ClipGames.Summary(batch.Result!)=="csgo: 1 clip copied · 1 already there · 1 could not be copied"&&ClipGames.Summary(new("",0,0,0,[]))=="Game folder: no clips to copy","copy results read naturally");
        Console.WriteLine($"Clip checks: {checks} passed");
    }
}
