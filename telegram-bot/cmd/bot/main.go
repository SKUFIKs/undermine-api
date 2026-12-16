package main

import (
	"context"
	"errors"
	"fmt"
	"log/slog"
	"os"
	"os/signal"
	"syscall"
	"time"

	"golang.org/x/sync/errgroup"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/config"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/metrics"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/notifications"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/telegram"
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
	collector := metrics.New()
	apiClient := api.NewClientWithUploadTimeout(
		cfg.APIBaseURL,
		cfg.APIInternalToken,
		cfg.APITimeout,
		cfg.APIUploadTimeout,
		collector,
	)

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
	)
	if err != nil {
		return err
	}

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	commandsCtx, cancel := context.WithTimeout(ctx, 10*time.Second)
	botService.SetMyCommands(commandsCtx)
	cancel()

	logger.Info("starting undermine telegram bot",
		"api_base_url", cfg.APIBaseURL,
		"metrics_enabled", cfg.MetricsEnabled,
		"metrics_addr", cfg.MetricsAddr,
	)

	group, groupCtx := errgroup.WithContext(ctx)

	group.Go(func() error {
		botService.Start(groupCtx)
		return nil
	})

	if cfg.NotificationsEnabled {
		sender, err := notifications.NewTelegramSender(cfg.BotToken)
		if err != nil {
			return err
		}
		limiter := notifications.NewLimiter(cfg.NotificationsGlobalRPS)
		worker := notifications.NewWorker(
			apiClient,
			notifications.HTMLRenderer{},
			limiter,
			sender,
			collector,
			logger,
			cfg.NotificationsPoll,
			cfg.NotificationsBatchSize,
		)
		collector.SetNotificationsWorkerEnabled(true)
		group.Go(func() error {
			worker.Run(groupCtx)
			return nil
		})
	} else {
		collector.SetNotificationsWorkerEnabled(false)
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
