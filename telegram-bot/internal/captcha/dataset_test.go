package captcha

import (
	"archive/tar"
	"bytes"
	"compress/gzip"
	"context"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

type testArchiveEntry struct {
	name     string
	body     string
	typeflag byte
	linkname string
}

func makeTestArchive(t *testing.T, entries []testArchiveEntry) []byte {
	t.Helper()

	var archive bytes.Buffer
	gzipWriter := gzip.NewWriter(&archive)
	tarWriter := tar.NewWriter(gzipWriter)

	for _, entry := range entries {
		typeflag := entry.typeflag
		if typeflag == 0 {
			typeflag = tar.TypeReg
		}
		header := &tar.Header{
			Name:     entry.name,
			Mode:     0o644,
			Typeflag: typeflag,
			Linkname: entry.linkname,
		}
		if typeflag == tar.TypeReg {
			header.Size = int64(len(entry.body))
		}
		if err := tarWriter.WriteHeader(header); err != nil {
			t.Fatalf("write tar header %q: %v", entry.name, err)
		}
		if typeflag == tar.TypeReg {
			if _, err := tarWriter.Write([]byte(entry.body)); err != nil {
				t.Fatalf("write tar body %q: %v", entry.name, err)
			}
		}
	}
	if err := tarWriter.Close(); err != nil {
		t.Fatalf("close tar writer: %v", err)
	}
	if err := gzipWriter.Close(); err != nil {
		t.Fatalf("close gzip writer: %v", err)
	}
	return archive.Bytes()
}

func TestExtractDatasetSliceFiltersAndLimits(t *testing.T) {
	t.Parallel()

	entries := []testArchiveEntry{
		{name: "imagenette2-320/train/" + KnownClasses[0].ID + "/train.JPEG", body: "train"},
		{name: "imagenette2-320/val/" + KnownClasses[0].ID + "/readme.txt", body: "not an image"},
		{name: "imagenette2-320/val/n99999999/unknown.JPEG", body: "unknown class"},
		{name: "imagenette2-320/val/" + KnownClasses[0].ID + "/nested/nested.JPEG", body: "nested"},
		{name: "imagenette2-320/val/" + KnownClasses[0].ID + "/../../escape.JPEG", body: "escape"},
		{
			name:     "imagenette2-320/val/" + KnownClasses[0].ID + "/link.JPEG",
			typeflag: tar.TypeSymlink,
			linkname: "/etc/passwd",
		},
	}
	for classIndex := 0; classIndex < 6; classIndex++ {
		classID := KnownClasses[classIndex].ID
		for fileIndex := 0; fileIndex < 3; fileIndex++ {
			extension := ".JPEG"
			if fileIndex == 1 {
				extension = ".jpg"
			}
			entries = append(entries, testArchiveEntry{
				name: "imagenette2-320/val/" + classID + "/" +
					classID + "_" + string(rune('a'+fileIndex)) + extension,
				body: "jpeg-" + classID + "-" + string(rune('a'+fileIndex)),
			})
		}
	}

	destDir := filepath.Join(t.TempDir(), "captcha")
	usable, err := ExtractDatasetSlice(
		bytes.NewReader(makeTestArchive(t, entries)),
		destDir,
		2,
		4,
		nil,
	)
	if err != nil {
		t.Fatalf("ExtractDatasetSlice: %v", err)
	}
	if usable != 6 {
		t.Fatalf("usable classes = %d, want 6", usable)
	}

	dataset, err := LoadDataset(destDir, 4)
	if err != nil {
		t.Fatalf("LoadDataset: %v", err)
	}
	if len(dataset.Classes) != 6 {
		t.Fatalf("loaded classes = %d, want 6", len(dataset.Classes))
	}
	for _, class := range dataset.Classes {
		if len(class.Files) != 2 {
			t.Fatalf("class %s files = %v, want exactly 2 after samples-per-class limit", class.ID, class.Files)
		}
		for _, file := range class.Files {
			if strings.HasSuffix(file, "_c.JPEG") {
				t.Fatalf("file %q exceeded samples-per-class limit", file)
			}
		}
	}

	for _, relativePath := range []string{
		"train",
		filepath.Join(KnownClasses[0].ID, "readme.txt"),
		filepath.Join("n99999999", "unknown.JPEG"),
		filepath.Join(KnownClasses[0].ID, "nested", "nested.JPEG"),
		filepath.Join(KnownClasses[0].ID, "link.JPEG"),
		"escape.JPEG",
	} {
		if _, err := os.Stat(filepath.Join(destDir, relativePath)); !os.IsNotExist(err) {
			t.Fatalf("unexpected extracted path %q (err=%v)", relativePath, err)
		}
	}
}

func TestExtractDatasetSliceRejectsInsufficientClassesAndBrokenArchive(t *testing.T) {
	t.Parallel()

	entries := make([]testArchiveEntry, 0, 2)
	for classIndex := 0; classIndex < 2; classIndex++ {
		classID := KnownClasses[classIndex].ID
		entries = append(entries, testArchiveEntry{
			name: "imagenette2-320/val/" + classID + "/image.JPEG",
			body: "jpeg",
		})
	}

	destDir := filepath.Join(t.TempDir(), "captcha")
	usable, err := ExtractDatasetSlice(
		bytes.NewReader(makeTestArchive(t, entries)),
		destDir,
		1,
		4,
		nil,
	)
	if err == nil || !strings.Contains(err.Error(), "usable classes") {
		t.Fatalf("error = %v, want insufficient classes error", err)
	}
	if usable != 2 {
		t.Fatalf("usable = %d, want 2", usable)
	}

	if _, err := ExtractDatasetSlice(
		bytes.NewReader([]byte("not a gzip archive")),
		t.TempDir(),
		1,
		2,
		nil,
	); err == nil {
		t.Fatal("expected an error for a broken gzip archive")
	}
}

func TestDownloadDatasetStreamsAndActivatesSlice(t *testing.T) {
	t.Parallel()

	entries := make([]testArchiveEntry, 0, 4)
	for classIndex := 0; classIndex < 4; classIndex++ {
		classID := KnownClasses[classIndex].ID
		entries = append(entries, testArchiveEntry{
			name: "imagenette2-320/val/" + classID + "/image.JPEG",
			body: "jpeg-" + classID,
		})
	}
	archive := makeTestArchive(t, entries)

	server := newTestHTTPServer(t, archive)
	destDir := filepath.Join(t.TempDir(), "data", "captcha")
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	dataset, err := DownloadDataset(
		ctx,
		server.Client(),
		server.URL+"/imagenette2-320.tgz",
		destDir,
		1,
		4,
		nil,
	)
	if err != nil {
		t.Fatalf("DownloadDataset: %v", err)
	}
	if len(dataset.Classes) != 4 {
		t.Fatalf("classes = %d, want 4", len(dataset.Classes))
	}
	for _, class := range dataset.Classes {
		if len(class.Files) != 1 {
			t.Fatalf("class %s files = %v, want 1", class.ID, class.Files)
		}
	}
	staging, err := filepath.Glob(filepath.Join(filepath.Dir(destDir), ".captcha-download-*"))
	if err != nil {
		t.Fatalf("glob staging directories: %v", err)
	}
	if len(staging) != 0 {
		t.Fatalf("staging directories were not cleaned up: %v", staging)
	}
}

func TestPrepareDatasetRequiresLocalDataWhenAutoDownloadDisabled(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	missingDir := filepath.Join(t.TempDir(), "missing")
	if _, err := PrepareDataset(ctx, DatasetOptions{
		Dir:             missingDir,
		URL:             "http://127.0.0.1:1/unused.tgz",
		AutoDownload:    false,
		SamplesPerClass: 1,
		OptionsCount:    4,
	}, nil); err == nil {
		t.Fatal("expected an error when the dataset is missing and auto-download is disabled")
	}

	root := createTestDataset(t, 4, 1)
	dataset, err := PrepareDataset(ctx, DatasetOptions{
		Dir:             root,
		URL:             "http://127.0.0.1:1/unused.tgz",
		AutoDownload:    false,
		SamplesPerClass: 1,
		OptionsCount:    4,
	}, nil)
	if err != nil {
		t.Fatalf("PrepareDataset with existing dataset: %v", err)
	}
	if len(dataset.Classes) != 4 {
		t.Fatalf("classes = %d, want 4", len(dataset.Classes))
	}
}
