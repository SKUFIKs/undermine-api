package captcha

import (
	"crypto/rand"
	"errors"
	"fmt"
	"io"
	"math/big"
	"os"
	"path/filepath"
	"strings"
	"sync"
)

// Option is one answer button label. ClassID is intentionally not sent to Telegram.
type Option struct {
	Label string
}

// Challenge is a generated captcha task. CorrectIndex points into Options.
type Challenge struct {
	ClassID      string
	Label        string
	ImagePath    string
	Options      []Option
	CorrectIndex int
}

// Provider generates challenges and resolves local photos plus cached Telegram file IDs.
type Provider interface {
	NewChallenge(excludeClassID string) (Challenge, error)
	OpenPhoto(relativePath string) (io.ReadCloser, error)
	GetFileID(relativePath string) (string, bool)
	SetFileID(relativePath, fileID string)
	DeleteFileID(relativePath string)
}

// DatasetProvider is the production provider backed by an extracted Imagenette val/ slice.
type DatasetProvider struct {
	dataset      *Dataset
	optionsMu    sync.RWMutex
	optionsCount int

	randInt func(max int) (int, error)

	cacheMu sync.RWMutex
	fileIDs map[string]string
}

// NewDatasetProvider creates a provider from a validated Dataset.
func NewDatasetProvider(dataset *Dataset, optionsCount int) (*DatasetProvider, error) {
	if dataset == nil || len(dataset.Classes) == 0 {
		return nil, errors.New("captcha dataset is empty")
	}
	if optionsCount < 2 || optionsCount > len(dataset.Classes) {
		return nil, fmt.Errorf(
			"captcha options count %d must be between 2 and available classes %d",
			optionsCount, len(dataset.Classes),
		)
	}
	return &DatasetProvider{
		dataset:      dataset,
		optionsCount: optionsCount,
		randInt:      cryptoRandInt,
		fileIDs:      make(map[string]string),
	}, nil
}

// SetOptionsCount updates how many answer options future challenges contain.
func (p *DatasetProvider) SetOptionsCount(optionsCount int) error {
	if p == nil || p.dataset == nil || len(p.dataset.Classes) == 0 {
		return errors.New("captcha dataset is empty")
	}
	if optionsCount < 2 || optionsCount > len(p.dataset.Classes) {
		return fmt.Errorf(
			"captcha options count %d must be between 2 and available classes %d",
			optionsCount, len(p.dataset.Classes),
		)
	}
	p.optionsMu.Lock()
	p.optionsCount = optionsCount
	p.optionsMu.Unlock()
	return nil
}

// NewChallenge picks a random correct class/photo and optionsCount-1 unique distractor
// classes, shuffles all options and returns the correct option index.
func (p *DatasetProvider) NewChallenge(excludeClassID string) (Challenge, error) {
	if p == nil || p.dataset == nil {
		return Challenge{}, errors.New("captcha dataset is not initialized")
	}
	p.optionsMu.RLock()
	optionsCount := p.optionsCount
	p.optionsMu.RUnlock()
	if len(p.dataset.Classes) < optionsCount {
		return Challenge{}, errors.New("captcha dataset is not initialized")
	}
	randInt := p.randInt
	if randInt == nil {
		randInt = cryptoRandInt
	}

	correctCandidates := make([]int, 0, len(p.dataset.Classes))
	for i := range p.dataset.Classes {
		if p.dataset.Classes[i].ID != excludeClassID {
			correctCandidates = append(correctCandidates, i)
		}
	}
	if len(correctCandidates) == 0 {
		for i := range p.dataset.Classes {
			correctCandidates = append(correctCandidates, i)
		}
	}

	correctPick, err := randInt(len(correctCandidates))
	if err != nil {
		return Challenge{}, fmt.Errorf("choose captcha class: %w", err)
	}
	correctClassIdx := correctCandidates[correctPick]
	correctClass := p.dataset.Classes[correctClassIdx]
	if len(correctClass.Files) == 0 {
		return Challenge{}, errors.New("captcha correct class has no images")
	}

	photoIdx, err := randInt(len(correctClass.Files))
	if err != nil {
		return Challenge{}, fmt.Errorf("choose captcha image: %w", err)
	}

	distractors := make([]int, 0, len(p.dataset.Classes)-1)
	for i := range p.dataset.Classes {
		if i != correctClassIdx {
			distractors = append(distractors, i)
		}
	}
	if len(distractors) < optionsCount-1 {
		return Challenge{}, errors.New("not enough captcha classes for distractors")
	}
	// Fisher-Yates shuffle, then take the first optionsCount-1 distractors.
	for i := len(distractors) - 1; i > 0; i-- {
		j, err := randInt(i + 1)
		if err != nil {
			return Challenge{}, fmt.Errorf("shuffle captcha classes: %w", err)
		}
		distractors[i], distractors[j] = distractors[j], distractors[i]
	}

	selected := make([]int, 0, optionsCount)
	selected = append(selected, distractors[:optionsCount-1]...)
	selected = append(selected, correctClassIdx)
	// Shuffle selected options so the correct answer is not always last.
	for i := len(selected) - 1; i > 0; i-- {
		j, err := randInt(i + 1)
		if err != nil {
			return Challenge{}, fmt.Errorf("shuffle captcha options: %w", err)
		}
		selected[i], selected[j] = selected[j], selected[i]
	}

	options := make([]Option, len(selected))
	correctIndex := -1
	for i, classIdx := range selected {
		class := p.dataset.Classes[classIdx]
		options[i] = Option{Label: class.Label}
		if classIdx == correctClassIdx {
			correctIndex = i
		}
	}
	if correctIndex < 0 {
		return Challenge{}, errors.New("captcha correct option was lost")
	}

	imagePath := filepath.ToSlash(correctClass.Files[photoIdx])
	return Challenge{
		ClassID:      correctClass.ID,
		Label:        correctClass.Label,
		ImagePath:    imagePath,
		Options:      options,
		CorrectIndex: correctIndex,
	}, nil
}

// OpenPhoto opens a dataset image while preventing path traversal.
func (p *DatasetProvider) OpenPhoto(relativePath string) (io.ReadCloser, error) {
	if p == nil || p.dataset == nil {
		return nil, errors.New("captcha dataset is not initialized")
	}
	fullPath, err := safeDatasetPath(p.dataset.Root, relativePath)
	if err != nil {
		return nil, err
	}
	info, err := os.Lstat(fullPath)
	if err != nil {
		return nil, fmt.Errorf("stat captcha image: %w", err)
	}
	if !info.Mode().IsRegular() {
		return nil, errors.New("captcha image is not a regular file")
	}
	file, err := os.Open(fullPath)
	if err != nil {
		return nil, fmt.Errorf("open captcha image: %w", err)
	}
	return file, nil
}

func (p *DatasetProvider) GetFileID(relativePath string) (string, bool) {
	if p == nil {
		return "", false
	}
	key := cacheKey(relativePath)
	p.cacheMu.RLock()
	defer p.cacheMu.RUnlock()
	fileID, ok := p.fileIDs[key]
	return fileID, ok && fileID != ""
}

func (p *DatasetProvider) SetFileID(relativePath, fileID string) {
	if p == nil || strings.TrimSpace(fileID) == "" {
		return
	}
	key := cacheKey(relativePath)
	p.cacheMu.Lock()
	p.fileIDs[key] = fileID
	p.cacheMu.Unlock()
}

func (p *DatasetProvider) DeleteFileID(relativePath string) {
	if p == nil {
		return
	}
	key := cacheKey(relativePath)
	p.cacheMu.Lock()
	delete(p.fileIDs, key)
	p.cacheMu.Unlock()
}

func cacheKey(relativePath string) string {
	return filepath.ToSlash(filepath.Clean(filepath.FromSlash(relativePath)))
}

func safeDatasetPath(root, relativePath string) (string, error) {
	if strings.TrimSpace(relativePath) == "" {
		return "", errors.New("captcha image path is empty")
	}
	cleaned := filepath.Clean(filepath.FromSlash(relativePath))
	if filepath.IsAbs(cleaned) || cleaned == ".." ||
		strings.HasPrefix(cleaned, ".."+string(filepath.Separator)) {
		return "", errors.New("captcha image path escapes dataset root")
	}

	absoluteRoot, err := filepath.Abs(root)
	if err != nil {
		return "", fmt.Errorf("resolve captcha dataset root: %w", err)
	}
	fullPath := filepath.Join(absoluteRoot, cleaned)
	rel, err := filepath.Rel(absoluteRoot, fullPath)
	if err != nil || rel == ".." || strings.HasPrefix(rel, ".."+string(filepath.Separator)) {
		return "", errors.New("captcha image path escapes dataset root")
	}
	return fullPath, nil
}

func cryptoRandInt(max int) (int, error) {
	if max <= 0 {
		return 0, errors.New("random upper bound must be positive")
	}
	value, err := rand.Int(rand.Reader, big.NewInt(int64(max)))
	if err != nil {
		return 0, err
	}
	return int(value.Int64()), nil
}
