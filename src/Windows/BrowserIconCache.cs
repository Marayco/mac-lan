using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MacDow.Windows;

// Ask the shell for a file-type icon using attributes only: no remote paths,
// file opens, thumbnails or execution. Reuse frozen images across file rows.
internal static class BrowserIconCache
{
    static readonly ConcurrentDictionary<string,ImageSource> icons=new(StringComparer.OrdinalIgnoreCase);
    public static ImageSource GetIcon(string name,bool folder)
    {
        string extension=System.IO.Path.GetExtension(name);
        string key=folder?"folder":extension.Length is >0 and <=32?extension:"file";
        if(icons.TryGetValue(key,out var icon))return icon;
        // A folder full of invented extensions must not grow a permanent cache.
        if(icons.Count>=256)key=folder?"folder":"file";
        return icons.GetOrAdd(key,k=>Load(k,folder));
    }
    static ImageSource Load(string key,bool folder)
    {
        ShellFileInfo info=default;
        try
        {
            uint attributes=folder?0x10u:0x80u;
            string sample=folder?"folder":key=="file"?"file":"file"+key;
            if(SHGetFileInfo(sample,attributes,out info,(uint)Marshal.SizeOf<ShellFileInfo>(),0x100|0x1|0x10)!=0&&info.Icon!=0)
            {
                var bitmap=Imaging.CreateBitmapSourceFromHIcon(info.Icon,Int32Rect.Empty,System.Windows.Media.Imaging.BitmapSizeOptions.FromWidthAndHeight(16,16));
                bitmap.Freeze();return bitmap;
            }
        }
        catch(Exception e)when(e is DllNotFoundException or EntryPointNotFoundException or ArgumentException or System.ComponentModel.Win32Exception){}
        finally{if(info.Icon!=0)DestroyIcon(info.Icon);}
        var drawing=new DrawingGroup();
        using(var context=drawing.Open())
        {
            if(folder)
            {
                var fill=new SolidColorBrush(Color.FromRgb(0xDC,0xAE,0x50));
                context.DrawRoundedRectangle(fill,null,new Rect(1,4,14,10),1,1);
                context.DrawRoundedRectangle(fill,null,new Rect(1,2,7,5),1,1);
            }
            else context.DrawRoundedRectangle(Glass.Muted,null,new Rect(3,1,10,14),1,1);
        }
        drawing.Freeze();var fallback=new DrawingImage(drawing);fallback.Freeze();return fallback;
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct ShellFileInfo
    {
        public nint Icon;public int IconIndex;public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=80)] public string TypeName;
    }
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)]
    static extern nint SHGetFileInfo(string path,uint attributes,out ShellFileInfo info,uint size,uint flags);
    [DllImport("user32.dll")]
    [return:MarshalAs(UnmanagedType.Bool)] static extern bool DestroyIcon(nint icon);
}
