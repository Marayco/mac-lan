package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

// After Effects handoff and project bundling for macOS.
//
// 1. Uploaded .aep/.aet/.aepx files are placed in their own project folder
//    (Desktop/mac-lan/<ProjectName>/) with a Footage/ folder beside them and
//    opened in After Effects.
// 2. Uploaded clips/audio/folders are automatically moved into <ProjectDir>/Footage/
//    when a saved After Effects project is open, then imported directly into that
//    project so the project folder stays self-contained for Google Drive uploads.
// 3. POST /app/after-effects/bundle collects the open project file and every
//    referenced clip/sequence into one self-contained "<Name> (Bundle)" folder
//    with relinked paths and reveals it in Finder.
//
// If After Effects is unavailable or refuses AppleScript (for example before
// macOS Automation permission is granted), the uploaded item is revealed in
// Finder so nothing is lost.

const (
	transferActionAfterEffects = "after-effects"
	maxAEImportFiles           = 500
	maxAEBundleFiles           = 5000
	// Thresholds for swift cleanup before opening After Effects: any non-protected
	// user app under /Applications, ~/Applications or /System/Applications using at
	// least 5% CPU or 100 MB of memory (summed across its helper processes) is asked
	// to quit cleanly.
	aeCleanupMinCPU   = 5.0
	aeCleanupMinRSSKB = 100 * 1024
)

var (
	aeApplicationsRoot = "/Applications"
	aeHomeOverride     = ""
	aeReadyAttempts    = 12
	aeReadyDelay       = 1500 * time.Millisecond

	runCommandOutput = func(name string, args ...string) ([]byte, error) {
		return exec.Command(name, args...).CombinedOutput()
	}

	aeQueueOnce sync.Once
	aeQueue     chan aeHandoffRequest
)

type aeHandoffRequest struct {
	path   string
	folder bool
	// game, when set, also copies the transfer's videos into Desktop/Edit CLips/<game>/.
	game  string
	batch string
}

type aeProjectManifest struct {
	ProjectFile string            `json:"projectFile"`
	ProjectName string            `json:"projectName"`
	Footage     []aeFootageSource `json:"footage"`
	Missing     []string          `json:"missing"`
}

type aeFootageSource struct {
	ID       int    `json:"id"`
	Path     string `json:"path"`
	Sequence bool   `json:"sequence"`
}

type aeRelinkEntry struct {
	ID       int    `json:"id"`
	Path     string `json:"path"`
	Sequence bool   `json:"sequence"`
}

type aeBundleResult struct {
	OK          bool     `json:"ok"`
	BundleDir   string   `json:"bundleDir"`
	BundleName  string   `json:"bundleName"`
	ProjectFile string   `json:"projectFile"`
	CopiedClips int      `json:"copiedClips"`
	Missing     []string `json:"missing,omitempty"`
}

type aeProjectEntry struct {
	Name       string    `json:"name"`
	Path       string    `json:"path"`
	Folder     string    `json:"folder"`
	Bytes      int64     `json:"bytes"`
	Modified   time.Time `json:"modified"`
	Active     bool      `json:"active"`
	Bundled    bool      `json:"bundled"`
	BundlePath string    `json:"bundlePath,omitempty"`
}

type aeBundleRequest struct {
	ProjectPath string `json:"projectPath"`
	Destination string `json:"destination"` // "drive" (Desktop/AE Drive Bundles) or "beside"
}

type aePathRequest struct {
	Path         string `json:"path"`
	ProjectPath  string `json:"projectPath"`
	Name         string `json:"name"`
	CloseCurrent bool   `json:"closeCurrent"`
}

func isAfterEffectsProject(path string) bool {
	switch strings.ToLower(filepath.Ext(path)) {
	case ".aep", ".aet", ".aepx":
		return true
	default:
		return false
	}
}

// findAfterEffectsApp locates the newest installed Adobe After Effects bundle
// under root (typically /Applications), ignoring Render Engine and launcher
// wrappers so AppleScript DoScript always targets the real After Effects app.
func findAfterEffectsApp(root string) string {
	entries, err := os.ReadDir(root)
	if err != nil {
		return ""
	}
	var candidates []string
	validAEBundle := func(name string) bool {
		lower := strings.ToLower(name)
		return strings.HasSuffix(lower, ".app") &&
			strings.Contains(lower, "after effects") &&
			!strings.Contains(lower, "render engine") &&
			!strings.Contains(lower, "offline") &&
			!strings.Contains(lower, "launcher")
	}
	for _, entry := range entries {
		name := entry.Name()
		lower := strings.ToLower(name)
		if !strings.Contains(lower, "after effects") || !entry.IsDir() {
			continue
		}
		full := filepath.Join(root, name)
		if validAEBundle(name) {
			candidates = append(candidates, full)
			continue
		}
		if strings.HasSuffix(lower, ".app") {
			continue
		}
		nested, err := os.ReadDir(full)
		if err != nil {
			continue
		}
		for _, child := range nested {
			if child.IsDir() && validAEBundle(child.Name()) {
				candidates = append(candidates, filepath.Join(full, child.Name()))
			}
		}
	}
	if len(candidates) == 0 {
		return ""
	}
	// Higher year numbers sort last (e.g. 2025 after 2024).
	sort.Strings(candidates)
	return candidates[len(candidates)-1]
}

// findAfterEffectsLauncher returns a user's custom After Effects launcher bundle
// (for example "/Applications/After Effects 2022 (Offline).app") if one sits in
// /Applications; otherwise it returns appPath itself.
func findAfterEffectsLauncher(root, appPath string) string {
	entries, err := os.ReadDir(root)
	if err != nil {
		return appPath
	}
	var launchers []string
	for _, entry := range entries {
		if !entry.IsDir() {
			continue
		}
		lower := strings.ToLower(entry.Name())
		if strings.HasSuffix(lower, ".app") && strings.Contains(lower, "after effects") && strings.Contains(lower, "offline") {
			launchers = append(launchers, filepath.Join(root, entry.Name()))
		}
	}
	if len(launchers) == 0 {
		return appPath
	}
	sort.Strings(launchers)
	return launchers[len(launchers)-1]
}

func escapeAppleScriptString(value string) string {
	value = strings.ReplaceAll(value, `\`, `\\`)
	return strings.ReplaceAll(value, `"`, `\"`)
}

// buildAfterEffectsImportScript generates ExtendScript that imports one or more
// files into the active After Effects project. All paths are JSON-encoded so
// spaces, quotes and Unicode names never break script syntax.
func buildAfterEffectsImportScript(paths []string, folderName string) (string, error) {
	if len(paths) == 0 {
		return "", errors.New("no files to import")
	}
	encodedPaths, err := json.Marshal(paths)
	if err != nil {
		return "", err
	}
	encodedFolder, err := json.Marshal(folderName)
	if err != nil {
		return "", err
	}
	var b bytes.Buffer
	b.WriteString("(function(){")
	b.WriteString("var paths=")
	b.Write(encodedPaths)
	b.WriteString(";var folderName=")
	b.Write(encodedFolder)
	b.WriteString(";")
	b.WriteString("if(!app.project){app.newProject();}")
	b.WriteString("app.beginUndoGroup(\"mac-lan Import\");")
	b.WriteString("try{")
	b.WriteString("var bin=null;if(folderName){bin=app.project.items.addFolder(folderName);}")
	b.WriteString("for(var i=0;i<paths.length;i++){")
	b.WriteString("var f=new File(paths[i]);if(!f.exists){continue;}")
	b.WriteString("try{var item=app.project.importFile(new ImportOptions(f));if(bin&&item){item.parentFolder=bin;}}catch(e){}")
	b.WriteString("}")
	b.WriteString("}finally{app.endUndoGroup();}")
	b.WriteString("})();")
	return b.String(), nil
}

// buildAfterEffectsManifestScript reads the open After Effects project path (or
// first opens targetProjectPath if non-empty) and writes every file-backed
// FootageItem to outPath as JSON (since AE's AppleScript DoScript returns exit
// code "0" rather than the JS return string).
func buildAfterEffectsManifestScript(targetProjectPath, outPath string) string {
	var openPrefix string
	if targetProjectPath != "" {
		encoded, _ := json.Marshal(targetProjectPath)
		openPrefix = fmt.Sprintf(`var targetPath=%s;
if(app.project&&app.project.file&&app.project.file.fsName!==targetPath){try{app.project.save();}catch(e){}}
if(!app.project||!app.project.file||app.project.file.fsName!==targetPath){app.open(new File(targetPath));}
`, string(encoded))
	}
	encodedOut, _ := json.Marshal(outPath)
	return `(function(){
function esc(s){return '"'+String(s).replace(/\\/g,'\\\\').replace(/"/g,'\\"').replace(/\r/g,'\\r').replace(/\n/g,'\\n').replace(/\t/g,'\\t')+'"';}
function isSeq(item){
  try{
    if(!item.mainSource||item.mainSource.isStill)return false;
    var n=item.file.name.toLowerCase();
    return /\.(png|jpe?g|tiff?|exr|dpx|tga|psd|cin|sgi|iff|bmp)$/.test(n);
  }catch(e){return false;}
}
` + openPrefix + `var payload='{"projectFile":"","projectName":"","footage":[],"missing":[]}';
if(app.project){
  var pf=app.project.file?app.project.file.fsName:"";
  var pname=app.project.file?app.project.file.displayName:"Untitled Project.aep";
  if(pf){try{app.project.save();}catch(e){}}
  var footage=[],missing=[];
  for(var i=1;i<=app.project.numItems;i++){
    var it=app.project.item(i);
    if(!(it instanceof FootageItem))continue;
    try{
      if(it.footageMissing){missing.push(esc(it.name));continue;}
      if(!it.file)continue;
      if(!it.file.exists){missing.push(esc(it.file.fsName));continue;}
      footage.push('{"id":'+it.id+',"path":'+esc(it.file.fsName)+',"sequence":'+(isSeq(it)?'true':'false')+'}');
    }catch(e){}
  }
  payload='{"projectFile":'+esc(pf)+',"projectName":'+esc(pname)+',"footage":['+footage.join(',')+'],"missing":['+missing.join(',')+']}';
}
var outFile=new File(` + string(encodedOut) + `);
outFile.encoding="UTF-8";
if(outFile.open("w")){outFile.write(payload);outFile.close();}
return payload;
})();`
}

// buildAfterEffectsRelinkScript opens the bundled .aep copy (or saves an unsaved
// project straight to bundleProjectPath), relinks every footage item to its copy
// inside Footage/, and saves the bundled project file.
func buildAfterEffectsRelinkScript(bundleProjectPath string, openBundleFirst bool, relinks []aeRelinkEntry) (string, error) {
	encodedProject, err := json.Marshal(bundleProjectPath)
	if err != nil {
		return "", err
	}
	encodedRelinks, err := json.Marshal(relinks)
	if err != nil {
		return "", err
	}
	var b bytes.Buffer
	b.WriteString("(function(){")
	b.WriteString("var bundlePath=")
	b.Write(encodedProject)
	b.WriteString(";var relinks=")
	b.Write(encodedRelinks)
	b.WriteString(";")
	if openBundleFirst {
		b.WriteString("app.open(new File(bundlePath));")
	} else {
		b.WriteString("if(!app.project){app.newProject();}app.project.save(new File(bundlePath));")
	}
	b.WriteString("var byId={};for(var i=1;i<=app.project.numItems;i++){var it=app.project.item(i);if(it instanceof FootageItem){byId[it.id]=it;}}")
	b.WriteString("app.beginUndoGroup(\"mac-lan Bundle\");try{")
	b.WriteString("for(var j=0;j<relinks.length;j++){")
	b.WriteString("var r=relinks[j];var item=byId[r.id];if(!item)continue;")
	b.WriteString("var f=new File(r.path);if(!f.exists)continue;")
	b.WriteString("try{if(r.sequence){item.replaceWithSequence(f,false);}else{item.replace(f);}}catch(e){}")
	b.WriteString("}}finally{app.endUndoGroup();}")
	b.WriteString("app.project.save(new File(bundlePath));")
	b.WriteString("return 'ok';})();")
	return b.String(), nil
}

func collectImportableFiles(root string, isFolder bool) ([]string, string) {
	if !isFolder {
		return []string{root}, ""
	}
	var files []string
	_ = filepath.WalkDir(root, func(current string, entry fs.DirEntry, err error) error {
		if err != nil || current == root {
			return nil
		}
		name := entry.Name()
		if hiddenSharedName(name) || entry.Type()&fs.ModeSymlink != 0 {
			if entry.IsDir() {
				return filepath.SkipDir
			}
			return nil
		}
		if entry.IsDir() {
			return nil
		}
		files = append(files, current)
		if len(files) >= maxAEImportFiles {
			return filepath.SkipAll
		}
		return nil
	})
	sort.Strings(files)
	return files, filepath.Base(root)
}

var errAfterEffectsNotRunning = errors.New("after effects is not running")

func afterEffectsPIDs() []int {
	out, err := runCommandOutput("/bin/ps", "-axo", "pid=,comm=")
	if err != nil {
		return nil
	}
	var pids []int
	for _, line := range strings.Split(string(out), "\n") {
		line = strings.TrimSpace(line)
		if line == "" {
			continue
		}
		sp := strings.IndexAny(line, " \t")
		if sp <= 0 {
			continue
		}
		pid, err := strconv.Atoi(strings.TrimSpace(line[:sp]))
		if err != nil || pid <= 0 {
			continue
		}
		comm := strings.TrimSpace(line[sp:])
		// Match the actual After Effects main executable, never crashpad_handler or Render Engine.
		if strings.HasSuffix(comm, "/Contents/MacOS/After Effects") && !strings.Contains(strings.ToLower(comm), "render engine") {
			pids = append(pids, pid)
		}
	}
	sort.Ints(pids)
	return pids
}

func afterEffectsRunning() bool {
	return len(afterEffectsPIDs()) > 0
}

// deduplicateAfterEffectsInstances terminates any extra duplicate After Effects
// processes so only a single After Effects instance remains open.
func deduplicateAfterEffectsInstances() {
	pids := afterEffectsPIDs()
	if len(pids) <= 1 {
		return
	}
	for _, extra := range pids[1:] {
		_, _ = runCommandOutput("/bin/kill", "-TERM", strconv.Itoa(extra))
	}
	for i := 0; i < 20; i++ {
		if len(afterEffectsPIDs()) <= 1 {
			return
		}
		time.Sleep(150 * time.Millisecond)
	}
}

func waitForAfterEffectsProcess(timeout time.Duration) bool {
	deadline := time.Now().Add(timeout)
	for time.Now().Before(deadline) {
		if afterEffectsRunning() {
			return true
		}
		time.Sleep(250 * time.Millisecond)
	}
	return afterEffectsRunning()
}

// dismissAfterEffectsHomeWindow closes AE's floating "Welcome to After Effects"
// Home window (which has an empty title in macOS System Events) once a project is open.
func dismissAfterEffectsHomeWindow() {
	script := `tell application "System Events"
  repeat with p in (every application process whose name contains "After Effects")
    repeat with w in (every window of p)
      set wn to ""
      try
        set wn to name of w
      end try
      if wn is "" or wn is "Home" or wn contains "Welcome" then
        try
          click (first button of w whose subrole is "AXCloseButton")
        end try
      end if
    end repeat
  end repeat
end tell`
	_, _ = runCommandOutput("/usr/bin/osascript", "-e", script)
}

func launchAfterEffects(appPath string) error {
	deduplicateAfterEffectsInstances()
	target := appPath
	if !afterEffectsRunning() {
		target = findAfterEffectsLauncher(aeApplicationsRoot, appPath)
	}
	_, err := runCommandOutput("/usr/bin/open", "-a", target)
	return err
}

// appBundleFromCommand extracts the enclosing user .app bundle path for real apps
// under /Applications, ~/Applications, or /System/Applications (like Safari, Music,
// Photos). Widgets (.appex / PlugIns) and core system daemons return "".
func appBundleFromCommand(command string) string {
	command = strings.TrimSpace(command)
	if command == "" || strings.Contains(command, ".appex") || strings.Contains(command, "/Contents/PlugIns/") {
		return ""
	}
	allowed := strings.HasPrefix(command, "/Applications/") ||
		strings.HasPrefix(command, "/System/Applications/") ||
		(strings.HasPrefix(command, "/Users/") && strings.Contains(command, "/Applications/"))
	if !allowed {
		return ""
	}
	idx := strings.Index(command, ".app/")
	if idx < 0 {
		if strings.HasSuffix(command, ".app") {
			return command
		}
		return ""
	}
	return command[:idx+4]
}

func isProtectedFromCleanup(appPath string) bool {
	base := strings.ToLower(strings.TrimSuffix(filepath.Base(appPath), ".app"))
	for _, keep := range []string{
		"mac-lan",
		"macdow",
		"after effects",
		"media encoder",
		"creative cloud",
		"adobe desktop",
		"adobe content",
		"adobe genuine",
		"ae timeline",
		"timeline zoom",
		"system settings",
		"system preferences",
		"activity monitor",
	} {
		if strings.Contains(base, keep) {
			return true
		}
	}
	return false
}

type heavyApp struct {
	Path  string
	Name  string
	CPU   float64
	RSSKB int64
}

// parseHeavyUserApps aggregates CPU% and RSS across all helper processes belonging
// to each user .app bundle (e.g. Chrome/Electron renderers) and returns the heavy
// non-protected apps sorted from heaviest to lightest.
func parseHeavyUserApps(psOutput string) []heavyApp {
	byApp := map[string]*heavyApp{}
	for _, line := range strings.Split(psOutput, "\n") {
		line = strings.TrimSpace(line)
		if line == "" {
			continue
		}
		// ps -axo pcpu=,rss=,comm=
		fields := strings.Fields(line)
		if len(fields) < 3 {
			continue
		}
		cpu, err1 := strconv.ParseFloat(fields[0], 64)
		rss, err2 := strconv.ParseInt(fields[1], 10, 64)
		if err1 != nil || err2 != nil {
			continue
		}
		// Reconstruct command preserving spaces (everything after the second field).
		rest := line
		for i := 0; i < 2; i++ {
			rest = strings.TrimLeft(rest, " \t")
			sp := strings.IndexAny(rest, " \t")
			if sp < 0 {
				rest = ""
				break
			}
			rest = rest[sp:]
		}
		appPath := appBundleFromCommand(strings.TrimSpace(rest))
		if appPath == "" || isProtectedFromCleanup(appPath) {
			continue
		}
		entry, ok := byApp[appPath]
		if !ok {
			entry = &heavyApp{Path: appPath, Name: strings.TrimSuffix(filepath.Base(appPath), ".app")}
			byApp[appPath] = entry
		}
		entry.CPU += cpu
		entry.RSSKB += rss
	}
	var heavy []heavyApp
	for _, entry := range byApp {
		if entry.CPU >= aeCleanupMinCPU || entry.RSSKB >= aeCleanupMinRSSKB {
			heavy = append(heavy, *entry)
		}
	}
	sort.Slice(heavy, func(i, j int) bool {
		if heavy[i].RSSKB != heavy[j].RSSKB {
			return heavy[i].RSSKB > heavy[j].RSSKB
		}
		return heavy[i].Name < heavy[j].Name
	})
	return heavy
}

// cleanupHeavyAppsForAfterEffects swiftly asks heavy non-protected user apps to
// quit gracefully before After Effects launches, freeing CPU and memory while
// leaving mac-lan, After Effects, Creative Cloud and macOS processes untouched.
func cleanupHeavyAppsForAfterEffects() []string {
	out, err := runCommandOutput("/bin/ps", "-axo", "pcpu=,rss=,comm=")
	if err != nil {
		return nil
	}
	heavy := parseHeavyUserApps(string(out))
	if len(heavy) == 0 {
		return nil
	}
	var (
		mu     sync.Mutex
		wg     sync.WaitGroup
		closed []string
	)
	for _, app := range heavy {
		wg.Add(1)
		go func(target heavyApp) {
			defer wg.Done()
			script := fmt.Sprintf("ignoring application responses\ntell application \"%s\" to quit\nend ignoring", escapeAppleScriptString(target.Path))
			if _, err := runCommandOutput("/usr/bin/osascript", "-e", script); err == nil {
				mu.Lock()
				closed = append(closed, target.Name)
				mu.Unlock()
			}
		}(app)
	}
	wg.Wait()
	sort.Strings(closed)
	return closed
}

func openInAfterEffects(appPath, filePath string) error {
	_, err := runCommandOutput("/usr/bin/open", "-a", appPath, filePath)
	return err
}

// runAfterEffectsScriptOutput executes ExtendScript in an ALREADY-RUNNING After
// Effects instance. Guarding with `is not running` guarantees AppleScript itself
// never spawns a second copy of After Effects.
func runAfterEffectsScriptOutput(appPath, extendScript string, activate bool) (string, error) {
	act := ""
	if activate {
		act = "activate\n"
	}
	escaped := escapeAppleScriptString(appPath)
	script := fmt.Sprintf("on run argv\nif application \"%s\" is not running then\nreturn \"__NOT_RUNNING__\"\nend if\ntell application \"%s\"\n%sreturn DoScript (item 1 of argv)\nend tell\nend run", escaped, escaped, act)
	out, err := runCommandOutput("/usr/bin/osascript", "-e", script, "--", extendScript)
	trimmed := strings.TrimSpace(string(out))
	if err != nil {
		return trimmed, err
	}
	if trimmed == "__NOT_RUNNING__" {
		return "", errAfterEffectsNotRunning
	}
	return trimmed, nil
}

func runAfterEffectsScript(appPath, extendScript string) error {
	_, err := runAfterEffectsScriptOutput(appPath, extendScript, true)
	return err
}

// parseActiveProjectFromWindowTitle extracts the POSIX path from AE's macOS window
// title, e.g. "Adobe After Effects 2022 - /Users/me/Desktop/Edit/Edit.aep *".
func parseActiveProjectFromWindowTitle(title string) string {
	title = strings.TrimSpace(title)
	idx := strings.Index(title, " - ")
	if idx < 0 {
		return ""
	}
	candidate := strings.TrimSpace(title[idx+3:])
	candidate = strings.TrimSuffix(candidate, " *")
	candidate = strings.TrimSuffix(candidate, "*")
	candidate = strings.TrimSpace(candidate)
	if !filepath.IsAbs(candidate) || !isAfterEffectsProject(candidate) {
		return ""
	}
	return candidate
}

// activeAfterEffectsProjectFile reads the currently open .aep path from After Effects'
// window title via System Events (AE's AppleScript DoScript returns exit code "0"
// instead of the JS expression value).
func activeAfterEffectsProjectFile(appPath string) string {
	script := `tell application "System Events"
  repeat with p in (every application process whose name contains "After Effects")
    repeat with w in (every window of p)
      try
        set wn to name of w
        if wn contains " - /" then return wn
      end try
    end repeat
  end repeat
end tell
return ""`
	out, err := runCommandOutput("/usr/bin/osascript", "-e", script)
	if err != nil {
		return ""
	}
	for _, line := range strings.Split(string(out), "\n") {
		if path := parseActiveProjectFromWindowTitle(line); path != "" {
			if info, statErr := os.Stat(path); statErr == nil && info.Mode().IsRegular() {
				return path
			}
		}
	}
	return ""
}

func uniqueDestination(dir, name string, isFolder bool) (string, error) {
	if err := os.MkdirAll(dir, 0755); err != nil {
		return "", err
	}
	for index := 1; index <= 10000; index++ {
		candidate := uniqueTransferName(name, index, isFolder)
		dest := filepath.Join(dir, candidate)
		if _, err := os.Lstat(dest); errors.Is(err, os.ErrNotExist) {
			return dest, nil
		}
	}
	return "", errors.New("too many items with the same name")
}

// moveItem moves a file or folder into destDir under a collision-free name,
// falling back to copy+remove if src and destDir are on different volumes.
func moveItem(src, destDir string, isFolder bool) (string, error) {
	dest, err := uniqueDestination(destDir, filepath.Base(src), isFolder)
	if err != nil {
		return "", err
	}
	if err := os.Rename(src, dest); err == nil {
		return dest, nil
	}
	if isFolder {
		if err := copyDirectory(src, dest); err != nil {
			_ = os.RemoveAll(dest)
			return "", err
		}
	} else {
		if err := copyRegularFile(src, dest); err != nil {
			_ = os.Remove(dest)
			return "", err
		}
	}
	_ = os.RemoveAll(src)
	return dest, nil
}

func copyRegularFile(src, dest string) error {
	in, err := os.Open(src)
	if err != nil {
		return err
	}
	defer in.Close()
	info, err := in.Stat()
	if err != nil || !info.Mode().IsRegular() {
		return errors.New("not a regular file")
	}
	if err := os.MkdirAll(filepath.Dir(dest), 0755); err != nil {
		return err
	}
	out, err := os.OpenFile(dest, os.O_CREATE|os.O_EXCL|os.O_WRONLY, info.Mode().Perm()|0600)
	if err != nil {
		return err
	}
	_, copyErr := io.Copy(out, in)
	closeErr := out.Close()
	if copyErr != nil {
		_ = os.Remove(dest)
		return copyErr
	}
	if closeErr != nil {
		_ = os.Remove(dest)
		return closeErr
	}
	_ = os.Chtimes(dest, info.ModTime(), info.ModTime())
	return nil
}

func copyDirectory(src, dest string) error {
	count := 0
	return filepath.WalkDir(src, func(current string, entry fs.DirEntry, err error) error {
		if err != nil {
			return err
		}
		rel, err := filepath.Rel(src, current)
		if err != nil {
			return err
		}
		if rel == "." {
			return os.MkdirAll(dest, 0755)
		}
		if hiddenSharedName(entry.Name()) || entry.Type()&fs.ModeSymlink != 0 {
			if entry.IsDir() {
				return filepath.SkipDir
			}
			return nil
		}
		target := filepath.Join(dest, rel)
		if entry.IsDir() {
			return os.MkdirAll(target, 0755)
		}
		if count++; count > maxAEBundleFiles {
			return errors.New("too many files to bundle")
		}
		return copyRegularFile(current, target)
	})
}

// wrapProjectInFolder puts an uploaded .aep/.aet/.aepx into its own folder
// alongside an empty Footage/ subfolder so subsequent dropped clips automatically
// land beside the project file for clean Google Drive uploads.
func wrapProjectInFolder(projectPath string) string {
	parent := filepath.Dir(projectPath)
	base := filepath.Base(projectPath)
	stem := strings.TrimSuffix(base, filepath.Ext(base))
	if stem == "" {
		stem = "After Effects Project"
	}
	projectDir, err := uniqueDestination(parent, stem, true)
	if err != nil {
		return projectPath
	}
	if err := os.MkdirAll(filepath.Join(projectDir, "Footage"), 0755); err != nil {
		return projectPath
	}
	target := filepath.Join(projectDir, base)
	if err := os.Rename(projectPath, target); err != nil {
		_ = os.RemoveAll(projectDir)
		return projectPath
	}
	return target
}

// placeNextToActiveProject moves a newly uploaded clip or folder into
// <ActiveProjectDir>/Footage/ when the open After Effects project is saved on disk.
func placeNextToActiveProject(itemPath string, isFolder bool, activeProject string) string {
	if activeProject == "" {
		return itemPath
	}
	projDir := filepath.Dir(activeProject)
	if info, err := os.Stat(projDir); err != nil || !info.IsDir() {
		return itemPath
	}
	footageDir := filepath.Join(projDir, "Footage")
	// Already inside the project's Footage folder.
	if cleanParent := filepath.Clean(filepath.Dir(itemPath)); cleanParent == filepath.Clean(footageDir) {
		return itemPath
	}
	moved, err := moveItem(itemPath, footageDir, isFolder)
	if err != nil {
		return itemPath
	}
	return moved
}

func openProjectInSingleAfterEffects(appPath, projectPath string, closeCurrent bool) error {
	deduplicateAfterEffectsInstances()
	encodedPath, err := json.Marshal(projectPath)
	if err != nil {
		return err
	}
	closeClause := `if(app.project&&app.project.file&&app.project.file.fsName!==p){try{app.project.save();}catch(e){}}`
	if closeCurrent {
		closeClause = `if(app.project){if(app.project.file){try{app.project.save();}catch(e){}}try{app.project.close(CloseOptions.DO_NOT_SAVE_CHANGES);}catch(e){}}`
	}
	script := fmt.Sprintf("(function(){var p=%s;%sif(!app.project||!app.project.file||app.project.file.fsName!==p){app.open(new File(p));}return 'ok';})();", string(encodedPath), closeClause)
	wasRunning := afterEffectsRunning()
	launcher := findAfterEffectsLauncher(aeApplicationsRoot, appPath)
	if !wasRunning {
		if err := launchAfterEffects(appPath); err != nil {
			return err
		}
		waitForAfterEffectsProcess(15 * time.Second)
	}
	attempts := 1
	if !wasRunning {
		attempts = aeReadyAttempts
		if attempts < 1 {
			attempts = 1
		}
	}
	for attempt := 0; attempt < attempts; attempt++ {
		if attempt > 0 {
			time.Sleep(aeReadyDelay)
		}
		if _, err := runAfterEffectsScriptOutput(appPath, script, true); err == nil {
			dismissAfterEffectsHomeWindow()
			return nil
		}
	}
	// Only fall back to `open -a` when already running or when there is no separate
	// offline launcher wrapper (avoids ever spawning a second After Effects instance).
	if wasRunning || launcher == appPath {
		if err := openInAfterEffects(appPath, projectPath); err != nil {
			return err
		}
		dismissAfterEffectsHomeWindow()
		return nil
	}
	return errors.New("After Effects launched, but did not respond to open the project")
}

func handoffToAfterEffects(path string, isFolder bool) bool {
	_, ok := handoffToAfterEffectsPath(path, isFolder)
	return ok
}

// handoffToAfterEffectsPath also returns where the item is afterwards: moved into
// the open project's Footage folder, wrapped in its own project folder, or unchanged.
func handoffToAfterEffectsPath(path string, isFolder bool) (string, bool) {
	appPath := findAfterEffectsApp(aeApplicationsRoot)
	if appPath == "" {
		revealInFinder(path)
		return path, false
	}
	if !isFolder && isAfterEffectsProject(path) {
		projectPath := wrapProjectInFolder(path)
		if openProjectInSingleAfterEffects(appPath, projectPath, false) == nil {
			return projectPath, true
		}
		revealInFinder(projectPath)
		return projectPath, false
	}
	wasRunning := afterEffectsRunning()
	if !wasRunning {
		if launchAfterEffects(appPath) != nil {
			revealInFinder(path)
			return path, false
		}
		waitForAfterEffectsProcess(15 * time.Second)
	}
	// If AE is already open with a saved .aep, put the clip right into <ProjectDir>/Footage/
	// before importing so the project folder stays complete (clips + pf together).
	if wasRunning {
		if activeProject := activeAfterEffectsProjectFile(appPath); activeProject != "" {
			path = placeNextToActiveProject(path, isFolder, activeProject)
		}
	}
	files, folderName := collectImportableFiles(path, isFolder)
	if len(files) == 0 {
		revealInFinder(path)
		return path, false
	}
	extendScript, err := buildAfterEffectsImportScript(files, folderName)
	if err != nil {
		revealInFinder(path)
		return path, false
	}
	attempts := 1
	if !wasRunning {
		attempts = aeReadyAttempts
		if attempts < 1 {
			attempts = 1
		}
	}
	for attempt := 0; attempt < attempts; attempt++ {
		if attempt > 0 {
			time.Sleep(aeReadyDelay)
		}
		if runAfterEffectsScript(appPath, extendScript) == nil {
			dismissAfterEffectsHomeWindow()
			return path, true
		}
	}
	revealInFinder(path)
	return path, false
}

func aeUserHome() string {
	if aeHomeOverride != "" {
		return aeHomeOverride
	}
	home, _ := os.UserHomeDir()
	return home
}

func aeDriveBundlesDir() string {
	home := aeUserHome()
	if home == "" {
		return ""
	}
	return filepath.Join(home, "Desktop", "AE Drive Bundles")
}

// safeHomePath checks that candidate is an absolute path inside the Mac user's
// home directory (or defaultRoot) with no symlink escape.
func safeHomePath(candidate, defaultRoot string) (string, bool) {
	candidate = strings.TrimSpace(candidate)
	if candidate == "" || !filepath.IsAbs(candidate) {
		return "", false
	}
	clean := filepath.Clean(candidate)
	resolved, err := filepath.EvalSymlinks(clean)
	if err != nil {
		return "", false
	}
	var allowedRoots []string
	if home := aeUserHome(); home != "" {
		if r, err := filepath.EvalSymlinks(home); err == nil {
			allowedRoots = append(allowedRoots, r)
		} else {
			allowedRoots = append(allowedRoots, filepath.Clean(home))
		}
	}
	if defaultRoot != "" {
		if r, err := filepath.EvalSymlinks(defaultRoot); err == nil {
			allowedRoots = append(allowedRoots, r)
		} else {
			allowedRoots = append(allowedRoots, filepath.Clean(defaultRoot))
		}
	}
	for _, root := range allowedRoots {
		rel, err := filepath.Rel(root, resolved)
		if err == nil && rel != ".." && !strings.HasPrefix(rel, ".."+string(filepath.Separator)) {
			return resolved, true
		}
	}
	return "", false
}

func skipScanDirName(name string) bool {
	if name == "" || strings.HasPrefix(name, ".") {
		return true
	}
	lower := strings.ToLower(name)
	if strings.HasSuffix(lower, ".app") || strings.HasSuffix(lower, ".framework") || strings.HasSuffix(lower, ".photoslibrary") || strings.HasSuffix(lower, ".fcpbundle") {
		return true
	}
	if strings.Contains(lower, "auto-save") || lower == "node_modules" || lower == "library" || lower == ".trash" {
		return true
	}
	return false
}

func findExistingBundleFor(projectPath, stem, driveDir string) string {
	parent := filepath.Dir(projectPath)
	if strings.Contains(strings.ToLower(filepath.Base(parent)), "(bundle)") {
		return parent
	}
	candidates := []string{}
	if driveDir != "" {
		candidates = append(candidates, filepath.Join(driveDir, stem+" (Bundle)"))
	}
	candidates = append(candidates, filepath.Join(parent, stem+" (Bundle)"))
	if strings.EqualFold(filepath.Base(parent), stem) {
		candidates = append(candidates, filepath.Join(filepath.Dir(parent), stem+" (Bundle)"))
	}
	for _, dir := range candidates {
		if info, err := os.Stat(dir); err == nil && info.IsDir() {
			return dir
		}
	}
	return ""
}

// scanAfterEffectsProjects walks the user's common working folders on the Mac
// (Desktop, Documents, Movies, Downloads) and returns every .aep/.aet/.aepx
// sorted newest first, tagging the currently open project and any existing bundles.
func scanAfterEffectsProjects(defaultRoot string) ([]aeProjectEntry, string) {
	home := aeUserHome()
	driveDir := aeDriveBundlesDir()
	roots := []string{}
	if home != "" {
		for _, sub := range []string{"Desktop", "Documents", "Movies", "Downloads"} {
			candidate := filepath.Join(home, sub)
			if info, err := os.Stat(candidate); err == nil && info.IsDir() {
				roots = append(roots, candidate)
			}
		}
	}
	if defaultRoot != "" {
		if info, err := os.Stat(defaultRoot); err == nil && info.IsDir() {
			alreadyCovered := false
			for _, r := range roots {
				if rel, err := filepath.Rel(r, defaultRoot); err == nil && rel != ".." && !strings.HasPrefix(rel, ".."+string(filepath.Separator)) {
					alreadyCovered = true
					break
				}
			}
			if !alreadyCovered {
				roots = append(roots, defaultRoot)
			}
		}
	}

	var activeProject string
	if appPath := findAfterEffectsApp(aeApplicationsRoot); appPath != "" && afterEffectsRunning() {
		activeProject = filepath.Clean(activeAfterEffectsProjectFile(appPath))
	}

	seen := map[string]bool{}
	entries := []aeProjectEntry{}
	const maxProjects = 500
	const maxDepth = 8

	for _, root := range roots {
		_ = filepath.WalkDir(root, func(current string, entry fs.DirEntry, err error) error {
			if err != nil {
				return nil
			}
			if current != root {
				if entry.Type()&fs.ModeSymlink != 0 {
					if entry.IsDir() {
						return filepath.SkipDir
					}
					return nil
				}
				if entry.IsDir() {
					if skipScanDirName(entry.Name()) {
						return filepath.SkipDir
					}
					// Skip scanning inside already-created bundle copies so users don't see duplicates.
					if driveDir != "" && filepath.Clean(current) == filepath.Clean(driveDir) {
						return filepath.SkipDir
					}
					if strings.Contains(strings.ToLower(entry.Name()), "(bundle)") {
						return filepath.SkipDir
					}
					if rel, rerr := filepath.Rel(root, current); rerr == nil && strings.Count(filepath.ToSlash(rel), "/") >= maxDepth {
						return filepath.SkipDir
					}
					return nil
				}
			}
			if entry.IsDir() || !isAfterEffectsProject(entry.Name()) || hiddenSharedName(entry.Name()) {
				return nil
			}
			clean := filepath.Clean(current)
			if seen[clean] {
				return nil
			}
			seen[clean] = true
			info, ierr := entry.Info()
			if ierr != nil || !info.Mode().IsRegular() {
				return nil
			}
			folder := filepath.Dir(clean)
			if home != "" {
				if rel, rerr := filepath.Rel(home, folder); rerr == nil && !strings.HasPrefix(rel, "..") {
					folder = filepath.ToSlash(rel)
				}
			}
			stem := strings.TrimSuffix(entry.Name(), filepath.Ext(entry.Name()))
			bundlePath := findExistingBundleFor(clean, stem, driveDir)
			entries = append(entries, aeProjectEntry{
				Name:       entry.Name(),
				Path:       clean,
				Folder:     folder,
				Bytes:      info.Size(),
				Modified:   info.ModTime().UTC(),
				Active:     activeProject != "" && clean == activeProject,
				Bundled:    bundlePath != "",
				BundlePath: bundlePath,
			})
			if len(entries) >= maxProjects {
				return filepath.SkipAll
			}
			return nil
		})
	}
	sort.Slice(entries, func(i, j int) bool {
		if entries[i].Active != entries[j].Active {
			return entries[i].Active
		}
		if !entries[i].Modified.Equal(entries[j].Modified) {
			return entries[i].Modified.After(entries[j].Modified)
		}
		return strings.ToLower(entries[i].Name) < strings.ToLower(entries[j].Name)
	})
	return entries, activeProject
}

// bundleAfterEffectsProject gathers the open .aep (or a specified targetProjectPath)
// and every clip/sequence it uses into a single self-contained "<Project> (Bundle)"
// folder with relinked paths.
func bundleAfterEffectsProject(defaultRoot, targetProjectPath, destination string) (aeBundleResult, int, string) {
	appPath := findAfterEffectsApp(aeApplicationsRoot)
	if appPath == "" {
		return aeBundleResult{}, http.StatusNotFound, "Adobe After Effects was not found in /Applications on this Mac."
	}
	if targetProjectPath != "" {
		safe, ok := safeHomePath(targetProjectPath, defaultRoot)
		if !ok || !isAfterEffectsProject(safe) {
			return aeBundleResult{}, http.StatusBadRequest, "Choose a valid .aep project file on this Mac."
		}
		targetProjectPath = safe
	}
	wasRunning := afterEffectsRunning()
	if !wasRunning {
		if targetProjectPath == "" {
			return aeBundleResult{}, http.StatusConflict, "Open your project in After Effects first, or pick a project from the list to package."
		}
		if launchAfterEffects(appPath) != nil {
			return aeBundleResult{}, http.StatusInternalServerError, "The Mac could not open Adobe After Effects."
		}
		waitForAfterEffectsProcess(15 * time.Second)
	}
	tempManifest, err := os.CreateTemp("", "maclan-ae-manifest-*.json")
	if err != nil {
		return aeBundleResult{}, http.StatusInternalServerError, "Could not prepare a temporary manifest file on this Mac."
	}
	manifestPath := tempManifest.Name()
	_ = tempManifest.Close()
	defer os.Remove(manifestPath)

	manifestScript := buildAfterEffectsManifestScript(targetProjectPath, manifestPath)
	attempts := 1
	if !wasRunning {
		attempts = aeReadyAttempts
		if attempts < 1 {
			attempts = 1
		}
	}
	var raw string
	for attempt := 0; attempt < attempts; attempt++ {
		if attempt > 0 {
			time.Sleep(aeReadyDelay)
		}
		out, runErr := runAfterEffectsScriptOutput(appPath, manifestScript, false)
		err = runErr
		if runErr == nil {
			if data, readErr := os.ReadFile(manifestPath); readErr == nil && len(bytes.TrimSpace(data)) > 0 {
				raw = strings.TrimSpace(string(data))
				break
			}
			if strings.HasPrefix(strings.TrimSpace(out), "{") {
				raw = strings.TrimSpace(out)
				break
			}
			break
		}
	}
	if err != nil {
		return aeBundleResult{}, http.StatusBadGateway, "After Effects did not respond. Allow mac-lan under System Settings > Privacy & Security > Automation, and close any open After Effects dialog."
	}
	if raw == "" {
		return aeBundleResult{}, http.StatusBadGateway, "In After Effects, turn on Preferences > Scripting & Expressions > Allow Scripts to Write Files and Access Network, then try packaging again."
	}
	var manifest aeProjectManifest
	if err := json.Unmarshal([]byte(raw), &manifest); err != nil {
		return aeBundleResult{}, http.StatusBadGateway, "Could not read the After Effects project."
	}
	projectName := strings.TrimSpace(manifest.ProjectName)
	if projectName == "" {
		projectName = "Untitled Project.aep"
	}
	if !isAfterEffectsProject(projectName) {
		projectName += ".aep"
	}
	stem := strings.TrimSuffix(projectName, filepath.Ext(projectName))
	if stem == "" {
		stem = "Untitled Project"
	}
	parentDir := defaultRoot
	if strings.EqualFold(destination, "drive") {
		if driveDir := aeDriveBundlesDir(); driveDir != "" {
			parentDir = driveDir
		}
	} else if manifest.ProjectFile != "" {
		if dir := filepath.Dir(manifest.ProjectFile); dir != "" && dir != "." {
			if strings.EqualFold(filepath.Base(dir), stem) {
				if outer := filepath.Dir(dir); outer != "" && outer != "." {
					parentDir = outer
				}
			} else {
				parentDir = dir
			}
		}
	}
	bundleDir, err := uniqueDestination(parentDir, stem+" (Bundle)", true)
	if err != nil {
		return aeBundleResult{}, http.StatusInternalServerError, "Could not create the project bundle folder."
	}
	footageDir := filepath.Join(bundleDir, "Footage")
	if err := os.MkdirAll(footageDir, 0755); err != nil {
		return aeBundleResult{}, http.StatusInternalServerError, "Could not create the bundle Footage folder."
	}
	bundleProjectPath := filepath.Join(bundleDir, projectName)
	openBundleFirst := false
	if manifest.ProjectFile != "" {
		if err := copyRegularFile(manifest.ProjectFile, bundleProjectPath); err != nil {
			_ = os.RemoveAll(bundleDir)
			return aeBundleResult{}, http.StatusInternalServerError, "Could not copy the After Effects project file into the bundle."
		}
		openBundleFirst = true
	}

	copiedBySource := map[string]string{}
	copiedSeqDirs := map[string]string{}
	relinks := make([]aeRelinkEntry, 0, len(manifest.Footage))
	missing := append([]string(nil), manifest.Missing...)

	for _, item := range manifest.Footage {
		src := filepath.Clean(item.Path)
		if src == "" || src == "." {
			continue
		}
		if item.Sequence {
			srcDir := filepath.Dir(src)
			destDir, ok := copiedSeqDirs[srcDir]
			if !ok {
				candidate, err := uniqueDestination(footageDir, filepath.Base(srcDir), true)
				if err != nil || copyDirectory(srcDir, candidate) != nil {
					missing = append(missing, src)
					continue
				}
				destDir = candidate
				copiedSeqDirs[srcDir] = destDir
			}
			relinks = append(relinks, aeRelinkEntry{
				ID:       item.ID,
				Path:     filepath.Join(destDir, filepath.Base(src)),
				Sequence: true,
			})
			continue
		}
		destPath, ok := copiedBySource[src]
		if !ok {
			candidate, err := uniqueDestination(footageDir, filepath.Base(src), false)
			if err != nil || copyRegularFile(src, candidate) != nil {
				missing = append(missing, src)
				continue
			}
			destPath = candidate
			copiedBySource[src] = destPath
		}
		relinks = append(relinks, aeRelinkEntry{
			ID:       item.ID,
			Path:     destPath,
			Sequence: false,
		})
	}

	relinkScript, err := buildAfterEffectsRelinkScript(bundleProjectPath, openBundleFirst, relinks)
	if err != nil {
		_ = os.RemoveAll(bundleDir)
		return aeBundleResult{}, http.StatusInternalServerError, "Could not prepare the relink script."
	}
	if _, err := runAfterEffectsScriptOutput(appPath, relinkScript, true); err != nil {
		_ = os.RemoveAll(bundleDir)
		return aeBundleResult{}, http.StatusBadGateway, "Copied clips, but After Effects could not relink and save the bundled project."
	}
	revealInFinder(bundleDir)
	return aeBundleResult{
		OK:          true,
		BundleDir:   bundleDir,
		BundleName:  filepath.Base(bundleDir),
		ProjectFile: projectName,
		CopiedClips: len(copiedBySource) + len(copiedSeqDirs),
		Missing:     missing,
	}, http.StatusOK, ""
}

// buildAfterEffectsNewProjectScript starts a fresh project in After Effects
// (saving & closing any currently open project first) and optionally saves the
// new .aep directly to savePath so its Footage/ folder is ready from the first clip.
func buildAfterEffectsNewProjectScript(savePath string, closeCurrent bool) (string, error) {
	encodedSave, err := json.Marshal(savePath)
	if err != nil {
		return "", err
	}
	var b bytes.Buffer
	b.WriteString("(function(){")
	b.WriteString("var savePath=")
	b.Write(encodedSave)
	b.WriteString(";")
	if closeCurrent {
		b.WriteString("if(app.project){if(app.project.file){try{app.project.save();}catch(e){}}try{app.project.close(CloseOptions.DO_NOT_SAVE_CHANGES);}catch(e){}}")
	} else {
		b.WriteString("if(app.project&&app.project.file){try{app.project.save();}catch(e){}}")
	}
	b.WriteString("app.newProject();")
	b.WriteString("if(savePath){app.project.save(new File(savePath));}")
	b.WriteString("return 'ok';})();")
	return b.String(), nil
}

func sanitizeProjectName(raw string) string {
	raw = strings.TrimSpace(raw)
	raw = strings.TrimSuffix(raw, ".aep")
	raw = strings.TrimSuffix(raw, ".AEP")
	var b strings.Builder
	for _, r := range raw {
		if r < 32 || strings.ContainsRune(`/\:*?"<>|`, r) {
			b.WriteRune(' ')
		} else {
			b.WriteRune(r)
		}
	}
	cleaned := strings.TrimSpace(strings.Join(strings.Fields(b.String()), " "))
	if len(cleaned) > 120 {
		cleaned = strings.TrimSpace(cleaned[:120])
	}
	return cleaned
}

func createNewAfterEffectsProject(defaultRoot, requestedName string, closeCurrent bool) (string, string, []string, int, string) {
	appPath := findAfterEffectsApp(aeApplicationsRoot)
	if appPath == "" {
		return "", "", nil, http.StatusNotFound, "Adobe After Effects was not found in /Applications on this Mac."
	}
	closed := cleanupHeavyAppsForAfterEffects()
	deduplicateAfterEffectsInstances()
	appName := strings.TrimSuffix(filepath.Base(appPath), ".app")
	wasRunning := afterEffectsRunning()
	if !wasRunning {
		if err := launchAfterEffects(appPath); err != nil {
			return "", "", closed, http.StatusInternalServerError, "The Mac could not open Adobe After Effects."
		}
		waitForAfterEffectsProcess(15 * time.Second)
	}

	safeName := sanitizeProjectName(requestedName)
	var savePath string
	if safeName != "" {
		baseRoot := defaultRoot
		if home := aeUserHome(); home != "" {
			baseRoot = filepath.Join(home, "Desktop", "AE Projects")
		}
		projectDir, err := uniqueDestination(baseRoot, safeName, true)
		if err != nil {
			return "", "", closed, http.StatusInternalServerError, "Could not create the project folder on this Mac."
		}
		if err := os.MkdirAll(filepath.Join(projectDir, "Footage"), 0755); err != nil {
			return "", "", closed, http.StatusInternalServerError, "Could not create the project Footage folder on this Mac."
		}
		savePath = filepath.Join(projectDir, safeName+".aep")
	}

	script, err := buildAfterEffectsNewProjectScript(savePath, closeCurrent)
	if err != nil {
		return appName, "", closed, http.StatusInternalServerError, "Could not prepare the new project script."
	}
	attempts := 1
	if !wasRunning {
		attempts = aeReadyAttempts
		if attempts < 1 {
			attempts = 1
		}
	}
	for attempt := 0; attempt < attempts; attempt++ {
		if attempt > 0 {
			time.Sleep(aeReadyDelay)
		}
		if _, err := runAfterEffectsScriptOutput(appPath, script, true); err == nil {
			dismissAfterEffectsHomeWindow()
			return appName, savePath, closed, http.StatusOK, ""
		}
	}
	dismissAfterEffectsHomeWindow()
	return appName, savePath, closed, http.StatusOK, ""
}

// queueAfterEffectsHandoff runs After Effects imports serially in the background
// so multi-file drops finish uploading quickly and never overlap AppleScript calls.
var queueAfterEffectsHandoff = func(path string, isFolder bool) {
	enqueueAfterEffects(aeHandoffRequest{path: path, folder: isFolder})
}

// queueGameClipHandoff is the same handoff for a transfer that also names a game.
var queueGameClipHandoff = func(req aeHandoffRequest) { enqueueAfterEffects(req) }

func enqueueAfterEffects(req aeHandoffRequest) {
	aeQueueOnce.Do(func() {
		aeQueue = make(chan aeHandoffRequest, 64)
		go func() {
			for req := range aeQueue {
				runAfterEffectsRequest(req)
			}
		}()
	})
	select {
	case aeQueue <- req:
	default:
		go runAfterEffectsRequest(req)
	}
}

// runAfterEffectsRequest imports the item first, then copies its videos into the
// chosen game folder from wherever the import left them, so the project keeps
// referring to its own Footage copy.
func runAfterEffectsRequest(req aeHandoffRequest) {
	final, _ := handoffToAfterEffectsPath(req.path, req.folder)
	if req.game != "" {
		organizeTransferredClips(final, req.game, req.batch)
	}
}

func (t *transferReceiver) serveAfterEffects(w http.ResponseWriter, r *http.Request, peerAllowed func(string) bool) {
	if !t.authorized(r, peerAllowed) {
		transferError(w, http.StatusForbidden, "Pair with this Mac before using After Effects tools.")
		return
	}
	w.Header().Set("Cache-Control", "no-store")
	switch {
	case r.URL.Path == "/app/after-effects/projects" && r.Method == http.MethodGet:
		entries, active := scanAfterEffectsProjects(t.root)
		pids := afterEffectsPIDs()
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(map[string]any{
			"ok":            true,
			"driveFolder":   "Desktop/AE Drive Bundles",
			"activeProject": active,
			"aeRunning":     len(pids) > 0,
			"aeInstances":   len(pids),
			"projects":      entries,
		})
	case r.URL.Path == "/app/after-effects" && r.Method == http.MethodPost:
		appPath := findAfterEffectsApp(aeApplicationsRoot)
		if appPath == "" {
			transferError(w, http.StatusNotFound, "Adobe After Effects was not found in /Applications on this Mac.")
			return
		}
		closed := cleanupHeavyAppsForAfterEffects()
		if err := launchAfterEffects(appPath); err != nil {
			transferError(w, http.StatusInternalServerError, "The Mac could not open Adobe After Effects.")
			return
		}
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(map[string]any{
			"ok":     true,
			"app":    strings.TrimSuffix(filepath.Base(appPath), ".app"),
			"closed": closed,
		})
	case r.URL.Path == "/app/after-effects/new-project" && r.Method == http.MethodPost:
		var req aePathRequest
		if r.Body != nil {
			_ = json.NewDecoder(io.LimitReader(r.Body, 16*1024)).Decode(&req)
		}
		appName, projectPath, closed, status, message := createNewAfterEffectsProject(t.root, req.Name, req.CloseCurrent)
		if status != http.StatusOK {
			transferError(w, status, message)
			return
		}
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(map[string]any{
			"ok":          true,
			"app":         appName,
			"projectPath": projectPath,
			"closed":      closed,
		})
	case r.URL.Path == "/app/after-effects/open-project" && r.Method == http.MethodPost:
		var req aePathRequest
		if r.Body != nil {
			_ = json.NewDecoder(io.LimitReader(r.Body, 16*1024)).Decode(&req)
		}
		target := req.ProjectPath
		if target == "" {
			target = req.Path
		}
		safe, ok := safeHomePath(target, t.root)
		if !ok || !isAfterEffectsProject(safe) {
			transferError(w, http.StatusBadRequest, "Choose a valid After Effects project file on this Mac.")
			return
		}
		appPath := findAfterEffectsApp(aeApplicationsRoot)
		if appPath == "" {
			transferError(w, http.StatusNotFound, "Adobe After Effects was not found in /Applications on this Mac.")
			return
		}
		closed := cleanupHeavyAppsForAfterEffects()
		if err := openProjectInSingleAfterEffects(appPath, safe, req.CloseCurrent); err != nil {
			transferError(w, http.StatusInternalServerError, "The Mac could not open that project in After Effects.")
			return
		}
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(map[string]any{
			"ok":     true,
			"app":    strings.TrimSuffix(filepath.Base(appPath), ".app"),
			"closed": closed,
		})
	case r.URL.Path == "/app/after-effects/reveal" && r.Method == http.MethodPost:
		var req aePathRequest
		if r.Body != nil {
			_ = json.NewDecoder(io.LimitReader(r.Body, 16*1024)).Decode(&req)
		}
		if strings.TrimSpace(req.Path) == "" {
			driveDir := aeDriveBundlesDir()
			if driveDir == "" {
				driveDir = t.root
			}
			_ = os.MkdirAll(driveDir, 0755)
			openInFinder(driveDir)
			w.WriteHeader(http.StatusNoContent)
			return
		}
		safe, ok := safeHomePath(req.Path, t.root)
		if !ok {
			transferError(w, http.StatusNotFound, "That folder or project is no longer on this Mac.")
			return
		}
		revealInFinder(safe)
		w.WriteHeader(http.StatusNoContent)
	case r.URL.Path == "/app/after-effects/bundle" && r.Method == http.MethodPost:
		if err := secureTransferRoot(t.root); err != nil {
			sharedFolderUnavailable(w)
			return
		}
		var req aeBundleRequest
		if r.Body != nil {
			_ = json.NewDecoder(io.LimitReader(r.Body, 16*1024)).Decode(&req)
		}
		result, status, message := bundleAfterEffectsProject(t.root, req.ProjectPath, req.Destination)
		if status != http.StatusOK {
			transferError(w, status, message)
			return
		}
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(result)
	default:
		transferError(w, http.StatusNotFound, "Unknown After Effects request.")
	}
}
