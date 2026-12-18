//go:build !windows

package main

import (
	"os/exec"
	"testing"
)

func TestMenuExitErrorTreatsRequestedStopsAsNormal(t *testing.T) {
	terminated := exec.Command("/bin/sh", "-c", "kill -TERM $$").Run()
	if terminated == nil {
		t.Fatal("expected the shell to end from SIGTERM")
	}
	if err := menuExitError(terminated, false); err != nil {
		t.Fatalf("a menu ended by SIGTERM must not report a start failure: %v", err)
	}
	failed := exec.Command("/bin/sh", "-c", "exit 3").Run()
	if menuExitError(failed, false) == nil {
		t.Fatal("a menu that exits with an error must still report it")
	}
	if menuExitError(failed, true) != nil {
		t.Fatal("after the launcher forwarded a stop, the menu's exit is expected")
	}
	if menuExitError(nil, false) != nil {
		t.Fatal("a clean exit is not an error")
	}
}
