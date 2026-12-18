using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacDow.Windows;

internal sealed record AfterEffectsLaunchRequest(IReadOnlyList<string> Paths);

// Launches or focuses After Effects on the paired Mac from a Windows shortcut
// ("After Effects (MacBook)") or an "Open with" .aep association via mac-lan.exe --ae.
internal static class AfterEffectsLauncher
{
    internal const string Argument="--ae";
    internal const string EventName=@"Local\mac-lan-ae";
    internal const string ShortcutFileName="After Effects (MacBook).lnk";

    static string QueueDirectory=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MAC-DOW","ae-requests");
    static string IconPath=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MAC-DOW","after-effects.ico");

    public static void Enqueue(IReadOnlyList<string> paths,string? queueDirectory=null)
    {
        string dir=queueDirectory??QueueDirectory;
        Directory.CreateDirectory(dir);
        string temporary=Path.Combine(dir,$"{DateTime.UtcNow.Ticks:D19}-{Guid.NewGuid():N}.tmp");
        File.WriteAllBytes(temporary,JsonSerializer.SerializeToUtf8Bytes(new{paths=paths.Where(p=>!string.IsNullOrWhiteSpace(p)).ToArray()}));
        File.Move(temporary,Path.ChangeExtension(temporary,".json"));
    }

    public static List<AfterEffectsLaunchRequest> Drain(string? queueDirectory=null)
    {
        string dir=queueDirectory??QueueDirectory;
        var requests=new List<AfterEffectsLaunchRequest>();
        try
        {
            if(!Directory.Exists(dir))return requests;
            foreach(string file in Directory.GetFiles(dir,"*.json").Order())
            {
                try
                {
                    if(DateTime.UtcNow-File.GetLastWriteTimeUtc(file)<TimeSpan.FromMinutes(2))
                    {
                        using var json=JsonDocument.Parse(File.ReadAllBytes(file));
                        var paths=new List<string>();
                        if(json.RootElement.TryGetProperty("paths",out var list)&&list.ValueKind==JsonValueKind.Array)
                            foreach(var entry in list.EnumerateArray())
                                if(entry.GetString() is {Length:>0} path)paths.Add(path);
                        requests.Add(new(paths));
                    }
                    File.Delete(file);
                }
                catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException){}
            }
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
        return requests;
    }

    // Creates "After Effects (MacBook)" on the Desktop and in the Start Menu so it can be
    // double-clicked, searched in Start, pinned to the taskbar or used as a drop target.
    public static (bool Ok,string Message) CreateShortcuts()
    {
        string? executable=Environment.ProcessPath;
        if(executable==null||!File.Exists(executable))
            return (false,"Could not locate mac-lan.exe to create the After Effects shortcut.");
        string iconLocation=TryWriteIcon(IconPath)?IconPath+",0":executable+",0";
        string desktop=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),ShortcutFileName);
        string startMenu=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs),ShortcutFileName);
        bool desktopOk=TryCreateShortcut(desktop,executable,iconLocation);
        bool startOk=TryCreateShortcut(startMenu,executable,iconLocation);
        if(!desktopOk&&!startOk)
            return (false,"Could not create the After Effects shortcut on your Desktop or Start Menu.");
        if(desktopOk&&startOk)
            return (true,"Created \"After Effects (MacBook)\" on your Desktop and Start Menu. Double-click it anytime (or drag clips/.aep files onto it) to jump straight into After Effects.");
        return (true,"Created \"After Effects (MacBook)\" shortcut.");
    }

    internal static bool TryCreateShortcut(string linkPath,string executable,string iconLocation)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
            if(Type.GetTypeFromProgID("WScript.Shell") is not Type type)return false;
            object? shell=Activator.CreateInstance(type);
            if(shell==null)return false;
            try
            {
                dynamic created=((dynamic)shell).CreateShortcut(linkPath);
                try
                {
                    created.TargetPath=executable;
                    created.Arguments=Argument;
                    created.IconLocation=iconLocation;
                    created.Description="Open After Effects on your MacBook with mac-lan";
                    created.Save();
                    return true;
                }
                finally{Marshal.FinalReleaseComObject(created);}
            }
            finally{Marshal.FinalReleaseComObject(shell);}
        }
        catch(Exception e)when(e is COMException or IOException or UnauthorizedAccessException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException){return false;}
    }

    // Renders a clean 64x64 PNG-in-ICO badge so the shortcut is easy to spot on Desktop/Taskbar.
    internal static bool TryWriteIcon(string destination)
    {
        try
        {
            const int size=64;
            var visual=new DrawingVisual();
            using(var dc=visual.RenderOpen())
            {
                var bg=new SolidColorBrush(Color.FromRgb(18,16,42));
                var border=new Pen(new SolidColorBrush(Color.FromRgb(153,153,255)),3.5);
                dc.DrawRoundedRectangle(bg,border,new Rect(3,3,size-6,size-6),13,13);
                var text=new FormattedText("Ae",System.Globalization.CultureInfo.InvariantCulture,FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe UI"),FontStyles.Normal,FontWeights.Bold,FontStretches.Normal),
                    30,new SolidColorBrush(Color.FromRgb(166,166,255)),1.0);
                dc.DrawText(text,new Point((size-text.Width)/2,(size-text.Height)/2-1));
            }
            var bitmap=new RenderTargetBitmap(size,size,96,96,PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder=new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var png=new MemoryStream();
            encoder.Save(png);
            byte[] pngBytes=png.ToArray();

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var ico=new MemoryStream();
            using(var writer=new BinaryWriter(ico,System.Text.Encoding.UTF8,true))
            {
                // ICONDIR header (6 bytes) + 1 ICONDIRENTRY (16 bytes) + embedded PNG payload.
                writer.Write((ushort)0);
                writer.Write((ushort)1);
                writer.Write((ushort)1);
                writer.Write((byte)size);
                writer.Write((byte)size);
                writer.Write((byte)0);
                writer.Write((byte)0);
                writer.Write((ushort)1);
                writer.Write((ushort)32);
                writer.Write((uint)pngBytes.Length);
                writer.Write((uint)22);
                writer.Write(pngBytes);
            }
            string temp=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
            File.WriteAllBytes(temp,ico.ToArray());
            File.Move(temp,destination,true);
            return true;
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException){return false;}
    }
}
