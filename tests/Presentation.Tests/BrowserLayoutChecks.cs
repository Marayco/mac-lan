using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Automation;
using MacDow.Windows;

internal static class BrowserLayoutChecks
{
    internal static void Run()
    {
        using var agent=new RemoteAgent();
        var window=new FileBrowserWindow(null,agent);
        Check(window.WindowState==WindowState.Maximized,"Files opens maximized for both computers");
        Check(window.Width<=1440&&window.Height<=900&&window.MinWidth>=Math.Min(1000,SystemParameters.WorkArea.Width),"Restored browser uses a large monitor-bounded size");
        var content=(FrameworkElement)window.Content;
        foreach(var size in new[]{new Size(800,560),new Size(1000,600),new Size(1400,840),new Size(1880,1000)})
        {
            content.Measure(size);content.Arrange(new Rect(size));content.UpdateLayout();
            var panes=Descendants(content).OfType<FileBrowserPane>().ToArray();
            double minPaneWidth=size.Width<1000?280:330;
            Check(panes.Length==2&&panes.All(p=>p.ActualWidth>=minPaneWidth&&p.ActualHeight>=250),$"Two spacious panes fit {size.Width} x {size.Height}");
            foreach(var browser in panes)
            {
                var bounds=browser.TransformToAncestor(content).TransformBounds(new Rect(browser.RenderSize));
                Check(bounds.Left>=0&&bounds.Right<=size.Width+1,"Both panes remain inside the browser at high display scaling");
            }
            foreach(var button in Descendants(content).OfType<Button>().Where(b=>b.Content is string s&&(s.Contains("Copy to")||s=="Cancel")))
            {
                var bounds=button.TransformToAncestor(content).TransformBounds(new Rect(button.RenderSize));
                Check(bounds.Left>=0&&bounds.Right<=size.Width+1&&bounds.Bottom<=size.Height+1,"Copy and cancel controls stay inside the browser");
            }
        }
        if(Environment.GetEnvironmentVariable("MACLAN_BROWSER_LAYOUT_OUTPUT") is {Length:>0} imagePath)
        {
            // Offscreen rendering of fixture data, never a live hardware screenshot.
            var panes=Descendants(content).OfType<FileBrowserPane>().ToArray();
            foreach(var (browser,index) in panes.Select((p,i)=>(p,i)))
            {
                browser.SetAvailable(true);
                string path=index==0?@"C:\Users\You\Downloads":"/Users/you/Downloads";
                browser.ShowListing(new BrowserListing(path,new[]{new BrowserEntry("Projects",path+"/Projects",true,0,DateTimeOffset.Now),new BrowserEntry("intro.mp4",path+"/intro.mp4",false,84*1024*1024,DateTimeOffset.Now),new BrowserEntry("A long filename with café and scene notes.txt",path+"/scene notes.txt",false,4096,DateTimeOffset.Now)}));
            }
            content.Measure(new Size(1400,840));content.Arrange(new Rect(0,0,1400,840));content.UpdateLayout();
            var bitmap=new RenderTargetBitmap(1400,840,96,96,PixelFormats.Pbgra32);
            var background=new DrawingVisual();using(var drawing=background.RenderOpen())drawing.DrawRectangle(Glass.Solid,null,new Rect(0,0,1400,840));
            bitmap.Render(background);bitmap.Render(content);
            var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output=System.IO.File.Create(imagePath);encoder.Save(output);
        }
        var pane=new FileBrowserPane(true);
        pane.SetAvailable(true);
        pane.ShowListing(new BrowserListing("/Users/test/Downloads",new[]{new BrowserEntry("A very long filename with spaces and café.mov","/Users/test/Downloads/A very long filename with spaces and café.mov",false,8192,null)}));
        pane.Measure(new Size(390,500));pane.Arrange(new Rect(0,0,390,500));pane.UpdateLayout();
        Check(Descendants(pane).OfType<ListView>().Single().Items.Count==1,"File browser renders long Unicode names");
        var list=Descendants(pane).OfType<ListView>().Single();list.SelectedIndex=0;
        Check(pane.HasListing&&pane.SelectedEntries.Count==1,"Loaded pane exposes its selected file");
        pane.SetLoading(true);
        Check(!pane.HasListing&&pane.SelectedEntries.Count==0,"Pending navigation disables both destination and source actions");
        pane.ShowError("That folder cannot be read");
        Check(pane.HasListing&&pane.CurrentPath=="/Users/test/Downloads","Failed navigation retains the last valid destination path");
        pane.SetAvailable(false,"Mac disconnected");
        Check(!pane.HasListing&&pane.SelectedEntries.Count==0,"Disconnect leaves no actionable stale selection");
        pane.SetAvailable(true);
        Check(!pane.HasListing&&pane.SelectedEntries.Count==0,"Reconnect requires a fresh listing before copying");
        Check(BrowserIconCache.GetIcon("clip.mp4",false).IsFrozen&&BrowserIconCache.GetIcon("Projects",true).IsFrozen,"File-type and folder icons are frozen and reusable");
        var historyPane=new FileBrowserPane(true);historyPane.SetAvailable(true);
        historyPane.ShowListing(new BrowserListing("/Users/test",Array.Empty<BrowserEntry>()));
        historyPane.ShowListing(new BrowserListing("/Users/test/Downloads",Array.Empty<BrowserEntry>()));
        historyPane.Measure(new Size(600,500));historyPane.Arrange(new Rect(0,0,600,500));historyPane.UpdateLayout();
        var back=Descendants(historyPane).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Back");
        var forward=Descendants(historyPane).OfType<Button>().Single(b=>AutomationProperties.GetName(b)=="Forward");
        string requested="";historyPane.Navigate+=path=>requested=path;
        Check(back.IsEnabled&&!forward.IsEnabled,"Successful folder navigation creates usable Back history");
        back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(requested=="/Users/test","Back requests the previous actual folder");
        historyPane.ShowError("Folder is temporarily unavailable");
        Check(back.IsEnabled&&!forward.IsEnabled,"Failed Back navigation does not consume history");
        back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        historyPane.ShowListing(new BrowserListing("/Users/test",Array.Empty<BrowserEntry>()));
        Check(!back.IsEnabled&&forward.IsEnabled,"Successful Back navigation enables Forward");
        forward.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(requested=="/Users/test/Downloads","Forward returns to the folder left behind");
        historyPane.ShowListing(new BrowserListing("/Users/test/Downloads",Array.Empty<BrowserEntry>()));
        Check(back.IsEnabled&&!forward.IsEnabled,"Forward commits only after a successful listing");
        Check(!agent.Available,"Layout checks do not start a helper or network connection");
        window.Close();
    }
    static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
        {
            var child=VisualTreeHelper.GetChild(root,i);yield return child;
            foreach(var nested in Descendants(child))yield return nested;
        }
    }
    static void Check(bool condition,string message)
    {if(!condition)throw new Exception(message);Console.WriteLine("PASS "+message);}
}
