// Package handlers contains the Telegram command handlers. It depends only on small
// consumer-side interfaces so the UI logic can be tested without a real bot or API.
package handlers

import (
	"context"
	"log/slog"
	"time"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

// SupportMessageOptions carries optional Telegram send options for support messages.
type SupportMessageOptions struct {
	ThreadID         int
	Keyboard         *models.InlineKeyboardMarkup
	ReplyToMessageID int
	ForceReply       bool
}

// VerificationAPI is the subset of the UnderMineApi client used by the bot.
type VerificationAPI interface {
	IssueCode(ctx context.Context, request api.IssueCodeRequest) (*api.IssueCodeResponse, error)
	GetUserByTelegramID(ctx context.Context, telegramID int64) (*api.UserProfile, error)
	GetDownloads(ctx context.Context) (*api.DownloadsResponse, error)
	GetAdminDownloads(ctx context.Context, actorTelegramID int64) (*api.AdminDownloadsStatus, error)
	ToggleDownloads(ctx context.Context, actorTelegramID int64, enabled bool, disabledMessage string) (*api.ToggleDownloadsResponse, error)
	GetSupportStatus(ctx context.Context, telegramID int64) (*api.SupportStatus, error)
	CreateSupportTicket(ctx context.Context, request api.CreateSupportTicketRequest) (*api.CreateSupportTicketResponse, error)
	SetSupportGroupMessage(ctx context.Context, ticketID int, groupChatID int64, groupMessageID int) (*api.SupportGroupMessageResponse, error)
	AppendSupportUserMessage(ctx context.Context, ticketID int, request api.AppendSupportUserMessageRequest) (*api.AppendSupportUserMessageResponse, error)
	GetSupportTicket(ctx context.Context, ticketID int, actorTelegramID int64) (*api.SupportTicketDetails, error)
	AddSupportAdminReply(ctx context.Context, ticketID int, request api.AdminReplySupportTicketRequest) (*api.AdminReplySupportTicketResponse, error)
	CloseSupportTicket(ctx context.Context, ticketID int, actorTelegramID int64) (*api.CloseSupportTicketResponse, error)
	MarkSupportReplyDelivered(ctx context.Context, ticketID int, messageID int64, actorTelegramID int64, delivered bool) (*api.SupportDeliveryUpdateResponse, error)
	GetServers(ctx context.Context) (*api.ServersResponse, error)
	UnlinkUser(ctx context.Context, telegramID int64) (*api.UnlinkUserResponse, error)
	GetNotificationPrefs(ctx context.Context, telegramID int64) (*api.NotificationPrefs, error)
	UpdateNotificationPrefs(ctx context.Context, telegramID int64, request api.UpdateNotificationPrefsRequest) (*api.NotificationPrefs, error)
}

// Messenger sends HTML-formatted text/media to Telegram chats and edits messages.
type Messenger interface {
	SendMessage(ctx context.Context, chatID int64, text string) error
	SendMessageWithKeyboard(ctx context.Context, chatID int64, text string, keyboard *models.InlineKeyboardMarkup) error
	SendMessageWithOptions(ctx context.Context, chatID int64, text string, options SupportMessageOptions) (int, error)
	SendPhoto(ctx context.Context, chatID int64, fileID string, caption string, options SupportMessageOptions) (int, error)
	SendDocument(ctx context.Context, chatID int64, fileID string, caption string, options SupportMessageOptions) (int, error)
	EditMessage(ctx context.Context, chatID int64, messageID int, text string, keyboard *models.InlineKeyboardMarkup) error
	DeleteMessage(ctx context.Context, chatID int64, messageID int) error
}

// Observer receives command, download view, callback and support counters.
type Observer interface {
	Command(command, result string)
	DownloadsView(platform string)
	SupportEvent(action, result string)
}

// CallbackResult is the screen returned by a callback route handler. The router in the
// telegram package always answers the callback query and edits or resends the message.
type CallbackResult struct {
	Text       string
	Keyboard   *models.InlineKeyboardMarkup
	AnswerText string
	Alert      bool
	Result     string
	SkipEdit   bool
}

// Handler implements /start, /download, /support, /profile, /admin, /help, callbacks and the fallback.
type Handler struct {
	api       VerificationAPI
	messenger Messenger
	logger    *slog.Logger
	observer  Observer

	supportGroupID  int64
	supportThreadID int64
	supportFSMTTL   time.Duration
	selfBotID       int64
	supportState    *supportStateStore

	serversRefreshCooldown time.Duration
	uxState                *uxStateStore
	now                    func() time.Time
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
		api:                    api,
		messenger:              messenger,
		logger:                 logger,
		observer:               observer,
		supportFSMTTL:          10 * time.Minute,
		supportState:           newSupportStateStore(),
		serversRefreshCooldown: 5 * time.Second,
		uxState:                newUXStateStore(),
		now:                    time.Now,
	}
}

// ConfigureServers sets the optional in-memory refresh cooldown for servers:refresh.
func (h *Handler) ConfigureServers(cooldown time.Duration) {
	if cooldown < 0 {
		cooldown = 0
	}
	h.serversRefreshCooldown = cooldown
}

// ConfigureSupport injects support configuration and the bot id discovered at startup.
func (h *Handler) ConfigureSupport(groupID, threadID int64, fsmTTL time.Duration, selfBotID int64) {
	if fsmTTL <= 0 {
		fsmTTL = 10 * time.Minute
	}
	h.supportGroupID = groupID
	h.supportThreadID = threadID
	h.supportFSMTTL = fsmTTL
	h.selfBotID = selfBotID
}

func (h *Handler) supportEnabled() bool {
	return h != nil && h.supportGroupID != 0
}

func (h *Handler) observeSupport(action, result string) {
	if h.observer != nil {
		h.observer.SupportEvent(action, result)
	}
}
