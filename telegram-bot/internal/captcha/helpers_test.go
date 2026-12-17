package captcha

import (
	"fmt"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"sync"
	"testing"
	"time"
)

func createTestDataset(t *testing.T, classCount, filesPerClass int) string {
	t.Helper()

	if classCount < 1 || classCount > len(KnownClasses) {
		t.Fatalf("invalid test class count %d", classCount)
	}
	root := t.TempDir()
	for classIndex := 0; classIndex < classCount; classIndex++ {
		classID := KnownClasses[classIndex].ID
		classDir := filepath.Join(root, classID)
		if err := os.MkdirAll(classDir, 0o755); err != nil {
			t.Fatalf("create class dir: %v", err)
		}
		for fileIndex := 0; fileIndex < filesPerClass; fileIndex++ {
			fileName := fmt.Sprintf("%s_%d.JPEG", classID, fileIndex)
			if err := os.WriteFile(
				filepath.Join(classDir, fileName),
				[]byte{0xff, 0xd8, 0xff, 0xd9},
				0o644,
			); err != nil {
				t.Fatalf("write test image: %v", err)
			}
		}
	}
	return root
}

func newTestHTTPServer(t *testing.T, archive []byte) *httptest.Server {
	t.Helper()

	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/imagenette2-320.tgz" {
			http.NotFound(w, r)
			return
		}
		w.Header().Set("Content-Type", "application/gzip")
		_, _ = w.Write(archive)
	}))
	t.Cleanup(server.Close)
	return server
}

func discardTestLogger() *slog.Logger {
	return slog.New(slog.NewTextHandler(io.Discard, &slog.HandlerOptions{Level: slog.LevelError}))
}

type testClock struct {
	mu  sync.Mutex
	now time.Time
}

func (c *testClock) Now() time.Time {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.now
}

func (c *testClock) Advance(duration time.Duration) {
	c.mu.Lock()
	c.now = c.now.Add(duration)
	c.mu.Unlock()
}
