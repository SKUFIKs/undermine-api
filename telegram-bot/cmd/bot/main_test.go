package main

import (
	"context"
	"os"
	"path/filepath"
	"testing"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/captcha"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/config"
)

func TestInitializeCaptchaDisabledAndEnabled(t *testing.T) {
	t.Parallel()

	disabled, err := initializeCaptcha(context.Background(), config.Config{}, nil)
	if err != nil || disabled != nil {
		t.Fatalf("disabled initializeCaptcha = (%v, %v), want (nil, nil)", disabled, err)
	}

	baseDir := t.TempDir()
	datasetDir := filepath.Join(baseDir, "captcha")
	for _, class := range captcha.KnownClasses[:2] {
		classDir := filepath.Join(datasetDir, class.ID)
		if err := os.MkdirAll(classDir, 0o755); err != nil {
			t.Fatalf("create class dir: %v", err)
		}
		if err := os.WriteFile(
			filepath.Join(classDir, "image.JPEG"),
			[]byte{0xff, 0xd8, 0xff, 0xd9},
			0o644,
		); err != nil {
			t.Fatalf("write image: %v", err)
		}
	}

	cfg := config.Config{
		CaptchaEnabled:          true,
		CaptchaProtectedChatIDs: []int64{-1001234567890},
		CaptchaDatasetDir:       datasetDir,
		CaptchaDatasetURL:       "https://example.com/unused.tgz",
		CaptchaAutoDownload:     false,
		CaptchaSamplesPerClass:  1,
		CaptchaTimeoutSec:       180,
		CaptchaMaxAttempts:      2,
		CaptchaOptionsCount:     2,
	}
	service, err := initializeCaptcha(context.Background(), cfg, nil)
	if err != nil {
		t.Fatalf("initializeCaptcha enabled: %v", err)
	}
	if service == nil {
		t.Fatal("enabled initializeCaptcha returned nil service")
	}
	if err := service.Close(); err != nil {
		t.Fatalf("close captcha service: %v", err)
	}
	if _, err := os.Stat(filepath.Join(baseDir, "captcha_sessions.sqlite")); err != nil {
		t.Fatalf("captcha sqlite database was not created next to dataset dir: %v", err)
	}
}
