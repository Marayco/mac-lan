using System.IO.Compression;
using System.Text;
using MacDow.Windows;

// Offline checks for the shared folder's file handling. No network, Mac or window.
internal static class SharedFolderChecks
{
    public static void Run()
    {
        int checks=0;
        void Check(bool ok,string why){if(!ok)throw new Exception(why);checks++;Console.WriteLine("PASS "+why);}
        bool Rejects(Action action){try{action();return false;}catch(IOException){return true;}}
        string root=Path.Combine(Path.GetTempPath(),"shared-folder-checks-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var listing=SharedFolderClient.ParseListing(Encoding.UTF8.GetBytes("{\"ok\":true,\"entries\":[{\"name\":\"report.pdf\",\"bytes\":5,\"modified\":\"2026-12-04T10:00:00Z\",\"folder\":false},{\"name\":\"Photos\",\"bytes\":0,\"modified\":\"2026-12-04T10:00:00Z\",\"folder\":true}]}"));
            Check(listing.Count==2&&listing[0].Name=="report.pdf"&&listing[0].Bytes==5&&listing[1].Folder,"a Mac listing becomes shared items");
            Check(Rejects(()=>SharedFolderClient.ParseListing(Encoding.UTF8.GetBytes("{\"entries\":[{\"name\":\"../x\",\"bytes\":1}]}")))&&Rejects(()=>SharedFolderClient.ParseListing(Encoding.UTF8.GetBytes("{\"entries\":[{\"name\":\"a\",\"bytes\":-1}]}"))),"listings with paths or negative sizes are refused");

            string shared=Path.Combine(root,"mac-lan");Directory.CreateDirectory(shared);
            File.WriteAllText(Path.Combine(shared,"report.pdf"),"old");
            string staging=Path.Combine(shared,".mac-lan-a.partial");File.WriteAllText(staging,"new");
            Check(SharedFolderFiles.Publish(staging,shared,"report.pdf",false)=="report (2).pdf"&&File.ReadAllText(Path.Combine(shared,"report.pdf"))=="old","an arriving item never replaces an existing one");

            string archive=Path.Combine(root,"folder.zip");
            using(var zip=ZipFile.Open(archive,ZipArchiveMode.Create))
            {
                using(var writer=new StreamWriter(zip.CreateEntry("Trip/a?.jpg").Open()))writer.Write("abc");
                zip.CreateEntry("Empty/");
            }
            string folder=Path.Combine(shared,".mac-lan-b.partial");
            SharedFolderFiles.Extract(archive,folder,CancellationToken.None);
            Check(File.ReadAllText(Path.Combine(folder,"Trip","a_.jpg"))=="abc"&&Directory.Exists(Path.Combine(folder,"Empty")),"a folder from the Mac is extracted with Windows-safe names");
            Check(SharedFolderFiles.Publish(folder,shared,"Photos",true)=="Photos"&&Directory.Exists(Path.Combine(shared,"Photos","Trip")),"an extracted folder is published under its name");

            string evil=Path.Combine(root,"evil.zip");
            using(var zip=ZipFile.Open(evil,ZipArchiveMode.Create))using(var writer=new StreamWriter(zip.CreateEntry("../outside.txt").Open()))writer.Write("x");
            Check(Rejects(()=>SharedFolderFiles.Extract(evil,Path.Combine(root,"evil-out"),CancellationToken.None))&&!File.Exists(Path.Combine(root,"outside.txt")),"a folder from the Mac cannot write outside its staging folder");

            string source=Path.Combine(root,"source");Directory.CreateDirectory(Path.Combine(source,"inner"));File.WriteAllText(Path.Combine(source,"inner","b.txt"),"b");
            Check(SharedFolderFiles.CopyIn(source,shared,CancellationToken.None)=="source"&&File.ReadAllText(Path.Combine(shared,"source","inner","b.txt"))=="b","a sent folder is copied into this PC's shared folder");
            File.WriteAllText(Path.Combine(root,"note.txt"),"n");
            Check(SharedFolderFiles.CopyIn(Path.Combine(root,"note.txt"),shared,CancellationToken.None)=="note.txt","a sent file is copied into this PC's shared folder");

            var items=SharedFolderFiles.List(shared);
            Check(items.Any(i=>i.Name=="source"&&i.Folder&&i.Bytes==1)&&items.Any(i=>i.Name=="report (2).pdf"&&i.Bytes==3)&&!items.Any(i=>i.Name.StartsWith(".mac-lan-")),"the PC listing sizes folders by their contents and leaves no staging items");

            var bundle=SharedFolderClient.ParseBundleReceipt(Encoding.UTF8.GetBytes("{\"ok\":true,\"bundleName\":\"Edit (Bundle)\",\"bundleDir\":\"/Users/me/Desktop/AE Drive Bundles/Edit (Bundle)\",\"projectFile\":\"Edit.aep\",\"copiedClips\":7,\"missing\":[\"gone.wav\"]}"));
            Check(bundle.BundleName=="Edit (Bundle)"&&bundle.BundleDir.EndsWith("Edit (Bundle)")&&bundle.ProjectFile=="Edit.aep"&&bundle.CopiedClips==7&&bundle.Missing.Count==1&&bundle.Missing[0]=="gone.wav","an After Effects bundle receipt parses cleanly");
            Check(Rejects(()=>SharedFolderClient.ParseBundleReceipt(Encoding.UTF8.GetBytes("{\"ok\":false}"))),"invalid After Effects bundle receipts are refused");
            var aeProjects=SharedFolderClient.ParseAfterEffectsProjects(Encoding.UTF8.GetBytes("{\"ok\":true,\"projects\":[{\"name\":\"3d.aep\",\"path\":\"/Users/me/Desktop/3d.aep\",\"folder\":\"Desktop\",\"bytes\":2048,\"modified\":\"2026-12-08T14:00:00Z\",\"active\":true,\"bundled\":true,\"bundlePath\":\"/Users/me/Desktop/AE Drive Bundles/3d (Bundle)\"}]}"));
            Check(aeProjects.Count==1&&aeProjects[0].Name=="3d.aep"&&aeProjects[0].Active&&aeProjects[0].Bundled&&aeProjects[0].BundlePath.EndsWith("3d (Bundle)"),"scanned Mac After Effects projects parse cleanly");
        }
        finally{try{Directory.Delete(root,true);}catch(IOException){}}
        Console.WriteLine($"{checks} shared folder checks passed.");
    }
}
