// Package handlers contains the Telegram command handlers. It depends only on small
// consumer-side interfaces so the UI logic can be tested without a real bot or API.
package handlers

import (
	"context"
	"log/slog"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

// VerificationAPI is the subset of the UnderMineApi client used by the bot.
type VerificationAPI interface {
	IssueCode(ctx context.Context, request api.IssueCodeRequest) (*api.IssueCodeResponse, error)
	GetUserByTelegramID(ctx context.Context, telegramID int64) (*api.UserProfile, error)
	GetDownloads(ctx context.Context) (*api.DownloadsResponse, error)
	GetAdminDownloads(ctx context.Context, actorTelegramID int64) (*api.AdminDownloadsStatus, error)
	ToggleDownloads(ctx context.Context, actorTelegramID int64, enabled bool, disabledMessage string) (*api.ToggleDownloadsResponse, error)
}

// Messenger sends HTML-formatted text to a Telegram chat, optionally with an inline keyboard.
type Messenger interface {
	SendMessage(ctx context.Context, chatID int64, text string) error
	SendMessageWithKeyboard(ctx context.Context, chatID int64, text string, keyboard *models.InlineKeyboardMarkup) error
}

// Observer receives command and download view counters.
type Observer interface {
	Command(command, result string)
	DownloadsView(platform string)
}

// CallbackResult is the screen returned by a callback route handler. The router in the
// telegram package always answers the callback query and edits or resends the message.
type CallbackResult struct {
	Text       string
	Keyboard   *models.InlineKeyboardMarkup
	AnswerText string
	Alert      bool
	Result     string
}

// Handler implements /start, /download, /profile, /admin, /help, callbacks and the fallback.
type Handler struct {
	api       VerificationAPI
	messenger Messenger
	logger    *slog.Logger
	observer  Observer
}

// New builds a Handler. A nil logger falls back to slog.Default.
func New(
	api VerificationAPI,
	messenger Messenger,
	logger *slog.Logger,
	observer Observer,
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
