// Package handlers contains the Telegram command handlers. It depends only on small
// consumer-side interfaces so the UI logic can be tested without a real bot or API.
package handlers

import (
	"context"
	"io"
	"log/slog"
	"sync"
	"time"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/tz"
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
	GetDownloads(ctx context.Context, telegramID int64) (*api.DownloadsResponse, error)
	GetOpenCampaigns(ctx context.Context, telegramID int64) (*api.TelegramOpenCampaignsResponse, error)
	GetCampaignDetails(ctx context.Context, campaignID, telegramID int64) (*api.TelegramApplicationCampaignResponse, error)
	SubmitApplication(ctx context.Context, request api.TelegramApplicationSubmitRequest) (*api.TelegramApplicationSubmitResponse, error)
	WithdrawApplication(ctx context.Context, applicationID, telegramID int64) (*api.TelegramApplicationSubmitResponse, error)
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
	GetTelegramCommandAccess(ctx context.Context, telegramID int64) (*api.TelegramCommandAccess, error)
	UnlinkUser(ctx context.Context, telegramID int64) (*api.UnlinkUserResponse, error)
	GetNotificationPrefs(ctx context.Context, telegramID int64) (*api.NotificationPrefs, error)
	UpdateNotificationPrefs(ctx context.Context, telegramID int64, request api.UpdateNotificationPrefsRequest) (*api.NotificationPrefs, error)
	GetAdminMe(ctx context.Context, actorTelegramID int64) (*api.AdminMe, error)
	GetAdminReports(ctx context.Context, actorTelegramID int64, status string, page, pageSize int) (*api.AdminReportPage, error)
	GetAdminReport(ctx context.Context, actorTelegramID, reportID int64) (*api.AdminReportDetails, error)
	UpdateAdminReport(ctx context.Context, actorTelegramID, reportID int64, request api.UpdateAdminReportRequest) (*api.AdminReportDetails, error)
	SearchAdminUsers(ctx context.Context, actorTelegramID int64, query string) ([]api.AdminUserSearchItem, error)
	GetAdminUser(ctx context.Context, actorTelegramID, userID int64) (*api.AdminUserCard, error)
	BanAdminUser(ctx context.Context, actorTelegramID, userID int64, reason string, expiresAt *int64, files []api.EvidenceUpload) (*api.AdminBanResponse, error)
	UnbanAdminUser(ctx context.Context, actorTelegramID, userID int64) (*api.AdminUnbanResponse, error)
	GetAdminChat(ctx context.Context, actorTelegramID int64, serverID *int64, page, pageSize int) (*api.AdminChatResponse, error)
	GetAdminMaintenance(ctx context.Context, actorTelegramID int64) (*api.AdminMaintenanceResponse, error)
	SetAdminMaintenance(ctx context.Context, actorTelegramID int64, enabled bool) (*api.AdminMaintenanceResponse, error)
}

// FileDownloader downloads a Telegram attachment by file_id with a hard byte limit.
type FileDownloader interface {
	DownloadFile(ctx context.Context, fileID string, maxBytes int64) (io.ReadCloser, error)
}

// groupChatSyncAPI is implemented by the production API client. Test doubles may omit it;
// passive /servers synchronization is best-effort and never required for a response.
type groupChatSyncAPI interface {
	SyncChat(ctx context.Context, request api.TelegramKnownChatSyncRequest) (*api.TelegramKnownChat, error)
}

type applicationAvailabilityAPI interface {
	GetApplicationAvailability(ctx context.Context) (*api.ApplicationAvailability, error)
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
	SetMyCommands(ctx context.Context, chatID int64, commands []models.BotCommand) error
}

// Observer receives command, download view, callback and support counters.
type Observer interface {
	Command(command, result string)
	DownloadsView(platform string)
	SupportEvent(action, result string)
	ApplicationEvent(action, result string)
	AdminAction(action, result string)
	SetFSMActive(count int)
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
	timeZone               *tz.Provider

	adminFSMTTL time.Duration
	adminFSM    *adminFSMStore
	files       FileDownloader

	applicationFSMTTL time.Duration
	applicationFSM    *applicationFSMStore

	fsmCountsMu          sync.Mutex
	adminFSMActive       int
	applicationFSMActive int

	chatSyncDebounce time.Duration
	chatSyncMu       sync.Mutex
	chatSyncSeen     map[int64]time.Time

	availabilityTTL time.Duration
	availabilityMu  sync.Mutex
	availability    api.ApplicationAvailability
	availabilityAt  time.Time

	menuMu         sync.Mutex
	menuSignatures map[int64]string
	knownChats     map[int64]int64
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

	h := &Handler{
		api:                    api,
		messenger:              messenger,
		logger:                 logger,
		observer:               observer,
		supportFSMTTL:          10 * time.Minute,
		supportState:           newSupportStateStore(),
		serversRefreshCooldown: 5 * time.Second,
		uxState:                newUXStateStore(),
		now:                    time.Now,
		timeZone:               tz.NewProvider(time.UTC),
		adminFSMTTL:            10 * time.Minute,
		applicationFSMTTL:      20 * time.Minute,
		chatSyncDebounce:       10 * time.Minute,
		chatSyncSeen:           make(map[int64]time.Time),
		availabilityTTL:        60 * time.Second,
		menuSignatures:         make(map[int64]string),
		knownChats:             make(map[int64]int64),
	}
	h.adminFSM = newAdminFSMStore(h.adminFSMTTL, h.observeAdminFSMActive)
	h.applicationFSM = newApplicationFSMStore(
		h.applicationFSMTTL,
		h.observeApplicationFSMActive,
	)
	return h
}

// SetTimeZoneProvider injects the shared runtime time zone provider.
func (h *Handler) SetTimeZoneProvider(provider *tz.Provider) {
	if provider == nil {
		provider = tz.NewProvider(time.UTC)
	}
	h.timeZone = provider
}

func (h *Handler) location() *time.Location {
	if h == nil || h.timeZone == nil {
		return time.UTC
	}
	return h.timeZone.Location()
}

// ConfigureAdmin injects the admin FSM TTL and Telegram file downloader.
func (h *Handler) ConfigureAdmin(ttl time.Duration, files FileDownloader) {
	if ttl <= 0 {
		ttl = 10 * time.Minute
	}
	if h.adminFSM != nil {
		h.adminFSM.Close()
	}
	h.adminFSMTTL = ttl
	h.files = files
	h.adminFSM = newAdminFSMStore(ttl, h.observeAdminFSMActive)
	h.observeAdminFSMActive(0)
	if files == nil {
		return
	}
	// Production wiring always passes the Telegram messenger, so the background janitor
	// starts here; unit tests may pass nil when they only exercise the store lazily.
	h.adminFSM.startJanitor(time.Minute)
}

// ConfigureApplications sets the in-memory application FSM TTL.
func (h *Handler) ConfigureApplications(ttl time.Duration) {
	if ttl <= 0 {
		ttl = 20 * time.Minute
	}
	if h.applicationFSM != nil {
		h.applicationFSM.Close()
	}
	h.applicationFSMTTL = ttl
	h.applicationFSM = newApplicationFSMStore(ttl, h.observeApplicationFSMActive)
	h.applicationFSM.startJanitor(time.Minute)
	h.observeApplicationFSMActive(0)
}

// Close stops background admin and application FSM cleanup.
func (h *Handler) Close() {
	if h.adminFSM != nil {
		h.adminFSM.Close()
	}
	if h.applicationFSM != nil {
		h.applicationFSM.Close()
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

func (h *Handler) observeAdmin(action, result string) {
	if h.observer != nil {
		h.observer.AdminAction(action, result)
	}
}

func (h *Handler) observeApplication(action, result string) {
	if h.observer != nil {
		h.observer.ApplicationEvent(action, result)
	}
}

func (h *Handler) observeAdminFSMActive(count int) {
	h.fsmCountsMu.Lock()
	h.adminFSMActive = count
	total := h.adminFSMActive + h.applicationFSMActive
	h.fsmCountsMu.Unlock()
	h.observeFSMActive(total)
}

func (h *Handler) observeApplicationFSMActive(count int) {
	h.fsmCountsMu.Lock()
	h.applicationFSMActive = count
	total := h.adminFSMActive + h.applicationFSMActive
	h.fsmCountsMu.Unlock()
	h.observeFSMActive(total)
}

func (h *Handler) observeFSMActive(count int) {
	if h.observer != nil {
		h.observer.SetFSMActive(count)
	}
}

// ApplicationAvailability returns a short-lived global snapshot of active campaign kinds.
// The last successful response is kept on API failures so menus never flicker unexpectedly.
func (h *Handler) ApplicationAvailability(ctx context.Context) api.ApplicationAvailability {
	if h == nil {
		return api.ApplicationAvailability{}
	}
	now := h.now()
	h.availabilityMu.Lock()
	defer h.availabilityMu.Unlock()
	if !h.availabilityAt.IsZero() && now.Sub(h.availabilityAt) < h.availabilityTTL {
		return h.availability
	}
	client, ok := h.api.(applicationAvailabilityAPI)
	if !ok {
		return h.availability
	}
	requestCtx, cancel := context.WithTimeout(context.WithoutCancel(ctx), 5*time.Second)
	defer cancel()
	availability, err := client.GetApplicationAvailability(requestCtx)
	if err != nil {
		if h.logger != nil {
			h.logger.WarnContext(ctx, "failed to refresh application availability", "error", err)
		}
		return h.availability
	}
	if availability != nil {
		h.availability = *availability
		h.availabilityAt = now
	}
	return h.availability
}
