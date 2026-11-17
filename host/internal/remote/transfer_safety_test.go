package remote

import (
	"crypto/sha256"
	"encoding/hex"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"
)

func TestUploadKeepsDestinationCreatedAfterStart(t *testing.T) {
	p := newPair(t)
	allow(t, p.target)
	p.link(t)
	dir := t.TempDir()
	destination := filepath.Join(dir, "race.txt")
	id := newID()
	l := p.origin.current()
	first, err := l.call(msg{T: "put", RID: id, Path: destination, Size: 0}, 5*time.Second)
	if err != nil || !first.OK {
		t.Fatalf("start upload: %+v %v", first, err)
	}
	if err = os.WriteFile(destination, []byte("keep this newer file"), 0o644); err != nil {
		t.Fatal(err)
	}
	sum := sha256.Sum256(nil)
	last, err := l.call(msg{T: "end", RID: id, Sha: hex.EncodeToString(sum[:])}, 5*time.Second)
	if err != nil || last.OK {
		t.Fatalf("destination created during transfer must refuse publication: %+v %v", last, err)
	}
	if body, _ := os.ReadFile(destination); string(body) != "keep this newer file" {
		t.Fatalf("newer destination was changed: %q", body)
	}
	if remaining, _ := filepath.Glob(filepath.Join(dir, ".mac-lan-part-*")); len(remaining) != 0 {
		t.Fatalf("failed upload left temporary files: %v", remaining)
	}
}

func TestPublishTransferNeedsExplicitOverwrite(t *testing.T) {
	dir := t.TempDir()
	source, destination := filepath.Join(dir, "complete.partial"), filepath.Join(dir, "saved.txt")
	if err := os.WriteFile(source, []byte("new"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(destination, []byte("old"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := publishTransfer(source, destination, false); err == nil {
		t.Fatal("no-replace publication accepted an existing destination")
	}
	if body, _ := os.ReadFile(destination); string(body) != "old" {
		t.Fatal("no-replace publication changed the destination")
	}
	if err := publishTransfer(source, destination, true); err != nil {
		t.Fatal("explicit overwrite failed:", err)
	}
	if body, _ := os.ReadFile(destination); string(body) != "new" {
		t.Fatal("explicit overwrite did not publish the verified bytes")
	}
	if err := os.WriteFile(source, []byte("next"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.Remove(destination); err != nil {
		t.Fatal(err)
	}
	if err := publishTransfer(source, destination, false); err != nil {
		t.Fatal("new destination could not be published:", err)
	}
	if _, err := os.Stat(source); !os.IsNotExist(err) {
		t.Fatal("successful publication left its temporary source")
	}
}

func TestTransferRelativeNamesForWindows(t *testing.T) {
	for _, name := range []string{"CON", "con.txt", "aux.json", "NUL.foo", "COM1", "lpt9.txt", "COM¹.log", "CONIN$", "CONOUT$.txt", "CON .txt", "folder/NUL.bin", "folder/a:b", "file.", "file ", "bad?name", "bad\x01name", "../outside", "./file", "folder//file", "/root", `folder\name`} {
		if validTransferRelative(name, true) {
			t.Errorf("unsafe Windows relative name accepted: %q", name)
		}
	}
	for _, name := range []string{"clip café.mp4", "folder/nested/readme.txt", "COM10.txt", "console.txt", ".gitignore", "file..txt", "file with spaces.txt"} {
		if !validTransferRelative(name, true) {
			t.Errorf("ordinary Windows relative name refused: %q", name)
		}
	}
	if !validTransferRelative("CON/file.", false) {
		t.Fatal("Windows-only aliases must not restrict Mac-native names")
	}
}

func TestEmptyFolderTransfersFailClearly(t *testing.T) {
	p := newPair(t)
	allow(t, p.target)
	p.link(t)
	empty := t.TempDir()
	if err := os.Mkdir(filepath.Join(empty, "also-empty"), 0o755); err != nil {
		t.Fatal(err)
	}
	for _, direction := range []string{"push", "pull"} {
		destination := filepath.Join(t.TempDir(), "must-not-appear")
		request := TransferRequest{Direction: direction, Local: empty, Remote: destination}
		if direction == "pull" {
			request.Local, request.Remote = destination, empty
		}
		job, err := p.origin.Transfer(request)
		if err != nil {
			t.Fatal(err)
		}
		view := finish(t, p.origin, job, 10*time.Second)
		if view.State != "failed" || !strings.Contains(view.Error, "empty") {
			t.Fatalf("%s empty folder must explain its limit: %+v", direction, view)
		}
		if _, err := os.Stat(destination); !os.IsNotExist(err) {
			t.Fatalf("%s empty folder must not claim or create a partial result", direction)
		}
	}
}

func TestCancelledTransferDoesNotBeginIO(t *testing.T) {
	j := &Job{cancel: make(chan struct{})}
	close(j.cancel)
	if _, _, _, err := push(nil, j, "missing", "unused", false); err == nil || !strings.Contains(err.Error(), "cancelled") {
		t.Fatalf("cancelled push did filesystem work: %v", err)
	}
	if _, _, err := pull(nil, j, "unused", "missing", false); err == nil || !strings.Contains(err.Error(), "cancelled") {
		t.Fatalf("cancelled pull did network work: %v", err)
	}
	if _, err := putFile(nil, j, "missing", "unused", "", false, false); err == nil || !strings.Contains(err.Error(), "cancelled") {
		t.Fatalf("cancelled file upload began: %v", err)
	}
	if err := getFile(nil, j, "unused", filepath.Join(t.TempDir(), "unused", "file.txt"), false, 0); err == nil || !strings.Contains(err.Error(), "cancelled") {
		t.Fatalf("cancelled file download began: %v", err)
	}
}

func TestWindowsDestinationRejectsLinkedParents(t *testing.T) {
	if runtime.GOOS != "windows" {
		t.Skip("Windows-specific destination protection")
	}
	dir, outside := t.TempDir(), t.TempDir()
	linked := filepath.Join(dir, "linked")
	if err := os.Symlink(outside, linked); err != nil {
		t.Skip("directory links unavailable to this account:", err)
	}
	destination := filepath.Join(linked, "must-not-appear.txt")
	if err := validateTransferDestination(destination); err == nil || !strings.Contains(err.Error(), "linked") {
		t.Fatalf("linked destination parent was allowed: %v", err)
	}
	temporary := filepath.Join(dir, "verified.partial")
	if err := os.WriteFile(temporary, []byte("verified"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := publishTransfer(temporary, destination, false); err == nil {
		t.Fatal("publication followed a linked destination parent")
	}
	if _, err := os.Stat(filepath.Join(outside, "must-not-appear.txt")); !os.IsNotExist(err) {
		t.Fatal("publication escaped through the linked parent")
	}
}

func TestPutRejectsWindowsDeviceDestinations(t *testing.T) {
	if runtime.GOOS != "windows" {
		t.Skip("Windows-specific device destination protection")
	}
	p := newPair(t)
	allow(t, p.target)
	p.link(t)
	dir := t.TempDir()
	for _, name := range []string{"CON.txt", "NUL", "COM¹.log", "trailing. ", "file:stream"} {
		reply, err := p.origin.current().call(msg{T: "put", RID: newID(), Path: filepath.Join(dir, name), Size: 0}, 5*time.Second)
		if err != nil || reply.OK {
			t.Fatalf("unsafe Windows destination %q accepted: %+v %v", name, reply, err)
		}
	}
	remaining, err := os.ReadDir(dir)
	if err != nil || len(remaining) != 0 {
		t.Fatalf("refused destinations must leave no files: %v %v", remaining, err)
	}
}
