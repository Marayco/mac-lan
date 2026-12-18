package main

import (
	"bytes"
	"context"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"net/http"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"
	"unicode"
	"unicode/utf8"
)

// Game clip organization and the clip library.
//
// Clips sent to After Effects can name a game. After the usual After Effects
// handoff (which may move them into the open project's Footage folder), every
// video in the transfer is copied, never moved, into Desktop/Edit CLips/<Game>/.
// A clip whose exact bytes are already anywhere in that game folder is not
// copied again, and an existing file is never replaced: a different clip with
// the same name is saved as "name (2).ext".
//
// The clip library lists the videos in each Desktop/AE Projects/<Project>/Footage
// folder, marks the ones already in the chosen game folder, serves real video
// frame thumbnails and copies selected clips with the same rules.

const (
	clipGamesFolderName    = "Edit CLips"
	clipProjectsFolderName = "AE Projects"
	maxClipFiles           = 5000
	maxClipScanDepth       = 8
	clipThumbDefaultWidth  = 320
	clipThumbMaxWidth      = 1280
	clipThumbTimeout       = 20 * time.Second
)

var (
	// Containers After Effects, QuickTime or VLC can open as video. Audio, project
	// files, JSON metadata and everything else are never copied into a game folder.
	clipVideoExtensions = map[string]bool{
		".mp4": true, ".mov": true, ".m4v": true, ".webm": true, ".mkv": true, ".avi": true,
		".mpg": true, ".mpeg": true, ".mts": true, ".m2ts": true, ".mxf": true, ".wmv": true,
		".flv": true, ".3gp": true, ".ts": true, ".hevc": true, ".prores": true,
	}
	// Folders in Edit CLips that hold other things than one game's clips.
	clipNonGameFolders = map[string]bool{"music": true, "send2mac": true, "songs": true, "audio": true}
	// Names people use for the same game. A folder whose name matches any entry
	// answers to all the others ("CS2" finds the existing csgo folder).
	clipAliasGroups = [][]string{
		{"csgo", "cs", "cs2", "counterstrike", "counterstrike2", "counterstrikeglobaloffensive", "globaloffensive", "csgo2", "cs16"},
		{"blackopsii", "blackops2", "bo2", "codbo2", "callofdutyblackopsii", "callofdutyblackops2"},
		{"teamfortress2", "tf2"},
		{"valorant", "val", "valo"},
		{"arcraiders", "arc"},
		{"apexlegends", "apex"},
		{"overwatch", "overwatch2", "ow", "ow2"},
		{"rainbowsixsiege", "rainbow6siege", "r6", "r6s", "siege"},
		{"leagueoflegends", "lol", "league"},
		{"callofdutywarzone", "warzone", "wz"},
		{"rocketleague", "rl"},
		{"minecraft", "mc"},
		{"fortnite", "fn"},
	}

	clipCopyMu sync.Mutex // one copy into the game folders at a time
	clipThumbSlots = make(chan struct{}, 2)
	// Set from main once the native helper is ready; it renders video frames with AVFoundation.
	clipThumbnailHelper = ""
	clipVLCPath         = "/Applications/VLC.app/Contents/MacOS/VLC"
	clipCacheOverride   = ""
	clipThumbFailures   sync.Map // cache key -> time of a failed render
	clipSameContent     sync.Map // pair key -> bool
)

type clipGame struct {
	Name    string   `json:"name"`
	Path    string   `json:"path"`
	Aliases []string `json:"aliases"`
}

type clipEntry struct {
	Path     string    `json:"path"`
	Rel      string    `json:"rel"`
	Name     string    `json:"name"`
	Ext      string    `json:"ext"`
	Bytes    int64     `json:"bytes"`
	Modified time.Time `json:"modified"`
	Copied   bool      `json:"copied"`
}

type clipProject struct {
	Name    string      `json:"name"`
	Path    string      `json:"path"`
	Footage string      `json:"footage"`
	Clips   []clipEntry `json:"clips"`
}

type clipCopyResult struct {
	Game     string   `json:"game"`
	Folder   string   `json:"folder"`
	Added    int      `json:"added"`
	Existing int      `json:"existing"`
	Skipped  int      `json:"skipped"`
	Errors   []string `json:"errors,omitempty"`
	Copied   []string `json:"copied,omitempty"`
}

func (r *clipCopyResult) merge(other clipCopyResult) {
	r.Added += other.Added
	r.Existing += other.Existing
	r.Skipped += other.Skipped
	r.Errors = append(r.Errors, other.Errors...)
	r.Copied = append(r.Copied, other.Copied...)
	if r.Game == "" {
		r.Game, r.Folder = other.Game, other.Folder
	}
}

func isClipVideo(name string) bool {
	return clipVideoExtensions[strings.ToLower(filepath.Ext(name))]
}

// normalizeGameName folds case, punctuation and spaces: "Counter-Strike 2" -> "counterstrike2".
func normalizeGameName(name string) string {
	var b strings.Builder
	for _, r := range strings.ToLower(name) {
		if unicode.IsLetter(r) || unicode.IsDigit(r) {
			b.WriteRune(r)
		}
	}
	return b.String()
}

func clipDesktop() string {
	home := aeUserHome()
	if home == "" {
		return ""
	}
	return filepath.Join(home, "Desktop")
}

// clipGamesRoot finds Desktop/Edit CLips whatever its capitalisation ("Edit Clips").
func clipGamesRoot() string {
	desktop := clipDesktop()
	if desktop == "" {
		return ""
	}
	if entries, err := os.ReadDir(desktop); err == nil {
		for _, entry := range entries {
			if entry.IsDir() && strings.EqualFold(entry.Name(), clipGamesFolderName) {
				return filepath.Join(desktop, entry.Name())
			}
		}
	}
	return filepath.Join(desktop, clipGamesFolderName)
}

func clipProjectsRoot() string {
	desktop := clipDesktop()
	if desktop == "" {
		return ""
	}
	return filepath.Join(desktop, clipProjectsFolderName)
}

func loadCustomGameAliases() map[string][]string {
	result := map[string][]string{}
	dir, err := os.UserConfigDir()
	if err != nil {
		return result
	}
	data, err := os.ReadFile(filepath.Join(dir, "MAC-DOW", "game-aliases.json"))
	if err != nil || len(data) > 64*1024 {
		return result
	}
	var raw map[string][]string
	if json.Unmarshal(data, &raw) != nil {
		return result
	}
	for folder, aliases := range raw {
		key := normalizeGameName(folder)
		for _, alias := range aliases {
			if n := normalizeGameName(alias); n != "" && key != "" {
				result[key] = append(result[key], n)
			}
		}
	}
	return result
}

// listClipGames returns each real game folder in root with the names it answers
// to: its own, the built-in alias group, custom aliases and any symlink (BO2 ->
// Black Ops II) that points at it. Hidden folders and Music/Send2Mac are left out.
func listClipGames(root string) ([]clipGame, error) {
	entries, err := os.ReadDir(root)
	if err != nil {
		return nil, err
	}
	custom := loadCustomGameAliases()
	byPath := map[string]*clipGame{}
	var games []*clipGame
	var links []os.DirEntry
	for _, entry := range entries {
		name := entry.Name()
		if strings.HasPrefix(name, ".") || clipNonGameFolders[strings.ToLower(name)] {
			continue
		}
		if entry.Type()&fs.ModeSymlink != 0 {
			links = append(links, entry)
			continue
		}
		if !entry.IsDir() {
			continue
		}
		full := filepath.Join(root, name)
		key := normalizeGameName(name)
		aliases := map[string]bool{}
		if key != "" {
			aliases[key] = true
		}
		for _, group := range clipAliasGroups {
			for _, member := range group {
				if member == key {
					for _, alias := range group {
						aliases[alias] = true
					}
				}
			}
		}
		for _, alias := range custom[key] {
			aliases[alias] = true
		}
		game := &clipGame{Name: name, Path: full}
		for alias := range aliases {
			game.Aliases = append(game.Aliases, alias)
		}
		games = append(games, game)
		byPath[full] = game
	}
	for _, link := range links {
		target, err := filepath.EvalSymlinks(filepath.Join(root, link.Name()))
		if err != nil {
			continue
		}
		resolvedRoot, err := filepath.EvalSymlinks(root)
		if err != nil {
			resolvedRoot = root
		}
		if filepath.Dir(target) != resolvedRoot {
			continue
		}
		if game := byPath[filepath.Join(root, filepath.Base(target))]; game != nil {
			if n := normalizeGameName(link.Name()); n != "" {
				game.Aliases = append(game.Aliases, n)
			}
		}
	}
	result := make([]clipGame, 0, len(games))
	for _, game := range games {
		sort.Strings(game.Aliases)
		game.Aliases = compactStrings(game.Aliases)
		result = append(result, *game)
	}
	sort.Slice(result, func(i, j int) bool { return strings.ToLower(result[i].Name) < strings.ToLower(result[j].Name) })
	return result, nil
}

func compactStrings(values []string) []string {
	out := values[:0]
	for i, v := range values {
		if i == 0 || v != values[i-1] {
			out = append(out, v)
		}
	}
	return out
}

// resolveClipGame finds the folder a typed or chosen game name means: an exact
// folder name first, then the same name ignoring case and punctuation, then an alias.
func resolveClipGame(games []clipGame, input string) (clipGame, bool) {
	input = strings.TrimSpace(input)
	if input == "" {
		return clipGame{}, false
	}
	for _, game := range games {
		if game.Name == input {
			return game, true
		}
	}
	key := normalizeGameName(input)
	if key == "" {
		return clipGame{}, false
	}
	for _, game := range games {
		if normalizeGameName(game.Name) == key {
			return game, true
		}
	}
	for _, game := range games {
		for _, alias := range game.Aliases {
			if alias == key {
				return game, true
			}
		}
	}
	return clipGame{}, false
}

func sanitizeGameFolderName(raw string) string {
	var b strings.Builder
	for _, r := range strings.TrimSpace(raw) {
		if r < 32 || strings.ContainsRune(`/\:*?"<>|`, r) {
			b.WriteRune(' ')
		} else {
			b.WriteRune(r)
		}
	}
	cleaned := strings.TrimLeft(strings.Join(strings.Fields(b.String()), " "), ". ")
	for len(cleaned) > 80 {
		_, size := utf8.DecodeLastRuneInString(cleaned)
		cleaned = cleaned[:len(cleaned)-size]
	}
	return strings.TrimSpace(cleaned)
}

// ensureClipGame resolves input to an existing game folder, or creates a new one
// when nothing matches. It never renames or replaces an existing folder.
func ensureClipGame(root, input string) (clipGame, bool, error) {
	if root == "" {
		return clipGame{}, false, errors.New("the Mac's Desktop folder is unavailable")
	}
	if err := os.MkdirAll(root, 0755); err != nil {
		return clipGame{}, false, err
	}
	games, err := listClipGames(root)
	if err != nil {
		return clipGame{}, false, err
	}
	if game, ok := resolveClipGame(games, input); ok {
		return game, false, nil
	}
	name := sanitizeGameFolderName(input)
	if name == "" || clipNonGameFolders[strings.ToLower(name)] {
		return clipGame{}, false, errors.New("choose a valid game folder name")
	}
	full := filepath.Join(root, name)
	if err := os.Mkdir(full, 0755); err != nil {
		if errors.Is(err, os.ErrExist) {
			if info, statErr := os.Lstat(full); statErr == nil && info.IsDir() {
				return clipGame{Name: name, Path: full, Aliases: []string{normalizeGameName(name)}}, false, nil
			}
			return clipGame{}, false, errors.New("a file with that name is already in Edit CLips")
		}
		return clipGame{}, false, err
	}
	games, _ = listClipGames(root)
	if game, ok := resolveClipGame(games, name); ok {
		return game, true, nil
	}
	return clipGame{Name: name, Path: full, Aliases: []string{normalizeGameName(name)}}, true, nil
}

// collectClipVideos lists the video files in path (a file, or a folder and all
// its subfolders). Hidden files, symlinks, audio, JSON and other files are skipped.
func collectClipVideos(path string) []string {
	info, err := os.Lstat(path)
	if err != nil || info.Mode()&fs.ModeSymlink != 0 {
		return nil
	}
	if info.Mode().IsRegular() {
		if isClipVideo(path) && !hiddenSharedName(filepath.Base(path)) {
			return []string{path}
		}
		return nil
	}
	if !info.IsDir() {
		return nil
	}
	var files []string
	_ = filepath.WalkDir(path, func(current string, entry fs.DirEntry, err error) error {
		if err != nil {
			return nil
		}
		if current == path {
			return nil
		}
		if hiddenSharedName(entry.Name()) || entry.Type()&fs.ModeSymlink != 0 {
			if entry.IsDir() {
				return filepath.SkipDir
			}
			return nil
		}
		if entry.IsDir() {
			if rel, rerr := filepath.Rel(path, current); rerr == nil && strings.Count(filepath.ToSlash(rel), "/") >= maxClipScanDepth {
				return filepath.SkipDir
			}
			return nil
		}
		if entry.Type().IsRegular() && isClipVideo(entry.Name()) {
			files = append(files, current)
			if len(files) >= maxClipFiles {
				return filepath.SkipAll
			}
		}
		return nil
	})
	sort.Strings(files)
	return files
}

type clipIndexEntry struct {
	path string
	info os.FileInfo
}

// clipFolderIndex maps sizes to the videos already somewhere in a game folder,
// including its subfolders, so a clip filed by hand in "Edit Test/" still counts.
func clipFolderIndex(folder string) map[int64][]clipIndexEntry {
	index := map[int64][]clipIndexEntry{}
	for _, path := range collectClipVideos(folder) {
		if info, err := os.Lstat(path); err == nil && info.Mode().IsRegular() {
			index[info.Size()] = append(index[info.Size()], clipIndexEntry{path: path, info: info})
		}
	}
	return index
}

func clipFileKey(path string, info os.FileInfo) string {
	return path + "\x00" + strconv.FormatInt(info.Size(), 10) + "\x00" + strconv.FormatInt(info.ModTime().UnixNano(), 10)
}

// sameClipContent compares two files byte for byte. Results are remembered while
// neither file changes, so the library does not reread large clips on every refresh.
func sameClipContent(a string, ai os.FileInfo, b string, bi os.FileInfo) bool {
	if ai.Size() != bi.Size() {
		return false
	}
	if os.SameFile(ai, bi) {
		return true
	}
	ka, kb := clipFileKey(a, ai), clipFileKey(b, bi)
	if kb < ka {
		ka, kb = kb, ka
	}
	key := ka + "\x01" + kb
	if cached, ok := clipSameContent.Load(key); ok {
		return cached.(bool)
	}
	same := filesEqual(a, b)
	clipSameContent.Store(key, same)
	return same
}

func filesEqual(a, b string) bool {
	fa, err := os.Open(a)
	if err != nil {
		return false
	}
	defer fa.Close()
	fb, err := os.Open(b)
	if err != nil {
		return false
	}
	defer fb.Close()
	bufA, bufB := make([]byte, 1<<20), make([]byte, 1<<20)
	for {
		na, errA := io.ReadFull(fa, bufA)
		nb, errB := io.ReadFull(fb, bufB)
		if na != nb || !bytes.Equal(bufA[:na], bufB[:nb]) {
			return false
		}
		doneA := errA == io.EOF || errA == io.ErrUnexpectedEOF
		doneB := errB == io.EOF || errB == io.ErrUnexpectedEOF
		if doneA || doneB {
			return doneA && doneB
		}
		if errA != nil || errB != nil {
			return false
		}
	}
}

func findCopiedClip(index map[int64][]clipIndexEntry, path string, info os.FileInfo) (string, bool) {
	for _, candidate := range index[info.Size()] {
		if sameClipContent(path, info, candidate.path, candidate.info) {
			return candidate.path, true
		}
	}
	return "", false
}

func randomSuffix() string {
	var b [8]byte
	_, _ = rand.Read(b[:])
	return hex.EncodeToString(b[:])
}

// publishWithoutReplacing gives staging a visible name in folder. A hard link
// fails instead of replacing an existing file, even one created a moment ago by
// another program, so nothing in a game folder is ever overwritten.
func publishWithoutReplacing(staging, folder, name string, source os.FileInfo, sourcePath string) (string, bool, error) {
	for index := 1; index <= 10000; index++ {
		candidate := filepath.Join(folder, uniqueTransferName(name, index, false))
		if existing, err := os.Lstat(candidate); err == nil {
			if existing.Mode().IsRegular() && sameClipContent(sourcePath, source, candidate, existing) {
				return candidate, true, nil
			}
			continue
		} else if !errors.Is(err, os.ErrNotExist) {
			return "", false, err
		}
		err := os.Link(staging, candidate)
		if err == nil {
			return candidate, false, nil
		}
		if errors.Is(err, os.ErrExist) {
			continue
		}
		// A volume without hard links: create the name exclusively and copy into it.
		if copyErr := copyRegularFile(staging, candidate); copyErr == nil {
			return candidate, false, nil
		} else if errors.Is(copyErr, os.ErrExist) {
			continue
		} else {
			return "", false, copyErr
		}
	}
	return "", false, errors.New("too many clips with the same name")
}

// copyClipsToGame copies videos into a game folder. It is safe to call from
// several transfers at once: copies run one at a time, and each is checked
// against everything already in the folder, including the batch's earlier clips.
func copyClipsToGame(sources []string, game clipGame) clipCopyResult {
	result := clipCopyResult{Game: game.Name, Folder: game.Path}
	clipCopyMu.Lock()
	defer clipCopyMu.Unlock()
	if info, err := os.Stat(game.Path); err != nil || !info.IsDir() {
		result.Errors = append(result.Errors, "The game folder "+game.Name+" is unavailable.")
		return result
	}
	index := clipFolderIndex(game.Path)
	for _, source := range sources {
		info, err := os.Lstat(source)
		if err != nil || !info.Mode().IsRegular() || !isClipVideo(source) {
			result.Skipped++
			continue
		}
		if _, found := findCopiedClip(index, source, info); found {
			result.Existing++
			continue
		}
		staging := filepath.Join(game.Path, ".mac-lan-clip-"+randomSuffix()+".partial")
		if err := copyRegularFile(source, staging); err != nil {
			_ = os.Remove(staging)
			result.Errors = append(result.Errors, filepath.Base(source)+": "+clipErrorText(err))
			continue
		}
		staged, err := os.Lstat(staging)
		if err != nil || staged.Size() != info.Size() {
			_ = os.Remove(staging)
			result.Errors = append(result.Errors, filepath.Base(source)+": the copy was incomplete")
			continue
		}
		_ = os.Chmod(staging, 0644)
		dest, existed, err := publishWithoutReplacing(staging, game.Path, filepath.Base(source), info, source)
		_ = os.Remove(staging)
		if err != nil {
			result.Errors = append(result.Errors, filepath.Base(source)+": "+clipErrorText(err))
			continue
		}
		if existed {
			result.Existing++
			continue
		}
		if destInfo, err := os.Lstat(dest); err == nil {
			index[destInfo.Size()] = append(index[destInfo.Size()], clipIndexEntry{path: dest, info: destInfo})
		}
		result.Added++
		result.Copied = append(result.Copied, filepath.Base(dest))
	}
	return result
}

func clipErrorText(err error) string {
	switch {
	case errors.Is(err, syscall.ENOSPC):
		return "the Mac's disk is full"
	case errors.Is(err, os.ErrPermission):
		return "mac-lan is not allowed to write there (System Settings > Privacy & Security > Files and Folders)"
	default:
		return "could not be copied"
	}
}

// Transfer batches: Windows sends one game choice with every clip of a drop and
// later asks how the copies went.
type clipBatch struct {
	Received int            `json:"received"`
	Finished int            `json:"finished"`
	Result   clipCopyResult `json:"result"`
	updated  time.Time
}

var (
	clipBatchesMu sync.Mutex
	clipBatches   = map[string]*clipBatch{}
)

func validBatchID(id string) bool {
	if len(id) < 8 || len(id) > 64 {
		return false
	}
	for _, r := range id {
		if !(r >= 'a' && r <= 'z' || r >= 'A' && r <= 'Z' || r >= '0' && r <= '9' || r == '-') {
			return false
		}
	}
	return true
}

func clipBatchUpdate(id string, change func(*clipBatch)) {
	if !validBatchID(id) {
		return
	}
	clipBatchesMu.Lock()
	defer clipBatchesMu.Unlock()
	now := time.Now()
	for key, batch := range clipBatches {
		if now.Sub(batch.updated) > time.Hour {
			delete(clipBatches, key)
		}
	}
	batch := clipBatches[id]
	if batch == nil {
		if len(clipBatches) >= 256 {
			return
		}
		batch = &clipBatch{}
		clipBatches[id] = batch
	}
	change(batch)
	batch.updated = now
}

func clipBatchSnapshot(id string) (clipBatch, bool) {
	clipBatchesMu.Lock()
	defer clipBatchesMu.Unlock()
	batch := clipBatches[id]
	if batch == nil {
		return clipBatch{}, false
	}
	snapshot := *batch
	snapshot.Result.Errors = append([]string(nil), batch.Result.Errors...)
	snapshot.Result.Copied = append([]string(nil), batch.Result.Copied...)
	return snapshot, true
}

func decodeHeaderText(value string, limit int) (string, bool) {
	if value == "" {
		return "", true
	}
	if len(value) > limit*2 {
		return "", false
	}
	data, err := base64.RawURLEncoding.Strict().DecodeString(value)
	if err != nil || !utf8.Valid(data) || len(data) > limit {
		return "", false
	}
	return string(data), true
}

// organizeTransferredClips runs after the After Effects handoff. path is where
// the transfer ended up (the project's Footage folder or Desktop/mac-lan).
var organizeTransferredClips = func(path string, gameName, batch string) {
	result := clipCopyResult{Game: gameName}
	defer func() {
		clipBatchUpdate(batch, func(b *clipBatch) { b.Finished++; b.Result.merge(result) })
	}()
	videos := collectClipVideos(path)
	if len(videos) == 0 {
		return
	}
	game, _, err := ensureClipGame(clipGamesRoot(), gameName)
	if err != nil {
		result.Errors = append(result.Errors, "Could not open the game folder "+gameName+": "+err.Error())
		return
	}
	result = copyClipsToGame(videos, game)
}

// Thumbnails.

func clipCacheDir() string {
	if clipCacheOverride != "" {
		return clipCacheOverride
	}
	dir, err := os.UserCacheDir()
	if err != nil {
		return ""
	}
	return filepath.Join(dir, "MAC-DOW", "thumbnails")
}

func clipThumbKey(path string, info os.FileInfo, width int) string {
	sum := sha256.Sum256([]byte(clipFileKey(path, info) + "\x00" + strconv.Itoa(width)))
	return hex.EncodeToString(sum[:16])
}

// renderClipThumbnail writes one frame of video to a cache file and returns its
// bytes. AVFoundation (through the native helper) handles MP4, MOV and most
// camera formats; VLC, when installed, handles WebM, MKV and the rest.
func renderClipThumbnail(path string, width int) ([]byte, error) {
	info, err := os.Stat(path)
	if err != nil || !info.Mode().IsRegular() {
		return nil, os.ErrNotExist
	}
	cacheDir := clipCacheDir()
	if cacheDir == "" {
		return nil, errors.New("no cache folder")
	}
	key := clipThumbKey(path, info, width)
	cached := filepath.Join(cacheDir, key+".img")
	if data, err := os.ReadFile(cached); err == nil && len(data) > 0 {
		return data, nil
	}
	if failed, ok := clipThumbFailures.Load(key); ok && time.Since(failed.(time.Time)) < 10*time.Minute {
		return nil, errors.New("no preview")
	}
	clipThumbSlots <- struct{}{}
	defer func() { <-clipThumbSlots }()
	if data, err := os.ReadFile(cached); err == nil && len(data) > 0 {
		return data, nil
	}
	if err := os.MkdirAll(cacheDir, 0700); err != nil {
		return nil, err
	}
	work, err := os.MkdirTemp(cacheDir, ".render-")
	if err != nil {
		return nil, err
	}
	defer os.RemoveAll(work)
	var data []byte
	if clipThumbnailHelper != "" {
		out := filepath.Join(work, "frame.jpg")
		ctx, cancel := context.WithTimeout(context.Background(), clipThumbTimeout)
		if runClipThumbnailCommand(ctx, clipThumbnailHelper, "--thumbnail", path, out, strconv.Itoa(width)) == nil {
			data, _ = os.ReadFile(out)
		}
		cancel()
	}
	if len(data) == 0 {
		if _, err := os.Stat(clipVLCPath); err == nil {
			for _, start := range []string{"1", "0"} {
				ctx, cancel := context.WithTimeout(context.Background(), 12*time.Second)
				_ = runClipThumbnailCommand(ctx, clipVLCPath, "-I", "dummy", "--ignore-config", "--no-audio", "--no-video-title-show",
					"--vout=dummy", "--video-filter=scene", "--scene-format=png", "--scene-width="+strconv.Itoa(width), "--scene-ratio=10000",
					"--scene-prefix=still", "--scene-path="+work, "--start-time="+start, "--stop-time="+start+".4", "--play-and-exit", path)
				cancel()
				if frame, err := os.ReadFile(filepath.Join(work, "still00001.png")); err == nil && len(frame) > 0 {
					data = frame
					break
				}
			}
		}
	}
	if len(data) == 0 {
		clipThumbFailures.Store(key, time.Now())
		return nil, errors.New("no preview")
	}
	temporary := cached + "." + randomSuffix() + ".tmp"
	if os.WriteFile(temporary, data, 0600) == nil {
		_ = os.Rename(temporary, cached)
	}
	_ = os.Remove(temporary)
	return data, nil
}

// Library.

func scanClipProjects(root string) []clipProject {
	entries, err := os.ReadDir(root)
	if err != nil {
		return nil
	}
	var projects []clipProject
	for _, entry := range entries {
		if !entry.IsDir() || strings.HasPrefix(entry.Name(), ".") {
			continue
		}
		dir := filepath.Join(root, entry.Name())
		footage := ""
		if children, err := os.ReadDir(dir); err == nil {
			for _, child := range children {
				if child.IsDir() && strings.EqualFold(child.Name(), "Footage") {
					footage = filepath.Join(dir, child.Name())
					break
				}
			}
		}
		if footage == "" {
			continue
		}
		project := clipProject{Name: entry.Name(), Path: dir, Footage: footage}
		for _, path := range collectClipVideos(footage) {
			info, err := os.Lstat(path)
			if err != nil {
				continue
			}
			rel, _ := filepath.Rel(footage, path)
			project.Clips = append(project.Clips, clipEntry{Path: path, Rel: filepath.ToSlash(rel), Name: filepath.Base(path),
				Ext: strings.TrimPrefix(strings.ToLower(filepath.Ext(path)), "."), Bytes: info.Size(), Modified: info.ModTime().UTC()})
		}
		if len(project.Clips) > 0 {
			projects = append(projects, project)
		}
	}
	sort.Slice(projects, func(i, j int) bool { return strings.ToLower(projects[i].Name) < strings.ToLower(projects[j].Name) })
	return projects
}

func markCopiedClips(projects []clipProject, game clipGame) {
	if game.Path == "" {
		return
	}
	index := clipFolderIndex(game.Path)
	for p := range projects {
		for c := range projects[p].Clips {
			clip := &projects[p].Clips[c]
			if info, err := os.Lstat(clip.Path); err == nil {
				_, clip.Copied = findCopiedClip(index, clip.Path, info)
			}
		}
	}
}

// insideFolder reports whether path (already cleaned and symlink-free) is inside root.
func insideFolder(root, path string) bool {
	if root == "" {
		return false
	}
	resolved, err := filepath.EvalSymlinks(root)
	if err != nil {
		return false
	}
	rel, err := filepath.Rel(resolved, path)
	return err == nil && rel != "." && rel != ".." && !strings.HasPrefix(rel, ".."+string(filepath.Separator))
}

// libraryClipPath accepts only a video inside AE Projects or Edit CLips.
func libraryClipPath(raw string, allowGames bool) (string, bool) {
	if raw == "" || !filepath.IsAbs(raw) {
		return "", false
	}
	resolved, err := filepath.EvalSymlinks(filepath.Clean(raw))
	if err != nil || !isClipVideo(resolved) {
		return "", false
	}
	if insideFolder(clipProjectsRoot(), resolved) || allowGames && insideFolder(clipGamesRoot(), resolved) {
		return resolved, true
	}
	return "", false
}

type clipRequest struct {
	Game  string   `json:"game"`
	Name  string   `json:"name"`
	Paths []string `json:"paths"`
}

func writeClipJSON(w http.ResponseWriter, value any) {
	w.Header().Set("Content-Type", "application/json")
	_ = json.NewEncoder(w).Encode(value)
}

func (t *transferReceiver) serveClips(w http.ResponseWriter, r *http.Request, peerAllowed func(string) bool) {
	if !t.authorized(r, peerAllowed) {
		transferError(w, http.StatusForbidden, "Pair with this Mac before using the clip library.")
		return
	}
	w.Header().Set("Cache-Control", "no-store")
	gamesRoot := clipGamesRoot()
	readRequest := func() clipRequest {
		var req clipRequest
		if r.Body != nil {
			_ = json.NewDecoder(io.LimitReader(r.Body, 1<<20)).Decode(&req)
		}
		return req
	}
	switch {
	case r.URL.Path == "/app/clips/games" && r.Method == http.MethodGet:
		games, err := listClipGames(gamesRoot)
		if err != nil && !errors.Is(err, os.ErrNotExist) {
			transferError(w, http.StatusInternalServerError, "The Mac could not read Desktop/"+clipGamesFolderName+".")
			return
		}
		if games == nil {
			games = []clipGame{}
		}
		writeClipJSON(w, map[string]any{"ok": true, "root": gamesRoot, "games": games})
	case r.URL.Path == "/app/clips/games" && r.Method == http.MethodPost:
		req := readRequest()
		game, created, err := ensureClipGame(gamesRoot, req.Name)
		if err != nil {
			transferError(w, http.StatusBadRequest, "The Mac could not create that game folder: "+err.Error()+".")
			return
		}
		writeClipJSON(w, map[string]any{"ok": true, "game": game, "created": created})
	case r.URL.Path == "/app/clips/library" && r.Method == http.MethodGet:
		gameName, ok := decodeHeaderText(r.URL.Query().Get("game"), 256)
		if !ok {
			transferError(w, http.StatusBadRequest, "Choose a valid game.")
			return
		}
		games, _ := listClipGames(gamesRoot)
		if games == nil {
			games = []clipGame{}
		}
		projects := scanClipProjects(clipProjectsRoot())
		if projects == nil {
			projects = []clipProject{}
		}
		selected, found := resolveClipGame(games, gameName)
		if found {
			markCopiedClips(projects, selected)
		}
		writeClipJSON(w, map[string]any{"ok": true, "projectsRoot": clipProjectsRoot(), "gamesRoot": gamesRoot, "games": games,
			"game": selected.Name, "projects": projects, "vlc": fileExists(clipVLCPath)})
	case r.URL.Path == "/app/clips/thumbnail" && r.Method == http.MethodGet:
		raw, ok := decodeHeaderText(r.URL.Query().Get("path"), 4096)
		path, allowed := libraryClipPath(raw, true)
		if !ok || !allowed {
			transferError(w, http.StatusNotFound, "That clip is not in AE Projects or Edit CLips.")
			return
		}
		width, _ := strconv.Atoi(r.URL.Query().Get("w"))
		if width <= 0 {
			width = clipThumbDefaultWidth
		}
		width = min(max(width, 64), clipThumbMaxWidth)
		data, err := renderClipThumbnail(path, width)
		if err != nil {
			transferError(w, http.StatusNotFound, "No preview is available for this clip.")
			return
		}
		w.Header().Set("Content-Type", http.DetectContentType(data))
		w.Header().Set("Cache-Control", "private, max-age=3600")
		_, _ = w.Write(data)
	case r.URL.Path == "/app/clips/copy" && r.Method == http.MethodPost:
		req := readRequest()
		if len(req.Paths) == 0 || len(req.Paths) > maxClipFiles {
			transferError(w, http.StatusBadRequest, "Choose the clips to copy.")
			return
		}
		games, _ := listClipGames(gamesRoot)
		game, found := resolveClipGame(games, req.Game)
		if !found {
			transferError(w, http.StatusBadRequest, "Choose a game folder first.")
			return
		}
		var sources []string
		rejected := 0
		for _, raw := range req.Paths {
			if path, ok := libraryClipPath(raw, false); ok {
				sources = append(sources, path)
			} else {
				rejected++
			}
		}
		result := copyClipsToGame(sources, game)
		result.Skipped += rejected
		writeClipJSON(w, map[string]any{"ok": true, "result": result})
	case r.URL.Path == "/app/clips/reveal" && r.Method == http.MethodPost:
		req := readRequest()
		target := gamesRoot
		if req.Game != "" {
			games, _ := listClipGames(gamesRoot)
			game, found := resolveClipGame(games, req.Game)
			if !found {
				transferError(w, http.StatusNotFound, "That game folder is no longer in Edit CLips.")
				return
			}
			target = game.Path
		}
		if err := os.MkdirAll(target, 0755); err != nil {
			transferError(w, http.StatusInternalServerError, "The Mac could not open "+filepath.Base(target)+".")
			return
		}
		openInFinder(target)
		w.WriteHeader(http.StatusNoContent)
	case r.URL.Path == "/app/clips/batch" && r.Method == http.MethodGet:
		id := r.URL.Query().Get("id")
		batch, found := clipBatchSnapshot(id)
		if !validBatchID(id) || !found {
			writeClipJSON(w, map[string]any{"ok": true, "known": false})
			return
		}
		writeClipJSON(w, map[string]any{"ok": true, "known": true, "received": batch.Received, "finished": batch.Finished, "result": batch.Result})
	default:
		transferError(w, http.StatusNotFound, fmt.Sprintf("Unknown clip library request %s %s.", r.Method, r.URL.Path))
	}
}

func fileExists(path string) bool {
	_, err := os.Stat(path)
	return err == nil
}
