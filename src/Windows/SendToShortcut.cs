using System.IO;
using System.Runtime.InteropServices;

namespace MacDow.Windows;

// "Send to > Mac (mac-lan)" in Explorer's right-click menu. Explorer starts mac-lan.exe --send
// with the selected paths; a running mac-lan picks them up (see Program).
internal static class SendToShortcut
{
    internal const string Argument="--send";
    static string LinkPath=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo),"Mac (mac-lan).lnk");

    public static void Apply(bool enabled)
    {
        try
        {
            string link=LinkPath;
            if(!enabled){if(File.Exists(link))File.Delete(link);return;}
            string? executable=Environment.ProcessPath;
            if(executable==null||!string.Equals(Path.GetFileName(executable),"mac-lan.exe",StringComparison.OrdinalIgnoreCase))return;
            if(Type.GetTypeFromProgID("WScript.Shell") is not Type type)return;
            object? shell=Activator.CreateInstance(type);
            if(shell==null)return;
            try
            {
                dynamic created=((dynamic)shell).CreateShortcut(link);
                try
                {
                    created.TargetPath=executable;created.Arguments=Argument;created.IconLocation=executable+",0";
                    created.Description="Send to your Mac with mac-lan";created.Save();
                }
                finally{Marshal.FinalReleaseComObject(created);}
            }
            finally{Marshal.FinalReleaseComObject(shell);}
        }
        catch(Exception e)when(e is COMException or IOException or UnauthorizedAccessException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException){}
    }

    // Paths handed over by a second launch wait here until the running copy reads them.
    static string QueueDirectory=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MAC-DOW","send-requests");

    public static void Enqueue(IReadOnlyList<string> paths)
    {
        Directory.CreateDirectory(QueueDirectory);
        string temporary=Path.Combine(QueueDirectory,Guid.NewGuid().ToString("N")+".tmp");
        File.WriteAllLines(temporary,paths);
        File.Move(temporary,Path.ChangeExtension(temporary,".txt"));
    }
    public static List<string> Drain()
    {
        var paths=new List<string>();
        try
        {
            if(!Directory.Exists(QueueDirectory))return paths;
            foreach(string file in Directory.GetFiles(QueueDirectory,"*.txt").Order())
            {
                // A request left behind by a copy that closed first is not sent minutes later.
                try{if(DateTime.UtcNow-File.GetLastWriteTimeUtc(file)<TimeSpan.FromMinutes(2))paths.AddRange(File.ReadAllLines(file).Where(p=>p.Length>0));File.Delete(file);}
                catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
            }
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
        return paths;
    }
}
