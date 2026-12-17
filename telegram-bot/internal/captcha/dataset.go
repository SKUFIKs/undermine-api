// Package captcha implements join-request photo captcha for protected Telegram chats.
package captcha

import (
	"archive/tar"
	"compress/gzip"
	"context"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"net/http"
	"os"
	"path"
	"path/filepath"
	"sort"
	"strings"
	"time"
)

const (
	// DefaultDatasetURL is the official FastAI Imagenette2-320 archive.
	DefaultDatasetURL = "https://s3.amazonaws.com/fast-ai-imageclas/imagenette2-320.tgz"
	// DefaultDatasetDir is the local cache for the extracted val/ slice.
	DefaultDatasetDir = "./data/captcha"

	archiveValPrefix  = "imagenette2-320/val/"
	maxImageFileBytes = 8 * 1024 * 1024
)

// ClassLabel is one WordNet class from Imagenette2-320 and its display label.
type ClassLabel struct {
	ID    string
	Label string
}

// KnownClasses is the fixed Imagenette2 class mapping requested by the bot UI.
var KnownClasses = []ClassLabel{
	{ID: "n01440764", Label: "Рыба"},
	{ID: "n02102040", Label: "Собака"},
	{ID: "n02979186", Label: "Магнитофон"},
	{ID: "n03000684", Label: "Бензопила"},
	{ID: "n03028079", Label: "Церковь"},
	{ID: "n03394916", Label: "Валторна"},
	{ID: "n03417042", Label: "Мусоровоз"},
	{ID: "n03425413", Label: "Бензоколонка"},
	{ID: "n03445777", Label: "Мяч для гольфа"},
	{ID: "n03888257", Label: "Парашют"},
}

var knownClassLabels = func() map[string]string {
	result := make(map[string]string, len(KnownClasses))
	for _, class := range KnownClasses {
		result[class.ID] = class.Label
	}
	return result
}()

// DatasetOptions controls automatic dataset preparation.
type DatasetOptions struct {
	Dir             string
	URL             string
	AutoDownload    bool
	SamplesPerClass int
	OptionsCount    int
}

// DatasetClass is one class directory with sorted relative JPEG paths.
type DatasetClass struct {
	ID    string
	Label string
	Files []string
}

// Dataset is a validated local captcha image set.
type Dataset struct {
	Root    string
	Classes []DatasetClass
}

// PrepareDataset validates the local dataset and, when allowed, downloads the val/ slice.
func PrepareDataset(
	ctx context.Context,
	opts DatasetOptions,
	logger *slog.Logger,
) (*Dataset, error) {
	if logger == nil {
		logger = slog.Default()
	}
	if opts.Dir == "" {
		opts.Dir = DefaultDatasetDir
	}
	if opts.URL == "" {
		opts.URL = DefaultDatasetURL
	}

	dataset, err := LoadDataset(opts.Dir, opts.OptionsCount)
	if err == nil {
		logger.Info("captcha dataset is ready",
			"dir", dataset.Root,
			"classes", len(dataset.Classes),
			"options_count", opts.OptionsCount,
		)
		return dataset, nil
	}

	if !opts.AutoDownload {
		return nil, fmt.Errorf("captcha dataset is not ready in %q: %w", opts.Dir, err)
	}

	logger.Info("captcha dataset is missing or incomplete; downloading slice",
		"dir", opts.Dir,
		"url", opts.URL,
		"samples_per_class", opts.SamplesPerClass,
		"reason", err,
	)

	client := &http.Client{Timeout: 20 * time.Minute}
	dataset, err = DownloadDataset(
		ctx, client, opts.URL, opts.Dir,
		opts.SamplesPerClass, opts.OptionsCount, logger)
	if err != nil {
		return nil, err
	}

	logger.Info("captcha dataset ready after download",
		"dir", dataset.Root,
		"classes", len(dataset.Classes),
	)
	return dataset, nil
}

// LoadDataset scans recognized WordNet directories and requires at least
// optionsCount non-empty classes with JPEG files.
func LoadDataset(root string, optionsCount int) (*Dataset, error) {
	if strings.TrimSpace(root) == "" {
		return nil, errors.New("captcha dataset directory is empty")
	}
	absoluteRoot, err := filepath.Abs(root)
	if err != nil {
		return nil, fmt.Errorf("resolve captcha dataset path: %w", err)
	}
	if optionsCount < 2 || optionsCount > len(KnownClasses) {
		return nil, fmt.Errorf("captcha options count must be between 2 and %d", len(KnownClasses))
	}

	classes := make([]DatasetClass, 0, len(KnownClasses))
	for _, known := range KnownClasses {
		classDir := filepath.Join(absoluteRoot, known.ID)
		entries, err := os.ReadDir(classDir)
		if err != nil {
			if errors.Is(err, os.ErrNotExist) {
				continue
			}
			return nil, fmt.Errorf("read captcha class %s: %w", known.ID, err)
		}

		files := make([]string, 0, len(entries))
		for _, entry := range entries {
			if !entry.Type().IsRegular() || !isJPEGFile(entry.Name()) {
				continue
			}
			files = append(files, known.ID+"/"+entry.Name())
		}
		if len(files) == 0 {
			continue
		}
		sort.Strings(files)
		classes = append(classes, DatasetClass{
			ID:    known.ID,
			Label: known.Label,
			Files: files,
		})
	}

	if len(classes) < optionsCount {
		return nil, fmt.Errorf(
			"captcha dataset %q contains %d usable classes, but CAPTCHA_OPTIONS_COUNT requires at least %d",
			absoluteRoot, len(classes), optionsCount,
		)
	}
	return &Dataset{Root: absoluteRoot, Classes: classes}, nil
}

// DownloadDataset streams the .tgz without writing the complete archive to disk and
// atomically replaces the target directory with the extracted val/ slice.
func DownloadDataset(
	ctx context.Context,
	client *http.Client,
	datasetURL string,
	destDir string,
	samplesPerClass int,
	optionsCount int,
	logger *slog.Logger,
) (*Dataset, error) {
	if client == nil {
		client = &http.Client{Timeout: 20 * time.Minute}
	}
	if logger == nil {
		logger = slog.Default()
	}
	if samplesPerClass < 1 {
		return nil, errors.New("samples per class must be at least 1")
	}

	request, err := http.NewRequestWithContext(ctx, http.MethodGet, datasetURL, nil)
	if err != nil {
		return nil, fmt.Errorf("build captcha dataset request: %w", err)
	}
	response, err := client.Do(request)
	if err != nil {
		return nil, fmt.Errorf("download captcha dataset: %w", err)
	}
	defer response.Body.Close()
	if response.StatusCode < http.StatusOK || response.StatusCode >= http.StatusMultipleChoices {
		return nil, fmt.Errorf("download captcha dataset: unexpected HTTP status %d", response.StatusCode)
	}

	absoluteDest, err := filepath.Abs(destDir)
	if err != nil {
		return nil, fmt.Errorf("resolve captcha dataset destination: %w", err)
	}
	parent := filepath.Dir(absoluteDest)
	if parent == absoluteDest {
		return nil, errors.New("captcha dataset directory cannot be a filesystem root")
	}
	if err := os.MkdirAll(parent, 0o755); err != nil {
		return nil, fmt.Errorf("create captcha data parent directory: %w", err)
	}
	stagingDir, err := os.MkdirTemp(parent, ".captcha-download-*")
	if err != nil {
		return nil, fmt.Errorf("create captcha staging directory: %w", err)
	}
	committed := false
	defer func() {
		if !committed {
			_ = os.RemoveAll(stagingDir)
		}
	}()

	extracted, err := ExtractDatasetSlice(
		response.Body, stagingDir, samplesPerClass, optionsCount, logger)
	if err != nil {
		return nil, err
	}
	if extracted < optionsCount {
		return nil, fmt.Errorf(
			"captcha archive contains %d usable classes, need at least %d",
			extracted, optionsCount,
		)
	}
	if _, err := LoadDataset(stagingDir, optionsCount); err != nil {
		return nil, fmt.Errorf("validate extracted captcha dataset: %w", err)
	}

	if err := os.RemoveAll(absoluteDest); err != nil {
		return nil, fmt.Errorf("replace old captcha dataset: %w", err)
	}
	if err := os.Rename(stagingDir, absoluteDest); err != nil {
		return nil, fmt.Errorf("activate captcha dataset: %w", err)
	}
	committed = true
	return LoadDataset(absoluteDest, optionsCount)
}

// ExtractDatasetSlice consumes a gzipped tar stream and writes at most
// samplesPerClass JPEG files per known class under destDir/<wordnet_id>/.
// Other directories, non-JPEG files, symlinks and unsafe archive paths are ignored.
func ExtractDatasetSlice(
	reader io.Reader,
	destDir string,
	samplesPerClass int,
	optionsCount int,
	logger *slog.Logger,
) (int, error) {
	if reader == nil {
		return 0, errors.New("captcha archive reader is nil")
	}
	if samplesPerClass < 1 {
		return 0, errors.New("samples per class must be at least 1")
	}
	if logger == nil {
		logger = slog.Default()
	}
	if err := os.MkdirAll(destDir, 0o755); err != nil {
		return 0, fmt.Errorf("create captcha extraction directory: %w", err)
	}

	gzipReader, err := gzip.NewReader(reader)
	if err != nil {
		return 0, fmt.Errorf("open captcha gzip stream: %w", err)
	}
	defer gzipReader.Close()
	tarReader := tar.NewReader(gzipReader)

	counts := make(map[string]int, len(KnownClasses))
	classesReached := 0
	targetClasses := len(KnownClasses)

	for {
		header, nextErr := tarReader.Next()
		if errors.Is(nextErr, io.EOF) {
			break
		}
		if nextErr != nil {
			return 0, fmt.Errorf("read captcha tar archive: %w", nextErr)
		}
		if header.Typeflag != tar.TypeReg && header.Typeflag != tar.TypeRegA {
			continue
		}

		name := path.Clean(strings.TrimPrefix(strings.ReplaceAll(header.Name, "\\", "/"), "./"))
		if !strings.HasPrefix(name, archiveValPrefix) {
			continue
		}
		rest := strings.TrimPrefix(name, archiveValPrefix)
		parts := strings.Split(rest, "/")
		if len(parts) != 2 {
			continue
		}

		classID := parts[0]
		label, known := knownClassLabels[classID]
		if !known || counts[classID] >= samplesPerClass {
			continue
		}
		if label == "" {
			continue
		}

		fileName := path.Base(parts[1])
		if fileName == "" || fileName == "." || fileName == ".." ||
			strings.ContainsAny(fileName, `/\`) || !isJPEGFile(fileName) {
			continue
		}
		if header.Size <= 0 || header.Size > maxImageFileBytes {
			logger.Warn("skipping captcha archive image with invalid size",
				"class", classID,
				"file", fileName,
				"size", header.Size,
			)
			continue
		}

		classDir := filepath.Join(destDir, classID)
		if err := os.MkdirAll(classDir, 0o755); err != nil {
			return 0, fmt.Errorf("create captcha class directory: %w", err)
		}
		destPath := filepath.Join(classDir, fileName)
		if _, statErr := os.Stat(destPath); statErr == nil {
			continue
		} else if !errors.Is(statErr, os.ErrNotExist) {
			return 0, fmt.Errorf("stat captcha image: %w", statErr)
		}

		file, err := os.OpenFile(destPath, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0o644)
		if err != nil {
			if errors.Is(err, os.ErrExist) {
				continue
			}
			return 0, fmt.Errorf("create captcha image: %w", err)
		}

		written, copyErr := io.Copy(file, io.LimitReader(tarReader, header.Size+1))
		closeErr := file.Close()
		if copyErr != nil {
			_ = os.Remove(destPath)
			return 0, fmt.Errorf("extract captcha image: %w", copyErr)
		}
		if closeErr != nil {
			_ = os.Remove(destPath)
			return 0, fmt.Errorf("close captcha image: %w", closeErr)
		}
		if written != header.Size || written > maxImageFileBytes {
			_ = os.Remove(destPath)
			return 0, fmt.Errorf("captcha image size mismatch for %s", name)
		}

		counts[classID]++
		if counts[classID] == samplesPerClass {
			classesReached++
		}
		if classesReached == targetClasses {
			break
		}
	}

	usable := 0
	for _, known := range KnownClasses {
		if counts[known.ID] > 0 {
			usable++
		}
	}
	if usable < optionsCount {
		return usable, fmt.Errorf(
			"captcha archive contains %d usable classes, need at least %d",
			usable, optionsCount,
		)
	}
	return usable, nil
}

func isJPEGFile(name string) bool {
	extension := strings.ToLower(filepath.Ext(name))
	return extension == ".jpeg" || extension == ".jpg"
}
