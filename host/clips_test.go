package main

import (
	"bytes"
	"context"
	"encoding/base64"
	"encoding/json"
	"errors"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"sync"
	"testing"
)

func writeClipFile(t *testing.T, path, content string) {
	t.Helper()
	if err := os.MkdirAll(filepath.Dir(path), 0755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path, []byte(content), 0600); err != nil {
		t.Fatal(err)
	}
}

func folderFiles(t *testing.T, root string) []string {
	t.Helper()
	var files []string
	_ = filepath.WalkDir(root, func(path string, entry os.DirEntry, err error) error {
		if err == nil && !entry.IsDir() {
			rel, _ := filepath.Rel(root, path)
			files = append(files, filepath.ToSlash(rel))
		}
		return nil
	})
	sort.Strings(files)
	return files
}

// clipHome points the Mac home folder at a temporary Desktop with Edit CLips
// and AE Projects, as on the user's Mac.
func clipHome(t *testing.T) (home, games, projects string) {
	t.Helper()
	home = t.TempDir()
	games = filepath.Join(home, "Desktop", "Edit CLips")
	projects = filepath.Join(home, "Desktop", "AE Projects")
	for _, dir := range []string{games, projects} {
		if err := os.MkdirAll(dir, 0755); err != nil {
			t.Fatal(err)
		}
	}
	old := aeHomeOverride
	aeHomeOverride = home
	t.Cleanup(func() { aeHomeOverride = old })
	return home, games, projects
}

func TestListClipGamesDetectsFoldersAliasesAndSymlinks(t *testing.T) {
	_, root, _ := clipHome(t)
	for _, dir := range []string{"csgo", "Black Ops II", "Valorant", "Music", "Send2Mac", ".hidden"} {
		_ = os.MkdirAll(filepath.Join(root, dir), 0755)
	}
	writeClipFile(t, filepath.Join(root, "notes.txt"), "x")
	symlinked := os.Symlink("Black Ops II", filepath.Join(root, "BlOps")) == nil
	games, err := listClipGames(root)
	if err != nil {
		t.Fatal(err)
	}
	var names []string
	for _, game := range games {
		names = append(names, game.Name)
	}
	if strings.Join(names, "|") != "Black Ops II|csgo|Valorant" {
		t.Fatalf("games = %v", names)
	}
	for _, input := range []string{"csgo", "CS", "cs2", "CS2", "Counter-Strike", "counter strike", "Counter-Strike 2", "CS:GO"} {
		if game, ok := resolveClipGame(games, input); !ok || game.Name != "csgo" {
			t.Fatalf("%q resolved to %+v %v, want csgo", input, game, ok)
		}
	}
	if game, ok := resolveClipGame(games, "bo2"); !ok || game.Name != "Black Ops II" {
		t.Fatalf("bo2 resolved to %+v", game)
	}
	if symlinked {
		if game, ok := resolveClipGame(games, "blops"); !ok || game.Name != "Black Ops II" {
			t.Fatalf("symlink alias not detected: %+v", game)
		}
	}
	for _, input := range []string{"", "Music", "Send2Mac", "Deadlock", "hidden"} {
		if game, ok := resolveClipGame(games, input); ok {
			t.Fatalf("%q unexpectedly resolved to %+v", input, game)
		}
	}
}

func TestEnsureClipGameCreatesNewFolderAndReusesExisting(t *testing.T) {
	_, root, _ := clipHome(t)
	_ = os.MkdirAll(filepath.Join(root, "csgo"), 0755)
	game, created, err := ensureClipGame(root, "CS2")
	if err != nil || created || game.Name != "csgo" {
		t.Fatalf("CS2 = %+v created=%v err=%v", game, created, err)
	}
	game, created, err = ensureClipGame(root, "Apex Legends")
	if err != nil || !created || game.Name != "Apex Legends" {
		t.Fatalf("new game = %+v created=%v err=%v", game, created, err)
	}
	if again, created, err := ensureClipGame(root, "apex"); err != nil || created || again.Name != "Apex Legends" {
		t.Fatalf("alias of new game = %+v created=%v err=%v", again, created, err)
	}
	escaped, _, err := ensureClipGame(root, "../../Escape")
	if err != nil || filepath.Dir(escaped.Path) != root {
		t.Fatalf("unsafe name left Edit CLips: %+v %v", escaped, err)
	}
	for _, bad := range []string{"", "   ", "Music", "..."} {
		if _, _, err := ensureClipGame(root, bad); err == nil {
			t.Fatalf("%q accepted", bad)
		}
	}
}

func TestCollectClipVideosSkipsMusicMetadataHiddenAndFindsNestedClips(t *testing.T) {
	root := t.TempDir()
	for _, rel := range []string{"a.mp4", "1 (2)/b.MOV", "1 (2)/deep/c.webm", "song.mp3", "Tooda - Facetime.m4a", "meta.json", ".hidden.mp4", "project.aep", "1 (2)/clip.json"} {
		writeClipFile(t, filepath.Join(root, filepath.FromSlash(rel)), rel)
	}
	var got []string
	for _, path := range collectClipVideos(root) {
		rel, _ := filepath.Rel(root, path)
		got = append(got, filepath.ToSlash(rel))
	}
	if strings.Join(got, "|") != "1 (2)/b.MOV|1 (2)/deep/c.webm|a.mp4" {
		t.Fatalf("videos = %v", got)
	}
	if one := collectClipVideos(filepath.Join(root, "song.mp3")); len(one) != 0 {
		t.Fatalf("audio file collected: %v", one)
	}
}

func TestCopyClipsToGamePreventsDuplicatesAndNeverOverwrites(t *testing.T) {
	_, root, projects := clipHome(t)
	gameDir := filepath.Join(root, "csgo")
	writeClipFile(t, filepath.Join(gameDir, "Edit Test", "filed.mp4"), "AAAA")
	writeClipFile(t, filepath.Join(gameDir, "same name.mp4"), "existing clip")
	footage := filepath.Join(projects, "run", "Footage")
	already := filepath.Join(footage, "renamed copy.mp4")
	clash := filepath.Join(footage, "same name.mp4")
	fresh := filepath.Join(footage, "nested", "fresh.mov")
	writeClipFile(t, already, "AAAA")
	writeClipFile(t, clash, "different clip")
	writeClipFile(t, fresh, "fresh")
	writeClipFile(t, filepath.Join(footage, "song.mp3"), "music")
	game := clipGame{Name: "csgo", Path: gameDir}

	result := copyClipsToGame([]string{already, clash, fresh, filepath.Join(footage, "song.mp3")}, game)
	if result.Added != 2 || result.Existing != 1 || result.Skipped != 1 || len(result.Errors) != 0 {
		t.Fatalf("first copy = %+v", result)
	}
	if data, _ := os.ReadFile(filepath.Join(gameDir, "same name.mp4")); string(data) != "existing clip" {
		t.Fatalf("existing clip was overwritten: %q", data)
	}
	if data, _ := os.ReadFile(filepath.Join(gameDir, "same name (2).mp4")); string(data) != "different clip" {
		t.Fatalf("clashing clip not saved beside it: %q", data)
	}
	want := "Edit Test/filed.mp4|fresh.mov|same name (2).mp4|same name.mp4"
	if got := strings.Join(folderFiles(t, gameDir), "|"); got != want {
		t.Fatalf("game folder = %s, want %s", got, want)
	}
	again := copyClipsToGame([]string{already, clash, fresh}, game)
	if again.Added != 0 || again.Existing != 3 {
		t.Fatalf("second copy duplicated clips: %+v", again)
	}
	for path, content := range map[string]string{already: "AAAA", clash: "different clip", fresh: "fresh"} {
		if data, err := os.ReadFile(path); err != nil || string(data) != content {
			t.Fatalf("source %s changed: %q %v", path, data, err)
		}
	}
}

func TestCopyClipsToGameFromSimultaneousTransfersKeepsOneCopy(t *testing.T) {
	_, root, projects := clipHome(t)
	gameDir := filepath.Join(root, "Valorant")
	_ = os.MkdirAll(gameDir, 0755)
	var sources []string
	for _, name := range []string{"a.mp4", "b.mp4", "c.mov"} {
		path := filepath.Join(projects, "p", "Footage", name)
		writeClipFile(t, path, "content of "+name)
		sources = append(sources, path)
	}
	var wg sync.WaitGroup
	for i := 0; i < 8; i++ {
		wg.Add(1)
		go func() { defer wg.Done(); copyClipsToGame(sources, clipGame{Name: "Valorant", Path: gameDir}) }()
	}
	wg.Wait()
	if got := strings.Join(folderFiles(t, gameDir), "|"); got != "a.mp4|b.mp4|c.mov" {
		t.Fatalf("game folder after simultaneous copies = %s", got)
	}
}

func TestTransferWithGameHeaderQueuesGameHandoffAndCountsBatch(t *testing.T) {
	receiver, token, _ := transferFixture(t)
	oldQueue, oldGameQueue := queueAfterEffectsHandoff, queueGameClipHandoff
	defer func() { queueAfterEffectsHandoff, queueGameClipHandoff = oldQueue, oldGameQueue }()
	var plain bool
	var queued aeHandoffRequest
	queueAfterEffectsHandoff = func(string, bool) { plain = true }
	queueGameClipHandoff = func(req aeHandoffRequest) { queued = req }
	send := func(game, batch string) *httptest.ResponseRecorder {
		req := httptest.NewRequest(http.MethodPost, "https://mac.example/transfer", bytes.NewReader([]byte("clip")))
		req.RemoteAddr = "192.168.1.2:12345"
		req.ContentLength = 4
		req.Header.Set("Authorization", "Bearer "+token)
		req.Header.Set("X-MacDow-Name", base64.RawURLEncoding.EncodeToString([]byte("kill.mp4")))
		req.Header.Set("X-MacDow-Kind", "file")
		req.Header.Set("X-MacDow-Action", transferActionAfterEffects)
		req.Header.Set("X-MacDow-Game", game)
		req.Header.Set("X-MacDow-Batch", batch)
		w := httptest.NewRecorder()
		receiver.serveHTTP(w, req, privateIP)
		return w
	}
	w := send(base64.RawURLEncoding.EncodeToString([]byte("Counter-Strike")), "batch-0001")
	if w.Code != http.StatusOK || plain || queued.game != "Counter-Strike" || queued.batch != "batch-0001" || queued.path != filepath.Join(receiver.root, "kill.mp4") {
		t.Fatalf("game handoff not queued: %d %+v plain=%v", w.Code, queued, plain)
	}
	if batch, ok := clipBatchSnapshot("batch-0001"); !ok || batch.Received != 1 || batch.Finished != 0 {
		t.Fatalf("batch = %+v %v", batch, ok)
	}
	queued = aeHandoffRequest{}
	if w := send("", ""); w.Code != http.StatusOK || !plain || queued.path != "" {
		t.Fatalf("skipped game still organized: %d %+v", w.Code, queued)
	}
	if w := send("%%%not-base64", "batch-0002"); w.Code != http.StatusBadRequest {
		t.Fatalf("invalid game header accepted: %d", w.Code)
	}
}

func TestAfterEffectsRequestOrganizesClipsFromTheirFinalPlace(t *testing.T) {
	_, games, _ := clipHome(t)
	_ = os.MkdirAll(filepath.Join(games, "csgo"), 0755)
	inbox := t.TempDir()
	folder := filepath.Join(inbox, "2 (2)")
	writeClipFile(t, filepath.Join(folder, "round1.mp4"), "r1")
	writeClipFile(t, filepath.Join(folder, "sub", "round2.webm"), "r2")
	writeClipFile(t, filepath.Join(folder, "Pierce The Veil.mp3"), "song")
	writeClipFile(t, filepath.Join(folder, "clip.json"), "{}")

	oldRoot, oldReveal := aeApplicationsRoot, revealInFinder
	defer func() { aeApplicationsRoot, revealInFinder = oldRoot, oldReveal }()
	aeApplicationsRoot = t.TempDir() // After Effects missing: the clips stay where they arrived.
	revealInFinder = func(string) {}

	clipBatchUpdate("batch-organize", func(b *clipBatch) { b.Received++ })
	runAfterEffectsRequest(aeHandoffRequest{path: folder, folder: true, game: "cs2", batch: "batch-organize"})
	if got := strings.Join(folderFiles(t, filepath.Join(games, "csgo")), "|"); got != "round1.mp4|round2.webm" {
		t.Fatalf("csgo folder = %s", got)
	}
	if got := strings.Join(folderFiles(t, folder), "|"); got != "Pierce The Veil.mp3|clip.json|round1.mp4|sub/round2.webm" {
		t.Fatalf("original transfer changed: %s", got)
	}
	batch, ok := clipBatchSnapshot("batch-organize")
	if !ok || batch.Received != 1 || batch.Finished != 1 || batch.Result.Added != 2 || batch.Result.Game != "csgo" {
		t.Fatalf("batch = %+v", batch)
	}
	// The same clips sent again are recognised and not copied twice.
	clipBatchUpdate("batch-repeat", func(b *clipBatch) { b.Received++ })
	runAfterEffectsRequest(aeHandoffRequest{path: folder, folder: true, game: "csgo", batch: "batch-repeat"})
	if batch, _ := clipBatchSnapshot("batch-repeat"); batch.Result.Added != 0 || batch.Result.Existing != 2 {
		t.Fatalf("repeat batch = %+v", batch.Result)
	}
}

func TestServeClipsRequiresPairingAndOnlyServesLibraryClips(t *testing.T) {
	receiver, token, _ := transferFixture(t)
	_, games, projects := clipHome(t)
	w := httptest.NewRecorder()
	receiver.serveClips(w, sharedRequest("", http.MethodGet, "/app/clips/games"), privateIP)
	if w.Code != http.StatusForbidden {
		t.Fatalf("unpaired request allowed: %d", w.Code)
	}
	outside := filepath.Join(t.TempDir(), "secret.mp4")
	writeClipFile(t, outside, "secret")
	_ = os.MkdirAll(filepath.Join(games, "csgo"), 0755)
	inside := filepath.Join(projects, "p", "Footage", "ok.mp4")
	writeClipFile(t, inside, "ok")
	encoded := func(s string) string { return base64.RawURLEncoding.EncodeToString([]byte(s)) }
	w = httptest.NewRecorder()
	receiver.serveClips(w, sharedRequest(token, http.MethodGet, "/app/clips/thumbnail?path="+encoded(outside)), privateIP)
	if w.Code != http.StatusNotFound {
		t.Fatalf("thumbnail outside the library served: %d", w.Code)
	}
	body, _ := json.Marshal(map[string]any{"game": "CS", "paths": []string{outside, inside, filepath.Join(projects, "p", "Footage", "..", "..", "..", "..", filepath.Base(outside))}})
	req := sharedRequest(token, http.MethodPost, "/app/clips/copy")
	req.Body = ioNopCloser(body)
	w = httptest.NewRecorder()
	receiver.serveClips(w, req, privateIP)
	var reply struct {
		Result clipCopyResult `json:"result"`
	}
	if w.Code != http.StatusOK || json.Unmarshal(w.Body.Bytes(), &reply) != nil || reply.Result.Added != 1 || reply.Result.Skipped != 2 {
		t.Fatalf("copy = %d %s", w.Code, w.Body.String())
	}
	if got := strings.Join(folderFiles(t, filepath.Join(games, "csgo")), "|"); got != "ok.mp4" {
		t.Fatalf("csgo = %s", got)
	}
}

func TestServeClipsLibraryGroupsProjectsAndMarksCopiedClips(t *testing.T) {
	receiver, token, _ := transferFixture(t)
	_, games, projects := clipHome(t)
	writeClipFile(t, filepath.Join(projects, "cseries", "Footage", "vertigo.mp4"), "V")
	writeClipFile(t, filepath.Join(projects, "cseries", "Footage", "vertigo.webm"), "W")
	writeClipFile(t, filepath.Join(projects, "cseries", "Footage", "beat.mp3"), "B")
	writeClipFile(t, filepath.Join(projects, "csrun1", "Footage", "1 (2)", "round.mov"), "R")
	writeClipFile(t, filepath.Join(projects, "Valorant Movement", "bitch.aep"), "no footage folder")
	writeClipFile(t, filepath.Join(games, "csgo", "vertigo.mp4"), "V")
	w := httptest.NewRecorder()
	receiver.serveClips(w, sharedRequest(token, http.MethodGet, "/app/clips/library?game="+base64.RawURLEncoding.EncodeToString([]byte("Counter-Strike"))), privateIP)
	var library struct {
		Game     string        `json:"game"`
		Games    []clipGame    `json:"games"`
		Projects []clipProject `json:"projects"`
	}
	if w.Code != http.StatusOK || json.Unmarshal(w.Body.Bytes(), &library) != nil {
		t.Fatalf("library = %d %s", w.Code, w.Body.String())
	}
	if library.Game != "csgo" || len(library.Projects) != 2 || library.Projects[0].Name != "cseries" || library.Projects[1].Name != "csrun1" {
		t.Fatalf("library = %+v", library)
	}
	copied := map[string]bool{}
	for _, project := range library.Projects {
		for _, clip := range project.Clips {
			copied[project.Name+"/"+clip.Rel] = clip.Copied
		}
	}
	if len(copied) != 3 || !copied["cseries/vertigo.mp4"] || copied["cseries/vertigo.webm"] || copied["csrun1/1 (2)/round.mov"] {
		t.Fatalf("copied flags = %v", copied)
	}
}

func TestRenderClipThumbnailUsesHelperCachesAndFallsBack(t *testing.T) {
	_, _, projects := clipHome(t)
	clip := filepath.Join(projects, "p", "Footage", "a.mp4")
	writeClipFile(t, clip, "video")
	oldHelper, oldVLC, oldCache, oldRun := clipThumbnailHelper, clipVLCPath, clipCacheOverride, runClipThumbnailCommand
	defer func() { clipThumbnailHelper, clipVLCPath, clipCacheOverride, runClipThumbnailCommand = oldHelper, oldVLC, oldCache, oldRun }()
	clipThumbnailHelper, clipVLCPath, clipCacheOverride = "/helper/MacDowCapture", filepath.Join(t.TempDir(), "VLC"), t.TempDir()
	calls := 0
	runClipThumbnailCommand = func(_ context.Context, name string, args ...string) error {
		calls++
		if name != clipThumbnailHelper || len(args) != 4 || args[0] != "--thumbnail" || args[1] != clip || args[3] != "320" {
			return errors.New("unexpected command")
		}
		return os.WriteFile(args[2], []byte("\xff\xd8\xff jpeg"), 0600)
	}
	for i := 0; i < 2; i++ {
		data, err := renderClipThumbnail(clip, 320)
		if err != nil || !bytes.HasPrefix(data, []byte("\xff\xd8\xff")) {
			t.Fatalf("thumbnail %d = %q %v", i, data, err)
		}
	}
	if calls != 1 {
		t.Fatalf("thumbnail was rendered %d times, want once then cached", calls)
	}
	webm := filepath.Join(projects, "p", "Footage", "b.webm")
	writeClipFile(t, webm, "webm")
	writeClipFile(t, clipVLCPath, "vlc")
	runClipThumbnailCommand = func(_ context.Context, name string, args ...string) error {
		if name != clipVLCPath {
			return errors.New("AVFoundation cannot open WebM")
		}
		for _, arg := range args {
			if dir, ok := strings.CutPrefix(arg, "--scene-path="); ok {
				return os.WriteFile(filepath.Join(dir, "still00001.png"), []byte("\x89PNG frame"), 0600)
			}
		}
		return errors.New("no scene path")
	}
	if data, err := renderClipThumbnail(webm, 320); err != nil || !bytes.HasPrefix(data, []byte("\x89PNG")) {
		t.Fatalf("VLC fallback = %q %v", data, err)
	}
	broken := filepath.Join(projects, "p", "Footage", "broken.mkv")
	writeClipFile(t, broken, "x")
	runClipThumbnailCommand = func(context.Context, string, ...string) error { return errors.New("cannot decode") }
	if _, err := renderClipThumbnail(broken, 320); err == nil {
		t.Fatal("undecodable clip produced a thumbnail")
	}
}

type bytesBody struct{ *bytes.Reader }

func (bytesBody) Close() error { return nil }

func ioNopCloser(data []byte) bytesBody { return bytesBody{bytes.NewReader(data)} }
