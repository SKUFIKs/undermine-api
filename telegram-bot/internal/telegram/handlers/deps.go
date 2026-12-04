// Package handlers contains the Telegram command handlers. It depends only on small
// consumer-side interfaces so the UI logic can be tested without a real bot or API.
package handlers

import (
	"context"
	"log/slog"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

// VerificationAPI is the subset of the UnderMineApi client used by the bot.
type VerificationAPI interface {
	IssueCode(ctx context.Context, request api.IssueCodeRequest) (*api.IssueCodeResponse, error)
	GetUserByTelegramID(ctx context.Context, telegramID int64) (*api.UserProfile, error)
}

// Messenger sends HTML-formatted text to a Telegram chat.
type Messenger interface {
	SendMessage(ctx context.Context, chatID int64, text string) error
}

// CommandObserver receives command result counters.
type CommandObserver interface {
	Command(command, result string)
}

// Handler implements /start, /profile, /help and the fallback response.
type Handler struct {
	api       VerificationAPI
	messenger Messenger
	logger    *slog.Logger
	observer  CommandObserver
}

// New builds a Handler. A nil logger falls back to slog.Default.
func New(
	api VerificationAPI,
	messenger Messenger,
	logger *slog.Logger,
	observer CommandObserver,
) *Handler {
	if logger == nil {
		logger = slog.Default()
	}

	return &Handler{
		api:       api,
		messenger: messenger,
		logger:    logger,
		observer:  observer,
	}
}
