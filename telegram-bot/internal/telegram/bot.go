// Package telegram wires the Telegram SDK, middleware and command handlers together.
package telegram

import (
	"context"
	"errors"
	"fmt"
	"log/slog"
	"strings"
	"time"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/metrics"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/telegram/handlers"
)

// Service owns the long-polling Telegram bot.
type Service struct {
	bot    *bot.Bot
	logger *slog.Logger
	token  string
}

type botMessenger struct {
	bot   *bot.Bot
	token string
}

func (m *botMessenger) SendMessage(ctx context.Context, chatID int64, text string) error {
	if m.bot == nil {
		return errors.New("telegram bot is not initialized")
	}

	_, err := m.bot.SendMessage(ctx, &bot.SendMessageParams{
		ChatID:    chatID,
		Text:      text,
		ParseMode: models.ParseModeHTML,
	})
	if err != nil {
		return fmt.Errorf("send telegram message: %s", redactToken(err.Error(), m.token))
	}
	return nil
}

// New constructs the SDK bot, registers handlers and installs the middleware chain.
func New(
	token string,
	api handlers.VerificationAPI,
	logger *slog.Logger,
	metric *metrics.Metrics,
	rateLimitPerMinute int,
) (*Service, error) {
	if logger == nil {
		logger = slog.Default()
	}

	messenger := &botMessenger{token: token}
	handler := handlers.New(api, messenger, logger, metric)
	limiter := NewRateLimiter(rateLimitPerMinute, time.Minute)

	sdkBot, err := bot.New(
		token,
		bot.WithDefaultHandler(handler.Default),
		bot.WithMiddlewares(
			Recovery(logger, metric),
			Logging(logger),
			PrivateChatOnly(logger),
			UserRateLimit(limiter, logger, metric),
		),
		bot.WithAllowedUpdates(bot.AllowedUpdates{"message"}),
		bot.WithErrorsHandler(func(err error) {
			if err == nil {
				return
			}
			logger.Error("telegram polling error", "error", redactToken(err.Error(), token))
		}),
	)
	if err != nil {
		return nil, fmt.Errorf("create telegram bot: %s", redactToken(err.Error(), token))
	}

	messenger.bot = sdkBot

	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/start", bot.MatchTypePrefix, handler.Start)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/profile", bot.MatchTypePrefix, handler.Profile)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/help", bot.MatchTypePrefix, handler.Help)

	return &Service{
		bot:    sdkBot,
		logger: logger,
		token:  token,
	}, nil
}

// Start runs long polling until ctx is canceled.
func (s *Service) Start(ctx context.Context) {
	s.bot.Start(ctx)
}

// SetMyCommands registers the visible command menu. Failures are logged as warnings
// because a menu problem must not prevent the bot from serving requests.
func (s *Service) SetMyCommands(ctx context.Context) {
	_, err := s.bot.SetMyCommands(ctx, &bot.SetMyCommandsParams{
		Commands: []models.BotCommand{
			{Command: "profile", Description: "Профиль игрока"},
			{Command: "help", Description: "Справка по командам"},
		},
	})
	if err != nil {
		s.logger.WarnContext(ctx, "failed to register telegram commands",
			"error", redactToken(err.Error(), s.token))
	}
}

func redactToken(value, token string) string {
	if token == "" {
		return value
	}
	return strings.ReplaceAll(value, token, "[redacted]")
}
