package captcha

import (
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
)

func TestDatasetProviderNewChallengeUniqueOptionsAndExclusion(t *testing.T) {
	t.Parallel()

	root := createTestDataset(t, len(KnownClasses), 2)
	dataset, err := LoadDataset(root, 6)
	if err != nil {
		t.Fatalf("LoadDataset: %v", err)
	}
	provider, err := NewDatasetProvider(dataset, 6)
	if err != nil {
		t.Fatalf("NewDatasetProvider: %v", err)
	}

	labelToClassID := make(map[string]string, len(KnownClasses))
	for _, class := range KnownClasses {
		labelToClassID[class.Label] = class.ID
	}

	previousClassID := ""
	for iteration := 0; iteration < 100; iteration++ {
		challenge, err := provider.NewChallenge(previousClassID)
		if err != nil {
			t.Fatalf("NewChallenge iteration %d: %v", iteration, err)
		}
		if previousClassID != "" && challenge.ClassID == previousClassID {
			t.Fatalf("NewChallenge(%q) returned the same class %q", previousClassID, challenge.ClassID)
		}
		if len(challenge.Options) != 6 {
			t.Fatalf("options = %d, want 6", len(challenge.Options))
		}
		if challenge.CorrectIndex < 0 || challenge.CorrectIndex >= len(challenge.Options) {
			t.Fatalf("correct index = %d, options = %d", challenge.CorrectIndex, len(challenge.Options))
		}
		if challenge.Options[challenge.CorrectIndex].Label != challenge.Label {
			t.Fatalf("correct option %q != challenge label %q",
				challenge.Options[challenge.CorrectIndex].Label, challenge.Label)
		}
		if actualClassID := labelToClassID[challenge.Label]; actualClassID != challenge.ClassID {
			t.Fatalf("label %q maps to %q, challenge class = %q",
				challenge.Label, actualClassID, challenge.ClassID)
		}

		seenLabels := make(map[string]struct{}, len(challenge.Options))
		for _, option := range challenge.Options {
			if option.Label == "" {
				t.Fatal("empty option label")
			}
			if _, duplicate := seenLabels[option.Label]; duplicate {
				t.Fatalf("duplicate option label %q in %+v", option.Label, challenge.Options)
			}
			seenLabels[option.Label] = struct{}{}
		}

		if !strings.HasPrefix(filepath.ToSlash(challenge.ImagePath), challenge.ClassID+"/") {
			t.Fatalf("image path %q does not belong to class %q", challenge.ImagePath, challenge.ClassID)
		}
		photo, err := provider.OpenPhoto(challenge.ImagePath)
		if err != nil {
			t.Fatalf("OpenPhoto(%q): %v", challenge.ImagePath, err)
		}
		data, readErr := io.ReadAll(photo)
		closeErr := photo.Close()
		if readErr != nil || closeErr != nil || len(data) == 0 {
			t.Fatalf("read photo: data=%d readErr=%v closeErr=%v", len(data), readErr, closeErr)
		}
		previousClassID = challenge.ClassID
	}
}

func TestDatasetProviderSetOptionsCount_ValidatesAndApplies(t *testing.T) {
	t.Parallel()

	root := createTestDataset(t, 4, 1)
	dataset, err := LoadDataset(root, 2)
	if err != nil {
		t.Fatalf("LoadDataset: %v", err)
	}
	provider, err := NewDatasetProvider(dataset, 2)
	if err != nil {
		t.Fatalf("NewDatasetProvider: %v", err)
	}
	if err := provider.SetOptionsCount(4); err != nil {
		t.Fatalf("SetOptionsCount(4): %v", err)
	}
	challenge, err := provider.NewChallenge("")
	if err != nil {
		t.Fatalf("NewChallenge: %v", err)
	}
	if len(challenge.Options) != 4 {
		t.Fatalf("options = %d, want 4", len(challenge.Options))
	}
	if err := provider.SetOptionsCount(5); err == nil {
		t.Fatal("SetOptionsCount(5) succeeded with only 4 dataset classes")
	}
	if err := provider.SetOptionsCount(1); err == nil {
		t.Fatal("SetOptionsCount(1) succeeded")
	}
}

func TestDatasetProviderRejectsUnsafeImagePaths(t *testing.T) {
	t.Parallel()

	root := createTestDataset(t, 4, 1)
	outsideFile := filepath.Join(filepath.Dir(root), "secret.jpg")
	if err := os.WriteFile(outsideFile, []byte("secret"), 0o644); err != nil {
		t.Fatalf("write outside file: %v", err)
	}
	dataset, err := LoadDataset(root, 4)
	if err != nil {
		t.Fatalf("LoadDataset: %v", err)
	}
	provider, err := NewDatasetProvider(dataset, 4)
	if err != nil {
		t.Fatalf("NewDatasetProvider: %v", err)
	}

	for _, relativePath := range []string{
		"",
		"../secret.jpg",
		filepath.Join("..", "secret.jpg"),
		filepath.Join(root, KnownClasses[0].ID, "image.JPEG"),
		"missing/photo.JPEG",
	} {
		if photo, err := provider.OpenPhoto(relativePath); err == nil {
			_ = photo.Close()
			t.Fatalf("OpenPhoto(%q) unexpectedly succeeded", relativePath)
		}
	}

	photo, err := provider.OpenPhoto(filepath.ToSlash(dataset.Classes[0].Files[0]))
	if err != nil {
		t.Fatalf("OpenPhoto(valid): %v", err)
	}
	_ = photo.Close()
}

func TestDatasetProviderFileIDCacheIsConcurrencySafe(t *testing.T) {
	t.Parallel()

	root := createTestDataset(t, 4, 1)
	dataset, err := LoadDataset(root, 4)
	if err != nil {
		t.Fatalf("LoadDataset: %v", err)
	}
	provider, err := NewDatasetProvider(dataset, 4)
	if err != nil {
		t.Fatalf("NewDatasetProvider: %v", err)
	}

	provider.SetFileID("ignored.jpg", "   ")
	if _, ok := provider.GetFileID("ignored.jpg"); ok {
		t.Fatal("blank file_id must not be cached")
	}

	errCh := make(chan error, 16)
	var wg sync.WaitGroup
	for worker := 0; worker < 16; worker++ {
		worker := worker
		wg.Add(1)
		go func() {
			defer wg.Done()
			key := fmt.Sprintf(
				"%s/worker_%d/photo.jpg",
				KnownClasses[worker%len(KnownClasses)].ID,
				worker,
			)
			for iteration := 0; iteration < 100; iteration++ {
				fileID := fmt.Sprintf("file-%d-%d", worker, iteration)
				provider.SetFileID(key, fileID)
				got, ok := provider.GetFileID(key)
				if !ok || got != fileID {
					errCh <- fmt.Errorf("GetFileID(%q) = %q, %v; want %q, true", key, got, ok, fileID)
					return
				}
				provider.DeleteFileID(key)
				if got, ok := provider.GetFileID(key); ok || got != "" {
					errCh <- fmt.Errorf("deleted GetFileID(%q) = %q, %v; want empty, false", key, got, ok)
					return
				}
			}
		}()
	}
	wg.Wait()
	close(errCh)
	for err := range errCh {
		t.Fatal(err)
	}
}

func TestDatasetProviderPropagatesRandomFailure(t *testing.T) {
	t.Parallel()

	root := createTestDataset(t, 4, 1)
	dataset, err := LoadDataset(root, 4)
	if err != nil {
		t.Fatalf("LoadDataset: %v", err)
	}
	provider, err := NewDatasetProvider(dataset, 4)
	if err != nil {
		t.Fatalf("NewDatasetProvider: %v", err)
	}
	provider.randInt = func(int) (int, error) {
		return 0, errors.New("entropy failure")
	}

	if _, err := provider.NewChallenge(""); err == nil ||
		!strings.Contains(err.Error(), "entropy failure") {
		t.Fatalf("NewChallenge error = %v, want entropy failure", err)
	}
}
