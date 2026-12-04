package main

import (
	"archive/zip"
	"context"
	"encoding/base64"
	"encoding/json"
	"io"
	"io/fs"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"time"
)

// The shared folder is Desktop/mac-lan on the Mac. The paired PC lists it, copies
// new items from it and asks Finder to show items it has just sent. Requests name
// top-level items only; a path is never accepted.

const maxSharedEntries = 2000

type sharedEntry struct {
	Name     string    `json:"name"`
	Bytes    int64     `json:"bytes"`
	Modified time.Time `json:"modified"`
	Folder   bool      `json:"folder"`
}

// revealInFinder opens a Finder window with the item selected. Tests replace it.
var revealInFinder = func(path string) {
	command := exec.Command("/usr/bin/open", "-R", path)
	if command.Start() == nil {
		go func() { _ = command.Wait() }()
	}
}

// openInFinder opens a folder in Finder. Tests replace it.
var openInFinder = func(path string) {
	command := exec.Command("/usr/bin/open", path)
	if command.Start() == nil {
		go func() { _ = command.Wait() }()
	}
}

func hiddenSharedName(name string) bool {
	return strings.HasPrefix(name, ".") || strings.EqualFold(name, "Icon\r")
}

func sharedFolderUnavailable(w http.ResponseWriter) {
	transferError(w, http.StatusInternalServerError, "The Mac could not open Desktop/mac-lan. Allow mac-lan to use the Desktop folder in System Settings > Privacy & Security > Files and Folders.")
}

// folderSummary adds up a folder's regular files and finds its newest change, so the
// PC can tell when a folder someone is still copying into has settled.
func folderSummary(root string) (int64, time.Time) {
	var total int64
	var newest time.Time
	count := 0
	_ = filepath.WalkDir(root, func(path string, entry fs.DirEntry, err error) error {
		if err != nil {
			return nil
		}
		count++
		if count > maxTransferEntries {
			return filepath.SkipAll
		}
		info, err := entry.Info()
		if err != nil {
			return nil
		}
		if info.ModTime().After(newest) {
			newest = info.ModTime()
		}
		if info.Mode().IsRegular() {
			total += info.Size()
		}
		return nil
	})
	return total, newest
}

func (t *transferReceiver) listShared() ([]sharedEntry, error) {
	if err := secureTransferRoot(t.root); err != nil {
		return nil, err
	}
	items, err := os.ReadDir(t.root)
	if err != nil {
		return nil, err
	}
	entries := make([]sharedEntry, 0, len(items))
	for _, item := range items {
		name := item.Name()
		if hiddenSharedName(name) || !safeTransferName(name) {
			continue
		}
		info, err := item.Info()
		if err != nil || info.Mode()&os.ModeSymlink != 0 {
			continue
		}
		entry := sharedEntry{Name: name, Modified: info.ModTime().UTC()}
		switch {
		case info.Mode().IsRegular():
			entry.Bytes = info.Size()
		case info.IsDir():
			entry.Folder = true
			bytes, newest := folderSummary(filepath.Join(t.root, name))
			entry.Bytes = bytes
			if newest.After(info.ModTime()) {
				entry.Modified = newest.UTC()
			}
		default:
			continue
		}
		entries = append(entries, entry)
		if len(entries) >= maxSharedEntries {
			break
		}
	}
	return entries, nil
}

// sharedItemName decodes the ?name= parameter; "" with ok=true means the folder itself.
func sharedItemName(r *http.Request) (string, bool) {
	encoded := r.URL.Query().Get("name")
	if encoded == "" {
		return "", true
	}
	if len(encoded) > 320 {
		return "", false
	}
	data, err := base64.RawURLEncoding.Strict().DecodeString(encoded)
	name := string(data)
	if err != nil || !safeTransferName(name) || hiddenSharedName(name) {
		return "", false
	}
	return name, true
}

func (t *transferReceiver) serveShared(w http.ResponseWriter, r *http.Request, peerAllowed func(string) bool) {
	if !t.authorized(r, peerAllowed) {
		transferError(w, http.StatusForbidden, "Pair with this Mac before using the shared folder.")
		return
	}
	w.Header().Set("Cache-Control", "no-store")
	switch {
	case r.URL.Path == "/shared" && r.Method == http.MethodGet:
		entries, err := t.listShared()
		if err != nil {
			sharedFolderUnavailable(w)
			return
		}
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(map[string]any{"ok": true, "folder": "Desktop/mac-lan", "entries": entries})
	case r.URL.Path == "/shared/item" && r.Method == http.MethodGet:
		name, ok := sharedItemName(r)
		if !ok || name == "" {
			transferError(w, http.StatusBadRequest, "Choose an item in the shared folder.")
			return
		}
		t.serveSharedItem(w, r, name)
	case r.URL.Path == "/shared/reveal" && r.Method == http.MethodPost:
		name, ok := sharedItemName(r)
		if !ok {
			transferError(w, http.StatusBadRequest, "Choose an item in the shared folder.")
			return
		}
		if err := secureTransferRoot(t.root); err != nil {
			sharedFolderUnavailable(w)
			return
		}
		if name == "" {
			openInFinder(t.root)
		} else {
			path := filepath.Join(t.root, name)
			if info, err := os.Lstat(path); err != nil || info.Mode()&os.ModeSymlink != 0 {
				transferError(w, http.StatusNotFound, "That item is no longer in the shared folder on the Mac.")
				return
			}
			revealInFinder(path)
		}
		w.WriteHeader(http.StatusNoContent)
	default:
		transferError(w, http.StatusNotFound, "Unknown shared folder request.")
	}
}

func (t *transferReceiver) serveSharedItem(w http.ResponseWriter, r *http.Request, name string) {
	if err := secureTransferRoot(t.root); err != nil {
		sharedFolderUnavailable(w)
		return
	}
	path := filepath.Join(t.root, name)
	info, err := os.Lstat(path)
	if err != nil || info.Mode()&os.ModeSymlink != 0 || !info.Mode().IsRegular() && !info.IsDir() {
		transferError(w, http.StatusNotFound, "That item is no longer in the shared folder on the Mac.")
		return
	}
	ctx, cancel := context.WithCancel(r.Context())
	defer cancel()
	t.mu.Lock()
	credential := t.credential
	t.mu.Unlock()
	if credential != nil {
		stop := context.AfterFunc(credential.ctx, func() { cancel(); _ = http.NewResponseController(w).SetWriteDeadline(time.Now()) })
		defer stop()
	}
	if info.Mode().IsRegular() {
		file, err := os.Open(path)
		if err != nil {
			transferError(w, http.StatusInternalServerError, "The Mac could not read that file.")
			return
		}
		defer file.Close()
		opened, err := file.Stat()
		if err != nil || !os.SameFile(info, opened) || opened.Size() > maxTransferBytes {
			transferError(w, http.StatusConflict, "That file changed while it was being opened. Try again.")
			return
		}
		w.Header().Set("Content-Type", "application/octet-stream")
		w.Header().Set("X-MacDow-Kind", "file")
		w.Header().Set("Content-Length", strconv.FormatInt(opened.Size(), 10))
		_, _ = copyTransfer(ctx, w, io.NewSectionReader(file, 0, opened.Size()), opened.Size())
		return
	}
	// A folder streams as an uncompressed ZIP; the PC extracts it into a staging folder.
	w.Header().Set("Content-Type", "application/zip")
	w.Header().Set("X-MacDow-Kind", "folder")
	archive := zip.NewWriter(w)
	count := 0
	var total int64
	walkErr := filepath.WalkDir(path, func(current string, entry fs.DirEntry, err error) error {
		if err != nil {
			return err
		}
		if ctx.Err() != nil {
			return ctx.Err()
		}
		if current == path {
			return nil
		}
		relative, err := filepath.Rel(path, current)
		if err != nil {
			return err
		}
		relative = filepath.ToSlash(relative)
		if entry.Name() == ".DS_Store" || entry.Type()&fs.ModeSymlink != 0 {
			if entry.IsDir() {
				return filepath.SkipDir
			}
			return nil
		}
		if count++; count > maxTransferEntries || strings.Count(relative, "/") >= maxTransferDepth {
			return errTransfer
		}
		info, err := entry.Info()
		if err != nil {
			return err
		}
		if info.IsDir() {
			_, err = archive.CreateHeader(&zip.FileHeader{Name: relative + "/", Method: zip.Store, Modified: info.ModTime()})
			return err
		}
		if !info.Mode().IsRegular() {
			return nil
		}
		if total += info.Size(); total > maxTransferBytes {
			return errTransfer
		}
		writer, err := archive.CreateHeader(&zip.FileHeader{Name: relative, Method: zip.Store, Modified: info.ModTime()})
		if err != nil {
			return err
		}
		file, err := os.Open(current)
		if err != nil {
			return err
		}
		defer file.Close()
		_, err = copyTransfer(ctx, writer, file, info.Size())
		return err
	})
	if walkErr != nil {
		// Without the ZIP directory the PC rejects the archive, so nothing partial is published.
		return
	}
	_ = archive.Close()
}
