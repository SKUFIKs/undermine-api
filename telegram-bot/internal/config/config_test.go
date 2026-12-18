package config

import (
	"os"
	"strings"
	"testing"
	"time"
)

func validEnvironment() map[string]string {
	return map[string]string{
		"BOT_TOKEN":          "123456:test-token",
		"API_BASE_URL":       "http://127.0.0.1:5000/",
		"API_INTERNAL_TOKEN": strings.Repeat("a", 32),
	}
}

func TestLoadIgnoresMissingDotEnv(t *testing.T) {
	tempDir := t.TempDir()

	originalDir, err := os.Getwd()
	if err != nil {
		t.Fatalf("get working directory: %v", err)
	}
	t.Cleanup(func() {
		_ = os.Chdir(originalDir)
	})

	if err := os.Chdir(tempDir); err != nil {
		t.Fatalf("change working directory: %v", err)
	}

	t.Setenv("BOT_TOKEN", "123456:test-token")
	t.Setenv("API_BASE_URL", "http://127.0.0.1:5000")
	t.Setenv("API_INTERNAL_TOKEN", strings.Repeat("a", 32))

	if _, err := Load(); err != nil {
		t.Fatalf("Load without .env must succeed: %v", err)
	}
}

func TestParseDefaultsAndNormalization(t *testing.T) {
	t.Parallel()

	cfg, err := parseFromMap(validEnvironment())
	if err != nil {
		t.Fatalf("parse config: %v", err)
	}

	if cfg.APIBaseURL != "http://127.0.0.1:5000" {
		t.Fatalf("APIBaseURL = %q, want trailing slash removed", cfg.APIBaseURL)
	}
	if cfg.APITimeout != 10*time.Second {
		t.Fatalf("APITimeout = %v, want 10s", cfg.APITimeout)
	}
	if !cfg.MetricsEnabled {
		t.Fatal("MetricsEnabled = false, want true by default")
	}
	if cfg.MetricsAddr != "127.0.0.1:9091" {
		t.Fatalf("MetricsAddr = %q", cfg.MetricsAddr)
	}
	if cfg.LogLevel != "info" || cfg.LogFormat != "text" {
		t.Fatalf("log defaults = %q/%q", cfg.LogLevel, cfg.LogFormat)
	}
	if cfg.RateLimitPerMinute != 20 {
		t.Fatalf("RateLimitPerMinute = %d, want 20", cfg.RateLimitPerMinute)
	}
	if cfg.SupportGroupID != 0 {
		t.Fatalf("SupportGroupID = %d, want 0", cfg.SupportGroupID)
	}
	if cfg.SupportThreadID != 0 {
		t.Fatalf("SupportThreadID = %d, want 0", cfg.SupportThreadID)
	}
	if cfg.SupportFSMTTL != 10*time.Minute {
		t.Fatalf("SupportFSMTTL = %v, want 10m", cfg.SupportFSMTTL)
	}
	if cfg.ServersRefreshCooldown != 5*time.Second {
		t.Fatalf("ServersRefreshCooldown = %v, want 5s", cfg.ServersRefreshCooldown)
	}
	if !cfg.NotificationsEnabled {
		t.Fatal("NotificationsEnabled = false, want true by default")
	}
	if cfg.NotificationsPoll != 3*time.Second {
		t.Fatalf("NotificationsPoll = %v, want 3s", cfg.NotificationsPoll)
	}
	if cfg.NotificationsBatchSize != 20 {
		t.Fatalf("NotificationsBatchSize = %d, want 20", cfg.NotificationsBatchSize)
	}
	if cfg.NotificationsGlobalRPS != 20 {
		t.Fatalf("NotificationsGlobalRPS = %d, want 20", cfg.NotificationsGlobalRPS)
	}
	if cfg.APIUploadTimeout != 60*time.Second {
		t.Fatalf("APIUploadTimeout = %v, want 60s", cfg.APIUploadTimeout)
	}
	if cfg.AdminFSMTTL != 10*time.Minute {
		t.Fatalf("AdminFSMTTL = %v, want 10m", cfg.AdminFSMTTL)
	}
	if cfg.ApplicationFSMTTL != 20*time.Minute {
		t.Fatalf("ApplicationFSMTTL = %v, want 20m", cfg.ApplicationFSMTTL)
	}
	if cfg.CaptchaEnabled {
		t.Fatal("CaptchaEnabled = true, want false by default")
	}
	if len(cfg.CaptchaProtectedChatIDs) != 0 {
		t.Fatalf("CaptchaProtectedChatIDs = %v, want empty", cfg.CaptchaProtectedChatIDs)
	}
	if cfg.CaptchaDatasetDir != "./data/captcha" {
		t.Fatalf("CaptchaDatasetDir = %q", cfg.CaptchaDatasetDir)
	}
	if cfg.CaptchaDatasetURL !=
		"https://s3.amazonaws.com/fast-ai-imageclas/imagenette2-320.tgz" {
		t.Fatalf("CaptchaDatasetURL = %q", cfg.CaptchaDatasetURL)
	}
	if !cfg.CaptchaAutoDownload {
		t.Fatal("CaptchaAutoDownload = false, want true by default")
	}
	if cfg.CaptchaSamplesPerClass != 25 {
		t.Fatalf("CaptchaSamplesPerClass = %d, want 25", cfg.CaptchaSamplesPerClass)
	}
	if cfg.CaptchaTimeoutSec != 180 {
		t.Fatalf("CaptchaTimeoutSec = %d, want 180", cfg.CaptchaTimeoutSec)
	}
	if cfg.CaptchaMaxAttempts != 2 {
		t.Fatalf("CaptchaMaxAttempts = %d, want 2", cfg.CaptchaMaxAttempts)
	}
	if cfg.CaptchaOptionsCount != 6 {
		t.Fatalf("CaptchaOptionsCount = %d, want 6", cfg.CaptchaOptionsCount)
	}
}

func TestParseCustomValues(t *testing.T) {
	t.Parallel()

	environment := validEnvironment()
	environment["API_TIMEOUT"] = "3s"
	environment["METRICS_ENABLED"] = "false"
	environment["METRICS_ADDR"] = "0.0.0.0:9999"
	environment["LOG_LEVEL"] = "DEBUG"
	environment["LOG_FORMAT"] = "JSON"
	environment["RATE_LIMIT_PER_MINUTE"] = "5"
	environment["SUPPORT_GROUP_ID"] = "-1001234567890"
	environment["SUPPORT_THREAD_ID"] = "42"
	environment["SUPPORT_FSM_TTL"] = "15m"
	environment["SERVERS_REFRESH_COOLDOWN"] = "2s"
	environment["NOTIFICATIONS_ENABLED"] = "false"
	environment["NOTIFICATIONS_POLL_INTERVAL"] = "7s"
	environment["NOTIFICATIONS_BATCH_SIZE"] = "30"
	environment["NOTIFICATIONS_GLOBAL_RPS"] = "10"
	environment["API_UPLOAD_TIMEOUT"] = "45s"
	environment["FSM_TTL"] = "15m"
	environment["APPLICATION_FSM_TTL"] = "25m"
	environment["CAPTCHA_ENABLED"] = "true"
	environment["CAPTCHA_PROTECTED_CHAT_IDS"] = "-1001234567890, -1009876543210"
	environment["CAPTCHA_DATASET_DIR"] = "/var/lib/undermine/captcha"
	environment["CAPTCHA_DATASET_URL"] = "https://example.com/imagenette.tgz"
	environment["CAPTCHA_AUTO_DOWNLOAD"] = "false"
	environment["CAPTCHA_SAMPLES_PER_CLASS"] = "10"
	environment["CAPTCHA_TIMEOUT_SEC"] = "90"
	environment["CAPTCHA_MAX_ATTEMPTS"] = "3"
	environment["CAPTCHA_OPTIONS_COUNT"] = "4"

	cfg, err := parseFromMap(environment)
	if err != nil {
		t.Fatalf("parse config: %v", err)
	}

	if cfg.APITimeout != 3*time.Second {
		t.Fatalf("APITimeout = %v", cfg.APITimeout)
	}
	if cfg.MetricsEnabled {
		t.Fatal("MetricsEnabled = true, want false")
	}
	if cfg.LogLevel != "debug" || cfg.LogFormat != "json" {
		t.Fatalf("log values = %q/%q", cfg.LogLevel, cfg.LogFormat)
	}
	if cfg.RateLimitPerMinute != 5 {
		t.Fatalf("RateLimitPerMinute = %d", cfg.RateLimitPerMinute)
	}
	if cfg.SupportGroupID != -1001234567890 {
		t.Fatalf("SupportGroupID = %d", cfg.SupportGroupID)
	}
	if cfg.SupportThreadID != 42 || cfg.SupportFSMTTL != 15*time.Minute {
		t.Fatalf("SupportThreadID=%d SupportFSMTTL=%v", cfg.SupportThreadID, cfg.SupportFSMTTL)
	}
	if cfg.ServersRefreshCooldown != 2*time.Second {
		t.Fatalf("ServersRefreshCooldown=%v", cfg.ServersRefreshCooldown)
	}
	if cfg.NotificationsEnabled {
		t.Fatal("NotificationsEnabled = true, want false")
	}
	if cfg.NotificationsPoll != 7*time.Second {
		t.Fatalf("NotificationsPoll=%v, want 7s", cfg.NotificationsPoll)
	}
	if cfg.NotificationsBatchSize != 30 {
		t.Fatalf("NotificationsBatchSize=%d, want 30", cfg.NotificationsBatchSize)
	}
	if cfg.NotificationsGlobalRPS != 10 {
		t.Fatalf("NotificationsGlobalRPS=%d, want 10", cfg.NotificationsGlobalRPS)
	}
	if cfg.APIUploadTimeout != 45*time.Second {
		t.Fatalf("APIUploadTimeout=%v, want 45s", cfg.APIUploadTimeout)
	}
	if cfg.AdminFSMTTL != 15*time.Minute {
		t.Fatalf("AdminFSMTTL=%v, want 15m", cfg.AdminFSMTTL)
	}
	if cfg.ApplicationFSMTTL != 25*time.Minute {
		t.Fatalf("ApplicationFSMTTL=%v, want 25m", cfg.ApplicationFSMTTL)
	}
	if !cfg.CaptchaEnabled {
		t.Fatal("CaptchaEnabled = false, want true")
	}
	if len(cfg.CaptchaProtectedChatIDs) != 2 ||
		cfg.CaptchaProtectedChatIDs[0] != -1001234567890 ||
		cfg.CaptchaProtectedChatIDs[1] != -1009876543210 {
		t.Fatalf("CaptchaProtectedChatIDs = %v", cfg.CaptchaProtectedChatIDs)
	}
	if cfg.CaptchaDatasetDir != "/var/lib/undermine/captcha" {
		t.Fatalf("CaptchaDatasetDir = %q", cfg.CaptchaDatasetDir)
	}
	if cfg.CaptchaDatasetURL != "https://example.com/imagenette.tgz" {
		t.Fatalf("CaptchaDatasetURL = %q", cfg.CaptchaDatasetURL)
	}
	if cfg.CaptchaAutoDownload {
		t.Fatal("CaptchaAutoDownload = true, want false")
	}
	if cfg.CaptchaSamplesPerClass != 10 {
		t.Fatalf("CaptchaSamplesPerClass = %d, want 10", cfg.CaptchaSamplesPerClass)
	}
	if cfg.CaptchaTimeoutSec != 90 {
		t.Fatalf("CaptchaTimeoutSec = %d, want 90", cfg.CaptchaTimeoutSec)
	}
	if cfg.CaptchaMaxAttempts != 3 {
		t.Fatalf("CaptchaMaxAttempts = %d, want 3", cfg.CaptchaMaxAttempts)
	}
	if cfg.CaptchaOptionsCount != 4 {
		t.Fatalf("CaptchaOptionsCount = %d, want 4", cfg.CaptchaOptionsCount)
	}
}

func TestParseRequiresMandatoryVariables(t *testing.T) {
	t.Parallel()

	for _, key := range []string{"BOT_TOKEN", "API_BASE_URL", "API_INTERNAL_TOKEN"} {
		key := key
		t.Run(key, func(t *testing.T) {
			t.Parallel()

			environment := validEnvironment()
			delete(environment, key)

			if _, err := parseFromMap(environment); err == nil {
				t.Fatalf("expected an error when %s is missing", key)
			}
		})
	}
}

func TestParseRejectsShortInternalToken(t *testing.T) {
	t.Parallel()

	environment := validEnvironment()
	environment["API_INTERNAL_TOKEN"] = "too-short"

	if _, err := parseFromMap(environment); err == nil {
		t.Fatal("expected an error for a short API_INTERNAL_TOKEN")
	}
}

func TestParseRejectsInvalidBaseURL(t *testing.T) {
	t.Parallel()

	for _, value := range []string{
		"localhost:5000",
		"ftp://example.com",
		"http://",
		"https://example.com?token=secret",
		"https://example.com/api",
		"https://user:password@example.com",
	} {
		value := value
		t.Run(value, func(t *testing.T) {
			t.Parallel()

			environment := validEnvironment()
			environment["API_BASE_URL"] = value

			if _, err := parseFromMap(environment); err == nil {
				t.Fatalf("expected an error for API_BASE_URL=%q", value)
			}
		})
	}
}

func TestParseRejectsInvalidNumericValues(t *testing.T) {
	t.Parallel()

	tests := map[string]string{
		"API_TIMEOUT":                 "0s",
		"RATE_LIMIT_PER_MINUTE":       "0",
		"METRICS_ADDR":                " ",
		"LOG_LEVEL":                   "verbose",
		"LOG_FORMAT":                  "yaml",
		"SUPPORT_THREAD_ID":           "-1",
		"SUPPORT_FSM_TTL":             "0s",
		"SERVERS_REFRESH_COOLDOWN":    "-1s",
		"NOTIFICATIONS_POLL_INTERVAL": "0s",
		"NOTIFICATIONS_BATCH_SIZE":    "0",
		"NOTIFICATIONS_GLOBAL_RPS":    "0",
		"API_UPLOAD_TIMEOUT":          "0s",
		"FSM_TTL":                     "0s",
		"APPLICATION_FSM_TTL":         "0s",
		"CAPTCHA_DATASET_DIR":         " ",
		"CAPTCHA_DATASET_URL":         "ftp://example.com/imagenette.tgz",
		"CAPTCHA_SAMPLES_PER_CLASS":   "0",
		"CAPTCHA_TIMEOUT_SEC":         "0",
		"CAPTCHA_MAX_ATTEMPTS":        "0",
		"CAPTCHA_OPTIONS_COUNT":       "11",
		"CAPTCHA_PROTECTED_CHAT_IDS":  "not-a-chat-id",
	}

	for key, value := range tests {
		key, value := key, value
		t.Run(key, func(t *testing.T) {
			t.Parallel()

			environment := validEnvironment()
			environment[key] = value

			if _, err := parseFromMap(environment); err == nil {
				t.Fatalf("expected an error for %s=%q", key, value)
			}
		})
	}

	tooLargeBatch := validEnvironment()
	tooLargeBatch["NOTIFICATIONS_BATCH_SIZE"] = "51"
	if _, err := parseFromMap(tooLargeBatch); err == nil {
		t.Fatal("expected an error for NOTIFICATIONS_BATCH_SIZE=51")
	}
}

func TestParseRejectsMalformedDuration(t *testing.T) {
	t.Parallel()

	environment := validEnvironment()
	environment["API_TIMEOUT"] = "not-a-duration"

	if _, err := parseFromMap(environment); err == nil {
		t.Fatal("expected an error for malformed API_TIMEOUT")
	}
}

func TestParseValidatesCaptchaProtectedChatIDsAndDatasetURL(t *testing.T) {
	t.Parallel()

	withoutIDs := validEnvironment()
	withoutIDs["CAPTCHA_ENABLED"] = "true"
	if _, err := parseFromMap(withoutIDs); err == nil {
		t.Fatal("expected an error when captcha is enabled without protected chat ids")
	}

	zeroID := validEnvironment()
	zeroID["CAPTCHA_ENABLED"] = "true"
	zeroID["CAPTCHA_PROTECTED_CHAT_IDS"] = "-100123,0"
	if _, err := parseFromMap(zeroID); err == nil {
		t.Fatal("expected an error for a zero protected chat id")
	}

	credentialsURL := validEnvironment()
	credentialsURL["CAPTCHA_DATASET_URL"] = "https://user:password@example.com/captcha.tgz"
	if _, err := parseFromMap(credentialsURL); err == nil {
		t.Fatal("expected an error for dataset URL credentials")
	}
}
