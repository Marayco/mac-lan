package main

import (
	"archive/zip"
	"bytes"
	"encoding/base64"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"testing"
)

func sharedRequest(token, method, target string) *http.Request {
	r := httptest.NewRequest(method, "https://mac.example"+target, nil)
	r.RemoteAddr = "192.168.1.2:12345"
	if token != "" {
		r.Header.Set("Authorization", "Bearer "+token)
	}
	return r
}

func serveSharedFixture(receiver *transferReceiver, r *http.Request) *httptest.ResponseRecorder {
	w := httptest.NewRecorder()
	receiver.serveShared(w, r, privateIP)
	return w
}

func sharedName(name string) string { return base64.RawURLEncoding.EncodeToString([]byte(name)) }

func TestSharedFolderListsTopLevelItemsOnly(t *testing.T) {
	receiver, token, _ := transferFixture(t)
	if err := os.MkdirAll(filepath.Join(receiver.root, "Photos", "Trip"), 0700); err != nil {
		t.Fatal(err)
	}
	for name, value := range map[string]string{"report.pdf": "12345", ".DS_Store": "x", ".macdow-transfer-1": "partial", "Photos/Trip/a.jpg": "abc", "Photos/b.jpg": "de"} {
		if err := os.WriteFile(filepath.Join(receiver.root, filepath.FromSlash(name)), []byte(value), 0600); err != nil {
			t.Fatal(err)
		}
	}
	_ = os.Symlink(filepath.Join(receiver.root, "report.pdf"), filepath.Join(receiver.root, "link.pdf"))
	w := serveSharedFixture(receiver, sharedRequest(token, http.MethodGet, "/shared"))
	if w.Code != http.StatusOK {
		t.Fatalf("status %d: %s", w.Code, w.Body.String())
	}
	var body struct {
		OK      bool          `json:"ok"`
		Entries []sharedEntry `json:"entries"`
	}
	if err := json.Unmarshal(w.Body.Bytes(), &body); err != nil || !body.OK {
		t.Fatalf("invalid listing %q", w.Body.String())
	}
	got := map[string]sharedEntry{}
	for _, entry := range body.Entries {
		got[entry.Name] = entry
	}
	if len(got) != 2 || got["report.pdf"].Bytes != 5 || got["report.pdf"].Folder || !got["Photos"].Folder || got["Photos"].Bytes != 5 {
		t.Fatalf("unexpected entries %+v", body.Entries)
	}
}

func TestSharedFolderRequiresThePairedPC(t *testing.T) {
	receiver, _, revoke := transferFixture(t)
	if w := serveSharedFixture(receiver, sharedRequest("", http.MethodGet, "/shared")); w.Code != http.StatusForbidden {
		t.Fatalf("unauthenticated listing allowed: %d", w.Code)
	}
	revoke()
	if w := serveSharedFixture(receiver, sharedRequest(receiver.credentialToken(), http.MethodGet, "/shared")); w.Code != http.StatusForbidden {
		t.Fatalf("revoked pairing allowed: %d", w.Code)
	}
}

func (t *transferReceiver) credentialToken() string {
	t.mu.Lock()
	defer t.mu.Unlock()
	if t.credential == nil {
		return ""
	}
	return t.credential.token
}

func TestSharedFolderDownloadsAFile(t *testing.T) {
	receiver, token, _ := transferFixture(t)
	if err := secureTransferRoot(receiver.root); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(receiver.root, "notes.txt"), []byte("hello"), 0600); err != nil {
		t.Fatal(err)
	}
	w := serveSharedFixture(receiver, sharedRequest(token, http.MethodGet, "/shared/item?name="+sharedName("notes.txt")))
	if w.Code != http.StatusOK || w.Body.String() != "hello" || w.Header().Get("X-MacDow-Kind") != "file" || w.Header().Get("Content-Length") != "5" {
		t.Fatalf("download failed: %d %q %v", w.Code, w.Body.String(), w.Header())
	}
	for _, name := range []string{"../secret", ".DS_Store", "a/b", "missing.txt"} {
		if w := serveSharedFixture(receiver, sharedRequest(token, http.MethodGet, "/shared/item?name="+sharedName(name))); w.Code == http.StatusOK {
			t.Fatalf("%q was served", name)
		}
	}
}

func TestSharedFolderDownloadsAFolderAsZIP(t *testing.T) {
	receiver, token, _ := transferFixture(t)
	if err := os.MkdirAll(filepath.Join(receiver.root, "Photos", "Trip"), 0700); err != nil {
		t.Fatal(err)
	}
	_ = os.WriteFile(filepath.Join(receiver.root, "Photos", "Trip", "a.jpg"), []byte("abc"), 0600)
	_ = os.WriteFile(filepath.Join(receiver.root, "Photos", ".DS_Store"), []byte("x"), 0600)
	w := serveSharedFixture(receiver, sharedRequest(token, http.MethodGet, "/shared/item?name="+sharedName("Photos")))
	if w.Code != http.StatusOK || w.Header().Get("X-MacDow-Kind") != "folder" {
		t.Fatalf("folder download failed: %d %s", w.Code, w.Body.String())
	}
	archive, err := zip.NewReader(bytes.NewReader(w.Body.Bytes()), int64(w.Body.Len()))
	if err != nil {
		t.Fatal(err)
	}
	names := map[string]string{}
	for _, file := range archive.File {
		reader, err := file.Open()
		if err != nil {
			t.Fatal(err)
		}
		data, _ := io.ReadAll(reader)
		reader.Close()
		names[file.Name] = string(data)
	}
	if len(names) != 2 || names["Trip/a.jpg"] != "abc" {
		t.Fatalf("unexpected archive %v", names)
	}
}

func TestSharedFolderRevealsItemsInFinder(t *testing.T) {
	receiver, token, _ := transferFixture(t)
	var revealed, opened []string
	oldReveal, oldOpen := revealInFinder, openInFinder
	revealInFinder = func(path string) { revealed = append(revealed, path) }
	openInFinder = func(path string) { opened = append(opened, path) }
	t.Cleanup(func() { revealInFinder, openInFinder = oldReveal, oldOpen })
	if err := secureTransferRoot(receiver.root); err != nil {
		t.Fatal(err)
	}
	_ = os.WriteFile(filepath.Join(receiver.root, "a.txt"), []byte("a"), 0600)
	if w := serveSharedFixture(receiver, sharedRequest(token, http.MethodPost, "/shared/reveal?name="+sharedName("a.txt"))); w.Code != http.StatusNoContent {
		t.Fatalf("reveal failed: %d", w.Code)
	}
	if w := serveSharedFixture(receiver, sharedRequest(token, http.MethodPost, "/shared/reveal")); w.Code != http.StatusNoContent {
		t.Fatalf("open folder failed: %d", w.Code)
	}
	if len(revealed) != 1 || revealed[0] != filepath.Join(receiver.root, "a.txt") || len(opened) != 1 || opened[0] != receiver.root {
		t.Fatalf("revealed %v opened %v", revealed, opened)
	}
	// An upload that asks for it is shown in Finder once it is saved.
	r := transferRequest(token, "b.txt", "file", []byte("bb"))
	r.Header.Set("X-MacDow-Reveal", "1")
	if w := receiveFixture(receiver, r); w.Code != http.StatusOK {
		t.Fatalf("upload failed: %d %s", w.Code, w.Body.String())
	}
	if len(revealed) != 2 || revealed[1] != filepath.Join(receiver.root, "b.txt") {
		t.Fatalf("upload was not revealed: %v", revealed)
	}
	if w := receiveFixture(receiver, transferRequest(token, "c.txt", "file", []byte("c"))); w.Code != http.StatusOK || len(revealed) != 2 {
		t.Fatalf("upload without the request was revealed: %v", revealed)
	}
}
