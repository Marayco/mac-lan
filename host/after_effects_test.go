package main

import (
	"bytes"
	"encoding/base64"
	"encoding/json"
	"errors"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestFindAfterEffectsAppPicksNewestVersion(t *testing.T) {
	root := t.TempDir()
	for _, rel := range []string{
		"Adobe After Effects 2022/Adobe After Effects 2022.app",
		"Adobe After Effects 2022/Adobe After Effects Render Engine 2022.app",
		"After Effects 2022 (Offline).app",
		"Adobe After Effects 2025/Adobe After Effects 2025.app",
		"Adobe After Effects 2025/Adobe After Effects Render Engine 2025.app",
		"Adobe After Effects 2024/Adobe After Effects 2024.app",
		"Safari.app",
	} {
		if err := os.MkdirAll(filepath.Join(root, filepath.FromSlash(rel)), 0755); err != nil {
			t.Fatal(err)
		}
	}
	got := findAfterEffectsApp(root)
	want := filepath.Join(root, "Adobe After Effects 2025", "Adobe After Effects 2025.app")
	if got != want {
		t.Fatalf("got %q, want %q", got, want)
	}
	if launcher := findAfterEffectsLauncher(root, got); launcher != filepath.Join(root, "After Effects 2022 (Offline).app") {
		t.Fatalf("expected offline launcher, got %q", launcher)
	}
}

func TestBuildAfterEffectsImportScriptEscapesSpecialNames(t *testing.T) {
	script, err := buildAfterEffectsImportScript([]string{`/Users/me/Desktop/clip "final" (1).mp4`, `/Users/me/O'Neil/audio.wav`}, `3D "Scene"`)
	if err != nil {
		t.Fatal(err)
	}
	for _, needle := range []string{`clip \"final\" (1).mp4`, `O'Neil/audio.wav`, `3D \"Scene\"`, `app.project.importFile`, `app.beginUndoGroup`} {
		if !strings.Contains(script, needle) {
			t.Fatalf("missing %q in script %s", needle, script)
		}
	}
}

func TestHandoffWrapsAepAndMovesSubsequentClipsIntoProjectFootage(t *testing.T) {
	apps := t.TempDir()
	aeApp := filepath.Join(apps, "Adobe After Effects 2025", "Adobe After Effects 2025.app")
	if err := os.MkdirAll(aeApp, 0755); err != nil {
		t.Fatal(err)
	}
	shared := t.TempDir()
	aepSrc := filepath.Join(shared, "Edit.aep")
	if err := os.WriteFile(aepSrc, []byte("aep-data"), 0600); err != nil {
		t.Fatal(err)
	}
	clipSrc := filepath.Join(shared, "shot01.mp4")
	if err := os.WriteFile(clipSrc, []byte("video-bytes"), 0600); err != nil {
		t.Fatal(err)
	}

	oldRoot, oldRun, oldReveal := aeApplicationsRoot, runCommandOutput, revealInFinder
	defer func() { aeApplicationsRoot, runCommandOutput, revealInFinder = oldRoot, oldRun, oldReveal }()
	aeApplicationsRoot = apps
	var openedFile, importScript string
	var revealed []string
	revealInFinder = func(p string) { revealed = append(revealed, p) }

	wrappedAep := filepath.Join(shared, "Edit", "Edit.aep")
	runCommandOutput = func(name string, args ...string) ([]byte, error) {
		switch name {
		case "/usr/bin/open":
			if len(args) == 3 && args[0] == "-a" && args[1] == aeApp {
				openedFile = args[2]
			}
			return nil, nil
		case "/bin/ps":
			return []byte("307 /Applications/Adobe After Effects 2025/Adobe After Effects 2025.app/Contents/MacOS/After Effects\n"), nil
		case "/usr/bin/osascript":
			scriptArg := args[len(args)-1]
			if strings.Contains(scriptArg, `if wn contains " - /"`) {
				return []byte("Adobe After Effects 2025 - " + wrappedAep + " *\n"), nil
			}
			if strings.Contains(scriptArg, "app.open(new File(") {
				openedFile = wrappedAep
				return []byte("0\n"), nil
			}
			if strings.Contains(scriptArg, "app.project.importFile") {
				importScript = scriptArg
			}
			return []byte("0\n"), nil
		}
		return nil, errors.New("unexpected command: " + name)
	}

	if !handoffToAfterEffects(aepSrc, false) {
		t.Fatalf("aep handoff failed")
	}
	if openedFile != wrappedAep {
		t.Fatalf("opened %q, want %q", openedFile, wrappedAep)
	}
	if _, err := os.Stat(filepath.Join(shared, "Edit", "Footage")); err != nil {
		t.Fatalf("Footage dir missing beside wrapped .aep: %v", err)
	}

	if !handoffToAfterEffects(clipSrc, false) {
		t.Fatalf("clip handoff failed")
	}
	expectedClip := filepath.Join(shared, "Edit", "Footage", "shot01.mp4")
	if data, err := os.ReadFile(expectedClip); err != nil || string(data) != "video-bytes" {
		t.Fatalf("clip not moved into project Footage folder: %v %q", err, string(data))
	}
	if _, err := os.Stat(clipSrc); !errors.Is(err, os.ErrNotExist) {
		t.Fatalf("original clip in shared root still exists")
	}
	encodedExpected, _ := json.Marshal(expectedClip)
	if !strings.Contains(importScript, string(encodedExpected)) {
		t.Fatalf("import script did not target moved clip %s: %s", encodedExpected, importScript)
	}
	if len(revealed) != 0 {
		t.Fatalf("unexpected Finder reveals: %v", revealed)
	}
}

func TestHandoffFallsBackToFinderWhenAfterEffectsMissing(t *testing.T) {
	oldRoot, oldReveal := aeApplicationsRoot, revealInFinder
	defer func() { aeApplicationsRoot, revealInFinder = oldRoot, oldReveal }()
	aeApplicationsRoot = t.TempDir()
	var revealed string
	revealInFinder = func(p string) { revealed = p }

	clip := filepath.Join(t.TempDir(), "clip.mp4")
	_ = os.WriteFile(clip, []byte("x"), 0600)
	if handoffToAfterEffects(clip, false) {
		t.Fatalf("expected false when AE is missing")
	}
	if revealed != clip {
		t.Fatalf("expected Finder fallback for %q, got %q", clip, revealed)
	}
}

func TestBundleAfterEffectsProjectCollectsClipsAndSequencesAndRelinks(t *testing.T) {
	apps := t.TempDir()
	aeApp := filepath.Join(apps, "Adobe After Effects 2025", "Adobe After Effects 2025.app")
	if err := os.MkdirAll(aeApp, 0755); err != nil {
		t.Fatal(err)
	}
	work := t.TempDir()
	projDir := filepath.Join(work, "My3DEdit")
	if err := os.MkdirAll(projDir, 0755); err != nil {
		t.Fatal(err)
	}
	aepPath := filepath.Join(projDir, "My3DEdit.aep")
	_ = os.WriteFile(aepPath, []byte("aep-binary"), 0600)

	downloads := filepath.Join(work, "Downloads")
	other := filepath.Join(work, "Other")
	seqDir := filepath.Join(work, "BlenderFrames")
	for _, d := range []string{downloads, other, seqDir} {
		_ = os.MkdirAll(d, 0755)
	}
	clipA := filepath.Join(downloads, "clip.mp4")
	clipB := filepath.Join(other, "clip.mp4") // Same filename from a different folder!
	frame0 := filepath.Join(seqDir, "frame_0001.png")
	frame1 := filepath.Join(seqDir, "frame_0002.png")
	_ = os.WriteFile(clipA, []byte("clip-a"), 0600)
	_ = os.WriteFile(clipB, []byte("clip-b"), 0600)
	_ = os.WriteFile(frame0, []byte("png-1"), 0600)
	_ = os.WriteFile(frame1, []byte("png-2"), 0600)

	oldRoot, oldRun, oldReveal := aeApplicationsRoot, runCommandOutput, revealInFinder
	defer func() { aeApplicationsRoot, runCommandOutput, revealInFinder = oldRoot, oldRun, oldReveal }()
	aeApplicationsRoot = apps
	var revealed, relinkScript string
	revealInFinder = func(p string) { revealed = p }

	manifest := aeProjectManifest{
		ProjectFile: aepPath,
		ProjectName: "My3DEdit.aep",
		Footage: []aeFootageSource{
			{ID: 10, Path: clipA, Sequence: false},
			{ID: 11, Path: clipA, Sequence: false}, // Duplicate reference should share one copy.
			{ID: 12, Path: clipB, Sequence: false},
			{ID: 13, Path: frame0, Sequence: true},
		},
		Missing: []string{"old_sfx.wav"},
	}
	manifestJSON, _ := json.Marshal(manifest)

	runCommandOutput = func(name string, args ...string) ([]byte, error) {
		switch name {
		case "/bin/ps":
			return []byte("307 /Applications/Adobe After Effects 2025/Adobe After Effects 2025.app/Contents/MacOS/After Effects\n"), nil
		case "/usr/bin/osascript":
			scriptArg := args[len(args)-1]
			if strings.Contains(scriptArg, "app.project.numItems") && strings.Contains(scriptArg, "footageMissing") {
				return manifestJSON, nil
			}
			relinkScript = scriptArg
			return []byte("ok\n"), nil
		}
		return nil, errors.New("unexpected command: " + name)
	}

	result, status, msg := bundleAfterEffectsProject(work, "", "beside")
	if status != http.StatusOK || !result.OK {
		t.Fatalf("bundle failed: %d %q", status, msg)
	}
	wantBundle := filepath.Join(work, "My3DEdit (Bundle)")
	if result.BundleDir != wantBundle || result.CopiedClips != 3 || len(result.Missing) != 1 {
		t.Fatalf("unexpected bundle result: %+v", result)
	}
	if revealed != wantBundle {
		t.Fatalf("expected Finder reveal of %q, got %q", wantBundle, revealed)
	}
	for rel, want := range map[string]string{
		"My3DEdit.aep":                      "aep-binary",
		"Footage/clip.mp4":                  "clip-a",
		"Footage/clip (2).mp4":              "clip-b",
		"Footage/BlenderFrames/frame_0001.png": "png-1",
		"Footage/BlenderFrames/frame_0002.png": "png-2",
	} {
		got, err := os.ReadFile(filepath.Join(wantBundle, filepath.FromSlash(rel)))
		if err != nil || string(got) != want {
			t.Fatalf("bundle file %s mismatch: %v %q", rel, err, string(got))
		}
	}
	if !strings.Contains(relinkScript, "replaceWithSequence") || !strings.Contains(relinkScript, "item.replace(f)") {
		t.Fatalf("relink script missing expected relink calls: %s", relinkScript)
	}
}

func TestTransferActionHeaderTriggersAfterEffectsQueueInsteadOfFinder(t *testing.T) {
	receiver, token, _ := transferFixture(t)
	oldQueue, oldReveal := queueAfterEffectsHandoff, revealInFinder
	defer func() { queueAfterEffectsHandoff, revealInFinder = oldQueue, oldReveal }()

	var queuedPath string
	var queuedFolder bool
	var revealed bool
	queueAfterEffectsHandoff = func(path string, isFolder bool) { queuedPath = path; queuedFolder = isFolder }
	revealInFinder = func(string) { revealed = true }

	req := httptest.NewRequest(http.MethodPost, "https://mac.example/transfer", bytes.NewReader([]byte("clip")))
	req.RemoteAddr = "192.168.1.2:12345"
	req.ContentLength = 4
	req.Header.Set("Authorization", "Bearer "+token)
	req.Header.Set("X-MacDow-Name", base64.RawURLEncoding.EncodeToString([]byte("intro.mp4")))
	req.Header.Set("X-MacDow-Kind", "file")
	req.Header.Set("X-MacDow-Action", transferActionAfterEffects)
	req.Header.Set("X-MacDow-Reveal", "1")
	w := httptest.NewRecorder()
	receiver.serveHTTP(w, req, privateIP)
	if w.Code != http.StatusOK {
		t.Fatalf("transfer failed: %d %s", w.Code, w.Body.String())
	}
	if queuedPath != filepath.Join(receiver.root, "intro.mp4") || queuedFolder || revealed {
		t.Fatalf("unexpected handoff state: path=%q folder=%v revealed=%v", queuedPath, queuedFolder, revealed)
	}
}

func TestServeAfterEffectsRequiresPairing(t *testing.T) {
	receiver, token, _ := transferFixture(t)
	w := httptest.NewRecorder()
	req := sharedRequest("", http.MethodPost, "/app/after-effects")
	receiver.serveAfterEffects(w, req, privateIP)
	if w.Code != http.StatusForbidden {
		t.Fatalf("unauthenticated request allowed: %d", w.Code)
	}
	oldRoot, oldRun := aeApplicationsRoot, runCommandOutput
	defer func() { aeApplicationsRoot, runCommandOutput = oldRoot, oldRun }()
	apps := t.TempDir()
	_ = os.MkdirAll(filepath.Join(apps, "Adobe After Effects 2025", "Adobe After Effects 2025.app"), 0755)
	aeApplicationsRoot = apps
	var launched string
	var quitTargets []string
	runCommandOutput = func(name string, args ...string) ([]byte, error) {
		switch name {
		case "/bin/ps":
			if len(args) >= 2 && args[1] == "pid=,comm=" {
				return []byte("51935 /Applications/Adobe After Effects 2025/Adobe After Effects 2025.app/Contents/MacOS/crashpad_handler\n"), nil
			}
			return []byte(strings.Join([]string{
				" 25.0 200000 /Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
				" 12.0 350000 /Applications/Google Chrome.app/Contents/Frameworks/Google Chrome Helper.app/Contents/MacOS/Google Chrome Helper",
				"  2.0 140000 /Applications/Discord.app/Contents/MacOS/Discord",
				"  1.5 180000 /System/Applications/Safari.app/Contents/MacOS/Safari",
				"  0.0 200000 /System/Applications/News.app/Contents/PlugIns/NewsToday2.appex/Contents/MacOS/NewsToday2",
				"  1.0  50000 /Applications/Notes.app/Contents/MacOS/Notes",
				"  0.5 150000 /Applications/AE Timeline Zoom.app/Contents/MacOS/AETimelineZoom",
				" 40.0 900000 /Applications/mac-lan.app/Contents/Helpers/MacDowHost",
				" 80.0 1500000 /Applications/Adobe After Effects 2025/Adobe After Effects 2025.app/Contents/MacOS/After Effects",
				" 50.0 800000 /System/Library/CoreServices/WindowServer",
			}, "\n")), nil
		case "/usr/bin/osascript":
			if len(args) >= 2 {
				quitTargets = append(quitTargets, args[1])
			}
			return nil, nil
		case "/usr/bin/open":
			if len(args) == 2 {
				launched = args[1]
			}
			return nil, nil
		}
		return nil, nil
	}
	w = httptest.NewRecorder()
	receiver.serveAfterEffects(w, sharedRequest(token, http.MethodPost, "/app/after-effects"), privateIP)
	var body struct {
		OK     bool     `json:"ok"`
		App    string   `json:"app"`
		Closed []string `json:"closed"`
	}
	if w.Code != http.StatusOK || json.Unmarshal(w.Body.Bytes(), &body) != nil || !body.OK || !strings.HasSuffix(launched, "Adobe After Effects 2025.app") {
		t.Fatalf("launch failed: %d %s launched=%q", w.Code, w.Body.String(), launched)
	}
	if len(body.Closed) != 3 || body.Closed[0] != "Discord" || body.Closed[1] != "Google Chrome" || body.Closed[2] != "Safari" {
		t.Fatalf("unexpected closed apps: %+v (quit scripts: %v)", body.Closed, quitTargets)
	}
}

func TestScanAfterEffectsProjectsSkipsAutoSaveAndDetectsDriveBundles(t *testing.T) {
	home := t.TempDir()
	oldHome, oldRoot := aeHomeOverride, aeApplicationsRoot
	defer func() { aeHomeOverride, aeApplicationsRoot = oldHome, oldRoot }()
	aeHomeOverride = home
	aeApplicationsRoot = t.TempDir()

	for _, rel := range []string{
		"Desktop/EditA/EditA.aep",
		"Desktop/EditA/Adobe After Effects Auto-Save/EditA auto-save 1.aep",
		"Movies/3DIntro.aep",
		"Desktop/AE Drive Bundles/EditA (Bundle)/EditA.aep",
		"Documents/Already (Bundle)/Already.aep",
	} {
		full := filepath.Join(home, filepath.FromSlash(rel))
		if err := os.MkdirAll(filepath.Dir(full), 0755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(full, []byte("aep"), 0600); err != nil {
			t.Fatal(err)
		}
	}

	projects, _ := scanAfterEffectsProjects(filepath.Join(home, "Desktop", "mac-lan"))
	if len(projects) != 2 {
		t.Fatalf("expected 2 real projects (skipping auto-save and bundle copies), got %d: %+v", len(projects), projects)
	}
	byName := map[string]aeProjectEntry{}
	for _, p := range projects {
		byName[p.Name] = p
	}
	if !byName["EditA.aep"].Bundled || !strings.HasSuffix(byName["EditA.aep"].BundlePath, "EditA (Bundle)") {
		t.Fatalf("expected EditA.aep to detect existing Drive bundle: %+v", byName["EditA.aep"])
	}
	if byName["3DIntro.aep"].Bundled {
		t.Fatalf("3DIntro.aep should not be marked bundled yet: %+v", byName["3DIntro.aep"])
	}
}

func TestCreateNewAfterEffectsProjectCreatesFolderAndFootageAndSaves(t *testing.T) {
	home := t.TempDir()
	apps := t.TempDir()
	aeApp := filepath.Join(apps, "Adobe After Effects 2022", "Adobe After Effects 2022.app")
	if err := os.MkdirAll(aeApp, 0755); err != nil {
		t.Fatal(err)
	}
	oldHome, oldRoot, oldRun := aeHomeOverride, aeApplicationsRoot, runCommandOutput
	defer func() { aeHomeOverride, aeApplicationsRoot, runCommandOutput = oldHome, oldRoot, oldRun }()
	aeHomeOverride = home
	aeApplicationsRoot = apps

	var scriptRan string
	var killedPids []string
	runCommandOutput = func(name string, args ...string) ([]byte, error) {
		switch name {
		case "/bin/ps":
			if len(args) >= 2 && args[1] == "pid=,comm=" {
				if len(killedPids) > 0 {
					return []byte("307 " + aeApp + "/Contents/MacOS/After Effects\n"), nil
				}
				return []byte("307 " + aeApp + "/Contents/MacOS/After Effects\n309 " + aeApp + "/Contents/MacOS/After Effects\n"), nil
			}
			return []byte(""), nil
		case "/bin/kill":
			killedPids = append(killedPids, args[len(args)-1])
			return nil, nil
		case "/usr/bin/osascript":
			if len(args) >= 3 {
				scriptRan = args[len(args)-1]
			}
			return []byte("ok\n"), nil
		}
		return nil, nil
	}

	appName, projectPath, _, status, msg := createNewAfterEffectsProject(filepath.Join(home, "Desktop", "mac-lan"), "3D Car / Edit.aep", true)
	if status != http.StatusOK || appName != "Adobe After Effects 2022" {
		t.Fatalf("createNew failed: %d %q app=%q", status, msg, appName)
	}
	if len(killedPids) != 1 || killedPids[0] != "309" {
		t.Fatalf("expected duplicate AE PID 309 to be terminated, got %v", killedPids)
	}
	if !strings.Contains(scriptRan, "app.project.close") {
		t.Fatalf("expected closeCurrent to close active project first, got %s", scriptRan)
	}
	wantDir := filepath.Join(home, "Desktop", "AE Projects", "3D Car Edit")
	wantPath := filepath.Join(wantDir, "3D Car Edit.aep")
	if projectPath != wantPath {
		t.Fatalf("projectPath=%q want=%q", projectPath, wantPath)
	}
	if _, err := os.Stat(filepath.Join(wantDir, "Footage")); err != nil {
		t.Fatalf("Footage folder missing: %v", err)
	}
	if !strings.Contains(scriptRan, "app.newProject()") || !strings.Contains(scriptRan, "app.project.save") {
		t.Fatalf("expected newProject + save script, got %s", scriptRan)
	}
}
