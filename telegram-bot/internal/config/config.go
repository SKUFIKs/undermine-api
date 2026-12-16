// Package config loads and validates the bot configuration from the environment.
package config

import (
	"errors"
	"fmt"
	"net/url"
	"os"
	"strings"
	"time"

	"github.com/caarlos0/env/v11"
	"github.com/joho/godotenv"
)

// Config is the complete runtime configuration of undermine-tg-bot.
type Config struct {
	BotToken               string        `env:"BOT_TOKEN,required"`
	APIBaseURL             string        `env:"API_BASE_URL,required"`
	APIInternalToken       string        `env:"API_INTERNAL_TOKEN,required"`
	APITimeout             time.Duration `env:"API_TIMEOUT" envDefault:"10s"`
	MetricsEnabled         bool          `env:"METRICS_ENABLED" envDefault:"true"`
	MetricsAddr            string        `env:"METRICS_ADDR" envDefault:"127.0.0.1:9091"`
	LogLevel               string        `env:"LOG_LEVEL" envDefault:"info"`
	LogFormat              string        `env:"LOG_FORMAT" envDefault:"text"`
	RateLimitPerMinute     int           `env:"RATE_LIMIT_PER_MINUTE" envDefault:"20"`
	SupportGroupID         int64         `env:"SUPPORT_GROUP_ID" envDefault:"0"`
	SupportThreadID        int64         `env:"SUPPORT_THREAD_ID" envDefault:"0"`
	SupportFSMTTL          time.Duration `env:"SUPPORT_FSM_TTL" envDefault:"10m"`
	ServersRefreshCooldown time.Duration `env:"SERVERS_REFRESH_COOLDOWN" envDefault:"5s"`
	NotificationsEnabled   bool          `env:"NOTIFICATIONS_ENABLED" envDefault:"true"`
	NotificationsPoll      time.Duration `env:"NOTIFICATIONS_POLL_INTERVAL" envDefault:"3s"`
	NotificationsBatchSize int           `env:"NOTIFICATIONS_BATCH_SIZE" envDefault:"20"`
	NotificationsGlobalRPS int           `env:"NOTIFICATIONS_GLOBAL_RPS" envDefault:"20"`
	APIUploadTimeout       time.Duration `env:"API_UPLOAD_TIMEOUT" envDefault:"60s"`
	AdminFSMTTL            time.Duration `env:"FSM_TTL" envDefault:"10m"`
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
	if err := env.ParseWithOptions(&cfg, options); err != nil {
		return Config{}, fmt.Errorf("parse environment: %w", err)
	}

	if err := cfg.Validate(); err != nil {
		return Config{}, err
	}

	return cfg, nil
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
