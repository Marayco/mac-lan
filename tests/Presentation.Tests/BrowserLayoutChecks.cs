using System.IO;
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
        string sharedRoot=Path.Combine(Path.GetTempPath(),"files-window-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(sharedRoot,"mac-lan"));File.WriteAllText(Path.Combine(sharedRoot,"mac-lan","notes.txt"),"n");
        File.WriteAllText(Path.Combine(sharedRoot,"outside.txt"),"o");
        using(var shared=new SharedFolder(Path.Combine(sharedRoot,"mac-lan"),Path.Combine(sharedRoot,"state.json")))
        {
            var files=new FilesWindow(shared,()=>null,agent);
            Check(files.WindowState==WindowState.Normal&&files.Width<=800&&files.Content is Microsoft.Web.WebView2.Wpf.WebView2,"Files opens as a compact shared-folder window drawn by its page");
            var state=System.Text.Json.JsonSerializer.SerializeToElement(FilesWindow.State(shared));
            var listed=state.GetProperty("items").EnumerateArray().ToArray();
            Check(!state.GetProperty("connected").GetBoolean()&&listed.Length==1&&listed[0].GetProperty("name").GetString()=="notes.txt"&&listed[0].GetProperty("pc").GetBoolean()&&listed[0].GetProperty("mac").ValueKind==System.Text.Json.JsonValueKind.Null,"The page lists this PC's shared items without claiming where the Mac stands");
            Check(shared.Send(new[]{Path.Combine(sharedRoot,"outside.txt")})==null&&shared.Jobs.Count==1&&!shared.Jobs[0].Automatic&&shared.Jobs[0].Text=="Waiting for your Mac","A dropped item waits in the queue until the Mac connects");
            Check(!Descendants(files).OfType<FileBrowserPane>().Any(),"Opening Files does not load the advanced browser");
            files.Close();
        }
        try{Directory.Delete(sharedRoot,true);}catch(IOException){}
        var window=new FileBrowserWindow(null,agent);
        Check(window.WindowState==WindowState.Maximized,"Files opens maximized for both computers");
        Check(window.Width<=Math.Min(1440,SystemParameters.WorkArea.Width)&&window.Height<=Math.Min(900,SystemParameters.WorkArea.Height),"Restored browser fits the work area");
        var content=(FrameworkElement)window.Content;
        foreach(var size in new[]{new Size(704,480),new Size(800,560),new Size(1000,600),new Size(1400,840),new Size(1880,1000)})
        {
            content.Measure(size);content.Arrange(new Rect(size));content.UpdateLayout();
            var panes=Descendants(content).OfType<FileBrowserPane>().ToArray();
            double minPaneWidth=size.Width<1000?280:330;
            Check(panes.Length==2&&panes.All(p=>p.ActualWidth>=minPaneWidth&&p.ActualHeight>=250),$"Two spacious panes fit {size.Width} x {size.Height}");
            var paneBounds=panes.Select(p=>Bounds(p,content)).OrderBy(b=>b.Left).ToArray();
            double gap=paneBounds[1].Left-paneBounds[0].Right;
            Check(gap>=0&&gap<=24,"Only a narrow divider separates the file lists");
            foreach(var browser in panes)
            {
                var bounds=Bounds(browser,content);
                Check(bounds.Left>=0&&bounds.Right<=size.Width+1,"Both panes remain inside the browser at high display scaling");
                var listView=Descendants(browser).OfType<ListView>().Single();
                Check(listView.ActualWidth>=browser.ActualWidth-32,"The file list uses the full pane width");
                var locations=FindButton(browser,"Locations");
                Check(locations.Visibility==Visibility.Visible&&locations.ActualWidth>0,"Locations stays visible at this pane width");
            }
            var copyButtons=Descendants(content).OfType<Button>().Where(b=>b.Content is string s&&s.Contains("Copy to")).ToArray();
            Check(copyButtons.Length==2,"Both copy directions have a dedicated button");
            foreach(var button in copyButtons)
            {
                var bounds=Bounds(button,content);
                Check(bounds.Left>=0&&bounds.Right<=size.Width+1&&bounds.Top>=paneBounds[0].Bottom-1&&bounds.Bottom<=size.Height+1,"Copy controls fit below the panes");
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
        CheckFavoriteNavigation();
        Check(!agent.Available,"Layout checks do not start a helper or network connection");
        window.Close();
    }
    static void CheckFavoriteNavigation()
    {
        string directory=Directory.CreateTempSubdirectory("mac-lan-places-").FullName;
        string file=Path.Combine(directory,"favorites.json");
        try
        {
            var pane=new FileBrowserPane(true,new BrowserFavorites(file));
            pane.SetAvailable(true);
            pane.SetFavoritesScope("mac-a");
            const string folder="/Users/test/Projects";
            var listing=new BrowserListing(folder,[
                new BrowserEntry("cover.png",folder+"/cover.png",false,40,null),
                new BrowserEntry("draft.txt",folder+"/draft.txt",false,60,null)
            ]);
            pane.ShowListing(listing);
            pane.Measure(new Size(390,500));pane.Arrange(new Rect(0,0,390,500));pane.UpdateLayout();
            var locations=FindButton(pane,"Locations");
            var star=FindButton(pane,"Add current folder to favorites");
            string requested="";
            pane.Navigate+=path=>requested=path;
            Click(star);
            Check(AutomationProperties.GetName(star)=="Remove current folder from favorites"&&new BrowserFavorites(file).Get("mac-a").SequenceEqual([folder]),"Starring a folder saves its full path and updates the button");
            Click(star);
            Check(new BrowserFavorites(file).Get("mac-a").Count==0,"Unstarring the open folder removes its shortcut");
            Click(star);
            var filter=Descendants(pane).OfType<TextBox>().Single(t=>AutomationProperties.GetName(t)=="Filter Mac file names");
            var files=Descendants(pane).OfType<ListView>().Single();
            filter.Text="draft";
            files.SelectedIndex=0;
            pane.SetLoading(true);pane.ShowListing(listing);
            Check(filter.Text=="draft"&&files.Items.Count==1&&pane.SelectedEntries.Single().Name=="draft.txt","Refreshing keeps the filter and selection in the same folder");

            pane.ShowListing(new BrowserListing("/Users/test",[]));
            Check(filter.Text.Length==0,"Opening a different folder clears the old filter");
            MenuItem ItemNamed(string name)=>locations.ContextMenu.Items.OfType<MenuItem>().Single(i=>AutomationProperties.GetName(i)==name);
            ItemNamed("Open "+folder).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(requested==folder,"A saved location requests the original folder path");
            pane.ShowError("Folder no longer exists");
            Check(pane.CurrentPath=="/Users/test","An unavailable favorite leaves the current folder open");
            var manage=locations.ContextMenu.Items.OfType<MenuItem>().Single(i=>i.Header is string name&&name.StartsWith("Remove a favorite",StringComparison.Ordinal));
            manage.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            ItemNamed("Remove "+folder+" from favorites").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(new BrowserFavorites(file).Get("mac-a").Count==0&&pane.CurrentPath=="/Users/test","An unavailable favorite can be removed without opening it");
            Click(star);
            pane.SetFavoritesScope("mac-b");
            Check(!pane.HasListing&&!star.IsEnabled&&!locations.ContextMenu.Items.OfType<MenuItem>().Any(i=>AutomationProperties.GetName(i)=="Open /Users/test"),"Switching Macs clears the previous listing and its favorite shortcuts");
            pane.ShowListing(listing);
            pane.SetBusy(true);
            Check(!locations.IsEnabled&&!star.IsEnabled,"Transfers disable folder navigation and favorite edits");
        }
        finally
        {
            Directory.Delete(directory,true);
        }
    }
    static Rect Bounds(FrameworkElement element,FrameworkElement ancestor)=>
        element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));
    static Button FindButton(DependencyObject root,string name)=>
        Descendants(root).OfType<Button>().Single(b=>AutomationProperties.GetName(b)==name);
    static void Click(Button button)=>button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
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
