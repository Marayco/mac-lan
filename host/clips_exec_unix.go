//go:build !windows

package main

import (
	"context"
	"io"
	"os/exec"
	"syscall"
)

// runClipThumbnailCommand runs a frame renderer in its own process group so a
// timeout also stops any helper processes it started (VLC spawns several).
var runClipThumbnailCommand = func(ctx context.Context, name string, args ...string) error {
	cmd := exec.CommandContext(ctx, name, args...)
	cmd.Stdout, cmd.Stderr = io.Discard, io.Discard
	cmd.SysProcAttr = &syscall.SysProcAttr{Setpgid: true}
	cmd.Cancel = func() error {
		if cmd.Process != nil {
			_ = syscall.Kill(-cmd.Process.Pid, syscall.SIGKILL)
		}
		return nil
	}
	return cmd.Run()
}
