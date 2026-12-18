//go:build windows

package main

import (
	"context"
	"io"
	"os/exec"
)

// The clip library runs on the Mac; this keeps the package building for the
// Windows test run.
var runClipThumbnailCommand = func(ctx context.Context, name string, args ...string) error {
	cmd := exec.CommandContext(ctx, name, args...)
	cmd.Stdout, cmd.Stderr = io.Discard, io.Discard
	return cmd.Run()
}
