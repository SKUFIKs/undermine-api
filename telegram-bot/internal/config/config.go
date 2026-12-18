// Package config loads and validates the bot configuration from the environment.
package config

import (
	"errors"
	"fmt"
	"net/url"
	"os"
	"reflect"
	"strconv"
	"strings"
	"time"

	"github.com/caarlos0/env/v11"
	"github.com/joho/godotenv"
)

// Config is the complete runtime configuration of undermine-tg-bot.
type Config struct {
	BotToken                string        `env:"BOT_TOKEN,required"`
	APIBaseURL              string        `env:"API_BASE_URL,required"`
	APIInternalToken        string        `env:"API_INTERNAL_TOKEN,required"`
	APITimeout              time.Duration `env:"API_TIMEOUT" envDefault:"10s"`
	MetricsEnabled          bool          `env:"METRICS_ENABLED" envDefault:"true"`
	MetricsAddr             string        `env:"METRICS_ADDR" envDefault:"127.0.0.1:9091"`
	LogLevel                string        `env:"LOG_LEVEL" envDefault:"info"`
	LogFormat               string        `env:"LOG_FORMAT" envDefault:"text"`
	RateLimitPerMinute      int           `env:"RATE_LIMIT_PER_MINUTE" envDefault:"20"`
	SupportGroupID          int64         `env:"SUPPORT_GROUP_ID" envDefault:"0"`
	SupportThreadID         int64         `env:"SUPPORT_THREAD_ID" envDefault:"0"`
	SupportFSMTTL           time.Duration `env:"SUPPORT_FSM_TTL" envDefault:"10m"`
	ServersRefreshCooldown  time.Duration `env:"SERVERS_REFRESH_COOLDOWN" envDefault:"5s"`
	NotificationsEnabled    bool          `env:"NOTIFICATIONS_ENABLED" envDefault:"true"`
	NotificationsPoll       time.Duration `env:"NOTIFICATIONS_POLL_INTERVAL" envDefault:"3s"`
	NotificationsBatchSize  int           `env:"NOTIFICATIONS_BATCH_SIZE" envDefault:"20"`
	NotificationsGlobalRPS  int           `env:"NOTIFICATIONS_GLOBAL_RPS" envDefault:"20"`
	APIUploadTimeout        time.Duration `env:"API_UPLOAD_TIMEOUT" envDefault:"60s"`
	AdminFSMTTL             time.Duration `env:"FSM_TTL" envDefault:"10m"`
	ApplicationFSMTTL       time.Duration `env:"APPLICATION_FSM_TTL" envDefault:"20m"`
	CaptchaEnabled          bool          `env:"CAPTCHA_ENABLED" envDefault:"false"`
	CaptchaProtectedChatIDs []int64       `env:"CAPTCHA_PROTECTED_CHAT_IDS" envDefault:""`
	CaptchaDatasetDir       string        `env:"CAPTCHA_DATASET_DIR" envDefault:"./data/captcha"`
	CaptchaDatasetURL       string        `env:"CAPTCHA_DATASET_URL" envDefault:"https://s3.amazonaws.com/fast-ai-imageclas/imagenette2-320.tgz"`
	CaptchaAutoDownload     bool          `env:"CAPTCHA_AUTO_DOWNLOAD" envDefault:"true"`
	CaptchaSamplesPerClass  int           `env:"CAPTCHA_SAMPLES_PER_CLASS" envDefault:"25"`
	CaptchaTimeoutSec       int           `env:"CAPTCHA_TIMEOUT_SEC" envDefault:"180"`
	CaptchaMaxAttempts      int           `env:"CAPTCHA_MAX_ATTEMPTS" envDefault:"2"`
	CaptchaOptionsCount     int           `env:"CAPTCHA_OPTIONS_COUNT" envDefault:"6"`
}

// Load reads an optional .env file and then parses the process environment.
// A missing .env is not an error: production deployments pass variables directly.
func Load() (Config, error) {
	if err := godotenv.Load(); err != nil && !errors.Is(err, os.ErrNotExist) {
		return Config{}, fmt.Errorf("load .env: %w", err)
	}

	return Parse()
}

// Parse parses and validates the current process environment.
func Parse() (Config, error) {
	return parseWithOptions(env.Options{})
}

// parseFromMap is used by tests to parse an isolated environment.
func parseFromMap(environment map[string]string) (Config, error) {
	return parseWithOptions(env.Options{Environment: environment})
}

func parseWithOptions(options env.Options) (Config, error) {
	var cfg Config
	if options.FuncMap == nil {
		options.FuncMap = make(map[reflect.Type]env.ParserFunc)
	}
	options.FuncMap[reflect.TypeOf([]int64{})] = parseInt64List
	if err := env.ParseWithOptions(&cfg, options); err != nil {
		return Config{}, fmt.Errorf("parse environment: %w", err)
	}

	if err := cfg.Validate(); err != nil {
		return Config{}, err
	}

	return cfg, nil
}

func parseInt64List(value string) (interface{}, error) {
	if strings.TrimSpace(value) == "" {
		return []int64{}, nil
	}

	parts := strings.Split(value, ",")
	result := make([]int64, 0, len(parts))
	for _, part := range parts {
		part = strings.TrimSpace(part)
		if part == "" {
			continue
		}
		parsed, err := strconv.ParseInt(part, 10, 64)
		if err != nil {
			return nil, err
		}
		result = append(result, parsed)
	}
	return result, nil
}

// Validate checks required values and normalizes a few fields in place.
func (c *Config) Validate() error {
	c.BotToken = strings.TrimSpace(c.BotToken)
	if c.BotToken == "" {
		return errors.New("BOT_TOKEN is required")
	}

	if len(c.APIInternalToken) < 32 {
		return errors.New("API_INTERNAL_TOKEN must be at least 32 characters")
	}

	parsed, err := url.Parse(strings.TrimSpace(c.APIBaseURL))
	if err != nil || parsed.Host == "" ||
		(parsed.Scheme != "http" && parsed.Scheme != "https") {
		return errors.New("API_BASE_URL must be an absolute http(s) URL")
	}
	if parsed.User != nil {
		return errors.New("API_BASE_URL must not contain credentials")
	}
	if parsed.RawQuery != "" || parsed.Fragment != "" {
		return errors.New("API_BASE_URL must not contain a query string or fragment")
	}
	if parsed.Path != "" && parsed.Path != "/" {
		return errors.New("API_BASE_URL must not contain a path")
	}
	c.APIBaseURL = strings.TrimRight(parsed.String(), "/")

	if c.APITimeout <= 0 {
		return errors.New("API_TIMEOUT must be greater than zero")
	}

	if c.RateLimitPerMinute <= 0 {
		return errors.New("RATE_LIMIT_PER_MINUTE must be greater than zero")
	}

	if c.SupportThreadID < 0 {
		return errors.New("SUPPORT_THREAD_ID cannot be negative")
	}

	if c.SupportFSMTTL <= 0 {
		return errors.New("SUPPORT_FSM_TTL must be greater than zero")
	}

	if c.ServersRefreshCooldown < 0 {
		return errors.New("SERVERS_REFRESH_COOLDOWN cannot be negative")
	}

	if c.NotificationsPoll <= 0 {
		return errors.New("NOTIFICATIONS_POLL_INTERVAL must be greater than zero")
	}

	if c.NotificationsBatchSize < 1 || c.NotificationsBatchSize > 50 {
		return errors.New("NOTIFICATIONS_BATCH_SIZE must be between 1 and 50")
	}

	if c.NotificationsGlobalRPS <= 0 {
		return errors.New("NOTIFICATIONS_GLOBAL_RPS must be greater than zero")
	}

	if c.APIUploadTimeout <= 0 {
		return errors.New("API_UPLOAD_TIMEOUT must be greater than zero")
	}

	if c.AdminFSMTTL <= 0 {
		return errors.New("FSM_TTL must be greater than zero")
	}

	if c.ApplicationFSMTTL <= 0 {
		return errors.New("APPLICATION_FSM_TTL must be greater than zero")
	}

	c.CaptchaDatasetDir = strings.TrimSpace(c.CaptchaDatasetDir)
	if c.CaptchaDatasetDir == "" {
		return errors.New("CAPTCHA_DATASET_DIR is required")
	}

	c.CaptchaDatasetURL = strings.TrimSpace(c.CaptchaDatasetURL)
	captchaURL, err := url.Parse(c.CaptchaDatasetURL)
	if err != nil || captchaURL.Host == "" ||
		(captchaURL.Scheme != "http" && captchaURL.Scheme != "https") ||
		captchaURL.User != nil {
		return errors.New("CAPTCHA_DATASET_URL must be an absolute http(s) URL without credentials")
	}

	if c.CaptchaSamplesPerClass < 1 {
		return errors.New("CAPTCHA_SAMPLES_PER_CLASS must be at least 1")
	}
	if c.CaptchaTimeoutSec < 1 {
		return errors.New("CAPTCHA_TIMEOUT_SEC must be greater than zero")
	}
	if c.CaptchaMaxAttempts < 1 {
		return errors.New("CAPTCHA_MAX_ATTEMPTS must be at least 1")
	}
	if c.CaptchaOptionsCount < 2 || c.CaptchaOptionsCount > 10 {
		return errors.New("CAPTCHA_OPTIONS_COUNT must be between 2 and 10")
	}
	if c.CaptchaEnabled {
		if len(c.CaptchaProtectedChatIDs) == 0 {
			return errors.New("CAPTCHA_PROTECTED_CHAT_IDS is required when CAPTCHA_ENABLED=true")
		}
		for _, id := range c.CaptchaProtectedChatIDs {
			if id == 0 {
				return errors.New("CAPTCHA_PROTECTED_CHAT_IDS must not contain 0")
			}
		}
	}

	c.LogLevel = strings.ToLower(strings.TrimSpace(c.LogLevel))
	switch c.LogLevel {
	case "debug", "info", "warn", "error":
	default:
		return fmt.Errorf("LOG_LEVEL must be one of debug, info, warn, error; got %q", c.LogLevel)
	}

	c.LogFormat = strings.ToLower(strings.TrimSpace(c.LogFormat))
	switch c.LogFormat {
	case "text", "json":
	default:
		return fmt.Errorf("LOG_FORMAT must be text or json; got %q", c.LogFormat)
	}

	c.MetricsAddr = strings.TrimSpace(c.MetricsAddr)
	if c.MetricsEnabled && c.MetricsAddr == "" {
		return errors.New("METRICS_ADDR is required when METRICS_ENABLED is true")
	}

	return nil
}
