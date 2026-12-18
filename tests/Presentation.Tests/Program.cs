using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using MacDow.Core;
using MacDow.Windows;

internal static class Program
{
    [STAThread] static void Main()
    {
        var app=new Application();
        using var source=System.IO.File.OpenRead(System.IO.Path.Combine(AppContext.BaseDirectory,"Theme.xaml"));
        app.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(source));
        var host=new DiscoveredHost("MacBook","192.168.1.2",4433,new string('a',64));
        var combo=new ComboBox{Width=500,DisplayMemberPath="Label",ItemsSource=new[]{host},SelectedIndex=0};
        CheckText(combo,"MacBook (192.168.1.2)","Selected Mac shows its friendly label instead of its internal record");
        var monitor=new MonitorArea("\\\\.\\DISPLAY2",0,0,1920,1080,96,false);
        CheckText(new ComboBox{Width=500,DisplayMemberPath="DisplayName",ItemsSource=new[]{monitor},SelectedIndex=0},"Display 2 - 1920 x 1080","Selected display uses its readable name");
        var main=monitor with{Id="main",Primary=true};
        var left=monitor with{Id="left",Left=-1920};
        var picker=new DisplaySelector();int changes=0;
        picker.MonitorSelected+=_=>changes++;
        picker.Update(new[]{main,left},"main");
        CheckText(picker,"Right","Top-bar display selector renders the physical position in a compact control");
        var selectedText=Descendants(picker).OfType<TextBlock>().Single(t=>t.Text=="Right");
        Check(picker.ActualHeight==24&&selectedText.ActualHeight>12&&selectedText.ActualHeight+picker.Padding.Top+picker.Padding.Bottom<=24,"The selected label fits the 24-pixel top-bar control without vertical clipping");
        Check(picker.IsEnabled&&changes==0,"Populating and synchronizing the picker do not move the app");
        picker.SelectedIndex=0;
        Check(changes==1&&((DisplayChoice)picker.SelectedItem).Monitor.Id=="left","Picking the other screen requests exactly one monitor change");
        picker.Update(new[]{main},"main");
        CheckText(picker,"Display 1 (main)","Removing a display updates the visible selected label");
        Check(!picker.IsEnabled&&changes==1,"Single-display fallback cannot issue a stale selection");
        picker.Update(new[]{main,left,main with{Id="above",Top=-1080}},"above");
        Check(picker.Items.Count==3&&picker.IsEnabled&&((DisplayChoice)picker.SelectedItem).Monitor.Id=="above"&&changes==1,"Hotplug and settings synchronization retain the selected display without callbacks");
        {
            string directory=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"mac-lan-insecure-test-"+Guid.NewGuid().ToString("N"));
            string path=System.IO.Path.Combine(directory,"bar-preferences.json");
            var bar=new TabBar(()=>{},()=>{},()=>{},()=>{},()=>{},_=>{},new Button(),files:()=>{},terminal:()=>{},barPreferences:new BarPreferencesStore(path),filesDropped:_=>{},createAfterEffectsShortcut:()=>{},bundleAfterEffectsProject:()=>{});
            try
            {
                Check(bar.AllowDrop,"The top bar accepts drag-and-drop onto the MacBook tab");
                var surface=Logical(bar).OfType<Border>().Single(b=>b.Name=="Surface");
                Check(bar.AllowsTransparency&&bar.Background is SolidColorBrush{Color.A:0}&&surface.Background is LinearGradientBrush fade&&
                    fade.StartPoint.Y<fade.EndPoint.Y&&fade.GradientStops.Any(s=>s.Offset>0&&s.Offset<1)&&
                    fade.GradientStops.Last().Color.A<fade.GradientStops.First().Color.A,
                    "The bar draws its lower fade inside its own borderless surface");
                Check(bar.Foreground is SolidColorBrush{Color:var ink}&&ink==Glass.Ink.Color,"Bar labels use the light text colour on the dark surface");
                Check(surface.RenderTransform is TranslateTransform{Y:0}&&surface.Opacity==1,"The bar surface starts in place, ready to slide when it auto-hides");
                var barStyle=(Style)Application.Current.FindResource("BarButton");
                Check(Logical(bar).OfType<Button>().All(b=>b.Style==barStyle),"Every top-bar button uses the animated bar style");
                var thumb=Logical(bar).OfType<Border>().Single(b=>b.Width==84&&b.RenderTransform is TranslateTransform);
                var segment=Logical(bar).OfType<Button>().Single(b=>(b.Content as string)=="MacBook");
                Check(((TranslateTransform)thumb.RenderTransform).X==0&&segment.FontWeight==FontWeights.Normal,"The selection pill starts behind the Windows tab");
                bar.SetMode(false);
                Check(((TranslateTransform)thumb.RenderTransform).X==84&&segment.FontWeight==FontWeights.SemiBold,"Switching to MacBook moves the selection pill behind the MacBook tab");
                bar.SetMode(true);
                Check(!bar.InsecureAutoApprove,"The INSECURE switch starts off");
                var insecureButton=Logical(bar).OfType<Button>().FirstOrDefault(b=>(b.Content as string)?.StartsWith("INSECURE")==true);
                Check(insecureButton!=null,"The top bar exposes an INSECURE switch");
                var switchButton=insecureButton!;
                bar.SetInsecureAutoApprove(true);
                Check(bar.InsecureAutoApprove&&(switchButton.Content as string)=="INSECURE ON","Turning INSECURE on marks the bar and allows approvals automatically");
                Check(new BarPreferencesStore(path).LoadInsecureAutoApprove(),"The INSECURE choice is saved for the next launch");
                bar.SetInsecureAutoApprove(false);
                Check(!bar.InsecureAutoApprove&&(switchButton.Content as string)=="INSECURE","Turning INSECURE off restores the asking state");
                var menuHeaders=bar.ContextMenu!.Items.OfType<MenuItem>().Select(i=>i.Header as string).ToList();
                Check(menuHeaders.Contains("After Effects projects (package)…")&&menuHeaders.Contains("Create After Effects shortcut…"),"The More menu exposes the After Effects projects GUI and shortcut actions");
            }
            finally
            {
                bar.Close();
                if(System.IO.Directory.Exists(directory))System.IO.Directory.Delete(directory,true);
            }
        }
        {
            string temp=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"mac-lan-ae-test-"+Guid.NewGuid().ToString("N"));
            try
            {
                string queueDir=System.IO.Path.Combine(temp,"ae-requests");
                AfterEffectsLauncher.Enqueue(Array.Empty<string>(),queueDir);
                AfterEffectsLauncher.Enqueue(new[]{@"C:\clips\intro.mp4",@"C:\clips\edit.aep"},queueDir);
                var drained=AfterEffectsLauncher.Drain(queueDir);
                Check(drained.Count==2&&drained[0].Paths.Count==0&&drained[1].Paths.Count==2&&drained[1].Paths[1].EndsWith("edit.aep"),"The After Effects launcher queues empty and file-bearing --ae requests");
                Check(AfterEffectsLauncher.Drain(queueDir).Count==0,"Draining clears queued --ae requests");

                string icoPath=System.IO.Path.Combine(temp,"ae.ico");
                Check(AfterEffectsLauncher.TryWriteIcon(icoPath)&&System.IO.File.Exists(icoPath)&&System.IO.File.ReadAllBytes(icoPath) is [0,0,1,0,..],"The After Effects shortcut icon renders as a valid ICO file");

                string clip=System.IO.Path.Combine(temp,"clip.mp4");
                System.IO.File.WriteAllText(clip,"bytes");
                using var shared=new SharedFolder(System.IO.Path.Combine(temp,"desktop-shared"),System.IO.Path.Combine(temp,"state.json"));
                string? problem=shared.SendToAfterEffects(new[]{clip});
                Check(problem==null&&shared.Jobs.Count==1&&shared.Jobs[0].Action=="after-effects"&&shared.Jobs[0].SkipLocalCopy,"Dropping onto the MacBook tab queues a direct After Effects upload without local Desktop duplication");
                Check(shared.DirectTransferStatus() is {Text:string text}&&text.Contains("After Effects"),"Direct After Effects transfers report compact top-bar status");
            }
            finally{if(System.IO.Directory.Exists(temp))System.IO.Directory.Delete(temp,true);}
        }
        BrowserLayoutChecks.Run();
        Console.WriteLine("Presentation checks passed; no windows shown, hooks, capture or input.");
        app.Shutdown();
    }
    static void Check(bool value,string name){if(!value)throw new Exception(name);Console.WriteLine("PASS "+name);}
    static void CheckText(ComboBox combo,string expected,string name)
    {
        combo.Style=(Style)Application.Current.FindResource(typeof(ComboBox));
        combo.ApplyTemplate();combo.Measure(new Size(500,100));combo.Arrange(new Rect(0,0,double.IsNaN(combo.Width)?500:combo.Width,double.IsNaN(combo.Height)?100:combo.Height));combo.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
        string[] text=Descendants(combo).OfType<TextBlock>().Select(t=>t.Text).ToArray();
        if(!text.Contains(expected))throw new Exception(name+"; actual: "+string.Join(" | ",text));
        Console.WriteLine("PASS "+name);
    }
    static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
        {
            var child=VisualTreeHelper.GetChild(root,i);yield return child;
            foreach(var item in Descendants(child))yield return item;
        }
    }
    static IEnumerable<DependencyObject> Logical(DependencyObject root)
    {
        foreach(var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach(var nested in Logical(child))yield return nested;
        }
    }
}
