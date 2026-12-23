package main

import (
	"context"
	"errors"
	"fmt"
	"log/slog"
	"os"
	"os/signal"
	"path/filepath"
	"strings"
	"syscall"
	"time"

	"golang.org/x/sync/errgroup"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/captcha"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/config"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/metrics"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/notifications"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/telegram"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/tz"
)

func main() {
	cfg, err := config.Load()
	if err != nil {
		fmt.Fprintf(os.Stderr, "configuration error: %v\n", err)
		os.Exit(1)
	}

	logger := newLogger(cfg)
	slog.SetDefault(logger)

	if err := run(cfg, logger); err != nil {
		logger.Error("bot stopped with an error", "error", err)
		os.Exit(1)
	}
}

func run(cfg config.Config, logger *slog.Logger) error {
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	collector := metrics.New()
	apiClient := api.NewClientWithUploadTimeout(
		cfg.APIBaseURL,
		cfg.APIInternalToken,
		cfg.APITimeout,
		cfg.APIUploadTimeout,
		collector,
	)
	timeZone := tz.NewProvider(time.UTC)
	syncTimeZone(ctx, apiClient, timeZone, logger)

	captchaService, err := initializeCaptcha(ctx, cfg, logger)
	if err != nil {
		return fmt.Errorf("initialize captcha: %w", err)
	}
	if captchaService != nil {
		defer func() {
			if closeErr := captchaService.Close(); closeErr != nil {
				logger.Warn("failed to close captcha storage", "error", closeErr)
			}
		}()
	}

	botService, err := telegram.New(
		cfg.BotToken,
		apiClient,
		logger,
		collector,
		cfg.RateLimitPerMinute,
		cfg.SupportGroupID,
		cfg.SupportThreadID,
		cfg.SupportFSMTTL,
		cfg.ServersRefreshCooldown,
		cfg.AdminFSMTTL,
		cfg.ApplicationFSMTTL,
		captchaService,
	)
	if err != nil {
		return err
	}
	botService.SetTimeZoneProvider(timeZone)
	syncCaptchaSettings(ctx, apiClient, captchaService, logger)

	commandsCtx, cancel := context.WithTimeout(ctx, 10*time.Second)
	botService.SetMyCommands(commandsCtx)
	cancel()

	logger.Info("starting undermine telegram bot",
		"api_base_url", cfg.APIBaseURL,
		"metrics_enabled", cfg.MetricsEnabled,
		"metrics_addr", cfg.MetricsAddr,
	)

	var notificationWorker *notifications.Worker
	if cfg.NotificationsEnabled {
		sender, err := notifications.NewTelegramSender(cfg.BotToken)
		if err != nil {
			return err
		}
		limiter := notifications.NewLimiter(cfg.NotificationsGlobalRPS)
		notificationWorker = notifications.NewWorker(
			apiClient,
			notifications.NewHTMLRenderer(timeZone, botService.BotUsername()),
			limiter,
			sender,
			collector,
			logger,
			cfg.NotificationsPoll,
			cfg.NotificationsBatchSize,
		)
		collector.SetNotificationsWorkerEnabled(true)
	} else {
		collector.SetNotificationsWorkerEnabled(false)
	}

	group, groupCtx := errgroup.WithContext(ctx)

	group.Go(func() error {
		botService.Start(groupCtx)
		return nil
	})

	group.Go(func() error {
		ticker := time.NewTicker(time.Minute)
		defer ticker.Stop()
		for {
			select {
			case <-groupCtx.Done():
				return nil
			case <-ticker.C:
				syncTimeZone(groupCtx, apiClient, timeZone, logger)
				botService.RefreshMyCommands(groupCtx)
			}
		}
	})

	if captchaService != nil {
		group.Go(func() error {
			captchaService.Run(groupCtx)
			return nil
		})
		group.Go(func() error {
			ticker := time.NewTicker(15 * time.Second)
			defer ticker.Stop()
			for {
				select {
				case <-groupCtx.Done():
					return nil
				case <-ticker.C:
					syncCaptchaSettings(groupCtx, apiClient, captchaService, logger)
				}
			}
		})
	}

	if notificationWorker != nil {
		group.Go(func() error {
			notificationWorker.Run(groupCtx)
			return nil
		})
	}

	if cfg.MetricsEnabled {
		server := metrics.NewServer(cfg.MetricsAddr, collector, logger)
		group.Go(func() error {
			if err := server.Run(groupCtx); err != nil {
				return fmt.Errorf("metrics server: %w", err)
			}
			return nil
		})
	}

	if err := group.Wait(); err != nil && !errors.Is(err, context.Canceled) {
		return err
	}

	logger.Info("telegram bot stopped")
	return nil
}

// syncTimeZone refreshes the display time zone from the internal UnderMineApi config endpoint.
// Failures keep the last known zone (UTC at startup) so the bot stays available.
func syncTimeZone(
	ctx context.Context,
	client *api.Client,
	provider *tz.Provider,
	logger *slog.Logger,
) {
	requestCtx, cancel := context.WithTimeout(ctx, 5*time.Second)
	defer cancel()

	config, err := client.GetConfig(requestCtx)
	if err != nil {
		logger.Warn("failed to load bot config time zone", "error", err)
		return
	}
	if config == nil || strings.TrimSpace(config.TimeZone) == "" {
		return
	}
	previous := provider.Location().String()
	if err := provider.SetName(config.TimeZone); err != nil {
		logger.Warn("invalid time zone in bot config", "time_zone", config.TimeZone, "error", err)
		return
	}
	if provider.Location().String() != previous {
		logger.Info("bot display time zone updated", "time_zone", config.TimeZone)
	} else {
		logger.Debug("bot display time zone unchanged", "time_zone", config.TimeZone)
	}
}

// syncCaptchaSettings applies admin-managed captcha settings to the running service.
// Failures keep the last known configuration so a temporary API outage does not disable captcha.
func syncCaptchaSettings(
	ctx context.Context,
	client *api.Client,
	service *captcha.Service,
	logger *slog.Logger,
) {
	if client == nil || service == nil {
		return
	}
	requestCtx, cancel := context.WithTimeout(ctx, 5*time.Second)
	defer cancel()

	settings, err := client.GetCaptchaSettings(requestCtx)
	if err != nil {
		logger.Warn("failed to load captcha settings", "error", err)
		return
	}
	if settings == nil {
		return
	}

	timeout := time.Duration(settings.TimeoutSec) * time.Second
	if err := service.UpdateConfig(
		settings.Enabled,
		settings.ProtectedChatIDs,
		timeout,
		settings.MaxAttempts,
		settings.OptionsCount,
	); err != nil {
		logger.Warn("failed to apply captcha settings", "error", err)
		return
	}
	logger.Debug("captcha settings synced",
		"enabled", settings.Enabled,
		"protected_chats", len(settings.ProtectedChatIDs),
	)
}

func initializeCaptcha(
	ctx context.Context,
	cfg config.Config,
	logger *slog.Logger,
) (*captcha.Service, error) {
	if !cfg.CaptchaEnabled {
		return nil, nil
	}

	datasetDir, err := filepath.Abs(cfg.CaptchaDatasetDir)
	if err != nil {
		return nil, fmt.Errorf("resolve captcha dataset directory: %w", err)
	}
	dataset, err := captcha.PrepareDataset(ctx, captcha.DatasetOptions{
		Dir:             datasetDir,
		URL:             cfg.CaptchaDatasetURL,
		AutoDownload:    cfg.CaptchaAutoDownload,
		SamplesPerClass: cfg.CaptchaSamplesPerClass,
		OptionsCount:    cfg.CaptchaOptionsCount,
	}, logger)
	if err != nil {
		return nil, err
	}

	provider, err := captcha.NewDatasetProvider(dataset, cfg.CaptchaOptionsCount)
	if err != nil {
		return nil, fmt.Errorf("create captcha provider: %w", err)
	}

	sessionDBPath := filepath.Join(
		filepath.Dir(datasetDir),
		"captcha_sessions.sqlite",
	)
	repository, err := captcha.NewSQLiteSessionRepository(sessionDBPath)
	if err != nil {
		return nil, fmt.Errorf("open captcha session storage: %w", err)
	}

	service, err := captcha.NewService(captcha.ServiceOptions{
		ProtectedChatIDs: cfg.CaptchaProtectedChatIDs,
		Timeout:          time.Duration(cfg.CaptchaTimeoutSec) * time.Second,
		MaxAttempts:      cfg.CaptchaMaxAttempts,
		OptionsCount:     cfg.CaptchaOptionsCount,
	}, provider, repository, logger)
	if err != nil {
		_ = repository.Close()
		return nil, fmt.Errorf("create captcha service: %w", err)
	}
	return service, nil
}

func newLogger(cfg config.Config) *slog.Logger {
	level := slog.LevelInfo
	switch cfg.LogLevel {
	case "debug":
		level = slog.LevelDebug
	case "warn":
		level = slog.LevelWarn
	case "error":
		level = slog.LevelError
	}

	options := &slog.HandlerOptions{Level: level}

	var handler slog.Handler
	if cfg.LogFormat == "json" {
		handler = slog.NewJSONHandler(os.Stdout, options)
	} else {
		handler = slog.NewTextHandler(os.Stdout, options)
	}

	return slog.New(handler)
}
