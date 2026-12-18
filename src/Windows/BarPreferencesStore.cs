using System.IO;
using System.Text.Json;

namespace MacDow.Windows;

internal sealed class BarPreferencesStore(string path)
{
    public static BarPreferencesStore CurrentUser()=>new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MAC-DOW","bar-preferences.json"));
    // Fitting the Mac to this display is on unless the user turned it off; a Mac that cannot do
    // it shows its normal desktop.
    sealed record Preferences(bool AutoHide,bool MatchDisplay=true,bool InsecureAutoApprove=false,string? PreferredDisplay=null);
    Preferences Load()
    {
        try{return JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path))??new(false);}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException){return new(false);}
    }
    public bool LoadAutoHide()=>Load().AutoHide;
    // Asks the Mac for a desktop shaped like this display, so the picture has no bars.
    public bool LoadMatchDisplay()=>Load().MatchDisplay;
    // INSECURE answers every approval prompt itself; it stays off unless the user turns it on.
    public bool LoadInsecureAutoApprove()=>Load().InsecureAutoApprove;
    public string? LoadPreferredDisplay()=>Load().PreferredDisplay;
    public void SaveAutoHide(bool enabled)=>Save(Load() with{AutoHide=enabled});
    public void SaveMatchDisplay(bool enabled)=>Save(Load() with{MatchDisplay=enabled});
    public void SaveInsecureAutoApprove(bool enabled)=>Save(Load() with{InsecureAutoApprove=enabled});
    public void SavePreferredDisplay(string? displayId)=>Save(Load() with{PreferredDisplay=displayId});
    void Save(Preferences preferences)
    {
        string destination=Path.GetFullPath(path),temporary=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        try{File.WriteAllText(temporary,JsonSerializer.Serialize(preferences));File.Move(temporary,destination,true);}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
}
