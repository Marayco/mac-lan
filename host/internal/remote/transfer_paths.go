package remote

import (
	"errors"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"unicode"
	"unicode/utf8"
)

// Incoming relative names must be ordinary components, never a path alias or
// a Windows device/alternate stream. Validate the entire manifest before saving.
func validTransferRelative(relative string, windows bool) bool {
	if relative == "" || strings.ContainsAny(relative, ":\x00\\") || strings.HasPrefix(relative, "/") || !utf8.ValidString(relative) {
		return false
	}
	for _, name := range strings.Split(relative, "/") {
		if !validTransferName(name, windows) {
			return false
		}
	}
	return true
}

func validTransferName(name string, windows bool) bool {
	if name == "" || name == "." || name == ".." || strings.ContainsAny(name, "/\\\x00") || !utf8.ValidString(name) {
		return false
	}
	if !windows {
		return true
	}
	if strings.HasSuffix(name, ".") || strings.HasSuffix(name, " ") || strings.ContainsAny(name, `<>:"|?*`) || strings.IndexFunc(name, unicode.IsControl) >= 0 {
		return false
	}
	stem := strings.ToUpper(strings.TrimRight(strings.SplitN(name, ".", 2)[0], " "))
	switch stem {
	case "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$":
		return false
	}
	if strings.HasPrefix(stem, "COM") || strings.HasPrefix(stem, "LPT") {
		runes := []rune(stem)
		if len(runes) == 4 && strings.ContainsRune("123456789¹²³", runes[3]) {
			return false
		}
	}
	return true
}

// Windows destinations must not resolve through junctions or linked folders.
// macOS system temporary paths commonly contain /var or /tmp aliases, so retain
// its normal path resolution rather than rejecting those OS-managed ancestors.
func validateTransferDestination(destination string) error {
	if runtime.GOOS != "windows" {
		return nil
	}
	volume := filepath.VolumeName(destination)
	relative := strings.TrimLeft(strings.TrimPrefix(destination, volume), `/\`)
	if !validTransferRelative(filepath.ToSlash(relative), true) {
		return errors.New("the destination contains an unsupported Windows file name")
	}
	for parent := filepath.Dir(destination); ; parent = filepath.Dir(parent) {
		info, err := os.Lstat(parent)
		if err != nil && !os.IsNotExist(err) {
			return err
		}
		if err == nil && info.Mode()&os.ModeSymlink != 0 {
			return errors.New("choose a destination without linked folders")
		}
		if filepath.Dir(parent) == parent {
			break
		}
	}
	return nil
}

// Both paths are in the same directory. A hard link publishes verified bytes
// atomically only if the destination is absent; a check followed by Rename can
// overwrite a file created between the check and publication on Unix and Windows.
// File systems without hard links fail closed instead of falling back to rename.
func publishTransfer(temporary, destination string, overwrite bool) error {
	if err := validateTransferDestination(destination); err != nil {
		return err
	}
	if overwrite {
		return os.Rename(temporary, destination)
	}
	if err := os.Link(temporary, destination); err != nil {
		return err
	}
	// The verified destination is already saved. A failed temporary cleanup must
	// not report the saved copy as a transfer failure; callers also retry removal.
	_ = os.Remove(temporary)
	return nil
}
