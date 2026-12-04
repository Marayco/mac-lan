namespace MacDow.Core;

// One top-level item in the shared mac-lan folder on either computer.
public sealed record SharedItem(string Name,long Bytes,DateTimeOffset Modified,bool Folder);

// What each side has already handled, by name. An item that is in a side's known set
// was either copied from the other computer or copied to it, so it is never copied again.
// Deleting an item removes it from its own side's set only; it never deletes the copy.
public sealed class SharedFolderMemory
{
    public HashSet<string> Mac {get;}=new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Pc {get;}=new(StringComparer.OrdinalIgnoreCase);
}

public sealed record SharedFolderActions(IReadOnlyList<SharedItem> Upload,IReadOnlyList<SharedItem> Download);

public static class SharedFolderPlan
{
    // An item must look the same in two listings and be untouched for this long before it
    // is copied, so a file that Finder or Explorer is still writing is not sent half done.
    public static readonly TimeSpan Settle=TimeSpan.FromSeconds(2);

    public static bool Hidden(string name)=>name.Length==0||name[0]=='.'||name.StartsWith("~$",StringComparison.Ordinal)||
        name.Equals("desktop.ini",StringComparison.OrdinalIgnoreCase)||name.Equals("Thumbs.db",StringComparison.OrdinalIgnoreCase)||name.EndsWith(".partial",StringComparison.OrdinalIgnoreCase)||
        name.EndsWith(".crdownload",StringComparison.OrdinalIgnoreCase)||name.EndsWith(".tmp",StringComparison.OrdinalIgnoreCase);

    static bool Settled(SharedItem item,IReadOnlyDictionary<string,SharedItem>? previous,DateTimeOffset now)=>
        previous!=null&&previous.TryGetValue(item.Name,out var before)&&before.Bytes==item.Bytes&&before.Modified==item.Modified&&before.Folder==item.Folder&&now-item.Modified>=Settle;

    public static Dictionary<string,SharedItem> Index(IEnumerable<SharedItem> items)
    {
        var index=new Dictionary<string,SharedItem>(StringComparer.OrdinalIgnoreCase);
        foreach(var item in items)index[item.Name]=item;
        return index;
    }

    // mac is null when the Mac cannot list its folder (an older Mac app or a failed request);
    // the PC still sends its new items, and nothing on the Mac side is forgotten.
    // busy holds names that already have a transfer queued or running on either side.
    public static SharedFolderActions Compute(SharedFolderMemory memory,IReadOnlyList<SharedItem>? mac,IReadOnlyList<SharedItem> pc,
        IReadOnlyDictionary<string,SharedItem>? previousMac,IReadOnlyDictionary<string,SharedItem>? previousPc,DateTimeOffset now,ISet<string> busy,Func<string,string> localName)
    {
        var pcNames=Index(pc);
        memory.Pc.RemoveWhere(name=>!pcNames.ContainsKey(name)&&!busy.Contains(name));
        Dictionary<string,SharedItem>? macNames=null;
        if(mac!=null)
        {
            macNames=Index(mac);
            memory.Mac.RemoveWhere(name=>!macNames.ContainsKey(name)&&!busy.Contains(name));
        }
        var upload=new List<SharedItem>();var download=new List<SharedItem>();
        // The same name on both computers counts as already shared, so a folder that was set up
        // by hand on both sides does not fill up with "(2)" copies.
        if(macNames!=null)
            foreach(var item in mac!)
            {
                string local=localName(item.Name);
                if(!Hidden(item.Name)&&!memory.Mac.Contains(item.Name)&&pcNames.ContainsKey(local)&&!memory.Pc.Contains(local)){memory.Mac.Add(item.Name);memory.Pc.Add(local);}
            }
        foreach(var item in pc)
        {
            if(Hidden(item.Name)||memory.Pc.Contains(item.Name)||busy.Contains(item.Name)||!Settled(item,previousPc,now))continue;
            upload.Add(item);
        }
        if(macNames!=null)
            foreach(var item in mac!)
            {
                if(Hidden(item.Name)||memory.Mac.Contains(item.Name)||busy.Contains(item.Name)||!Settled(item,previousMac,now))continue;
                download.Add(item);
            }
        return new(upload,download);
    }

    // Mac names can use characters that Windows does not allow. Replace them so the item can
    // still be saved; the Mac copy keeps its own name.
    public static string LocalName(string name)
    {
        var chars=name.Select(c=>char.IsControl(c)||"<>:\"/\\|?*".Contains(c)?'_':c).ToArray();
        string safe=new string(chars).TrimEnd('.',' ');
        if(safe.Trim().Length==0)safe="item";
        string stem=safe.Split('.')[0].ToUpperInvariant();
        if(stem is "CON" or "PRN" or "AUX" or "NUL"||stem.Length==4&&(stem.StartsWith("COM",StringComparison.Ordinal)||stem.StartsWith("LPT",StringComparison.Ordinal))&&char.IsDigit(stem[3]))safe="_"+safe;
        return safe;
    }

    // "report.pdf" becomes "report (2).pdf"; folders keep their whole name as the stem.
    public static string Numbered(string name,int index,bool folder)
    {
        if(index<=1)return name;
        string extension=folder?"":Path.GetExtension(name);
        if(extension.Length>32)extension="";
        string stem=name[..^extension.Length];
        return $"{stem} ({index}){extension}";
    }
}
