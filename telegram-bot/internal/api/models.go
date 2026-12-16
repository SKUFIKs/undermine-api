package api

import (
	"encoding/json"
	"time"
)

// IssueCodeRequest asks UnderMineApi to issue a one-time code for a deep-link challenge.
type IssueCodeRequest struct {
	LinkToken        string `json:"linkToken"`
	TelegramID       int64  `json:"telegramId"`
	TelegramUsername string `json:"telegramUsername,omitempty"`
}

// IssueCodeResponse is returned after the API validates the deep link and binds the Telegram ID.
type IssueCodeResponse struct {
	Code             string    `json:"code"`
	ExpiresAt        time.Time `json:"expiresAt"`
	ExpiresInSeconds int       `json:"expiresInSeconds"`
	Username         string    `json:"username"`
	RealName         string    `json:"realName"`
	Purpose          string    `json:"purpose"`
}

// UserProfile is the read-only player profile exposed by the internal bot API.
type UserProfile struct {
	UserID               int64          `json:"userId"`
	Username             string         `json:"username"`
	RealName             string         `json:"realName"`
	UUID                 string         `json:"uuid"`
	Role                 string         `json:"role"`
	RegisteredAt         *int64         `json:"registeredAt"`
	LastLoginAt          *int64         `json:"lastLoginAt"`
	IsBanned             bool           `json:"isBanned"`
	BanReason            *string        `json:"banReason"`
	BanExpiresAt         *time.Time     `json:"banExpiresAt"`
	TotalBansCount       int            `json:"totalBansCount"`
	TelegramLinkedAt     *time.Time     `json:"telegramLinkedAt"`
	VerificationRequired bool           `json:"verificationRequired"`
	Statistics           UserStatistics `json:"statistics"`
}

// UserStatistics contains the player's aggregate game statistics.
type UserStatistics struct {
	PlayTime int64 `json:"playTime"`
	Murders  int   `json:"murders"`
	Deaths   int   `json:"deaths"`
}

// errorEnvelope mirrors the unified error contract of UnderMineApi.
type errorEnvelope struct {
	Status    int    `json:"status"`
	Error     string `json:"error"`
	Message   string `json:"message"`
	RequestID string `json:"request_id"`
}

// DownloadsResponse is the public client download catalog returned by the internal API.
type DownloadsResponse struct {
	Enabled         bool               `json:"enabled"`
	DisabledMessage string             `json:"disabledMessage"`
	Platforms       []DownloadPlatform `json:"platforms"`
}

// DownloadPlatform groups enabled artifacts for one operating system or the manual build.
type DownloadPlatform struct {
	Platform  string             `json:"platform"`
	Notes     string             `json:"notes"`
	Artifacts []DownloadArtifact `json:"artifacts"`
}

// DownloadArtifact is one downloadable file with its public HTTPS URL.
type DownloadArtifact struct {
	Variant     string  `json:"variant"`
	Title       string  `json:"title"`
	Version     string  `json:"version"`
	DownloadURL string  `json:"downloadUrl"`
	MirrorURL   *string `json:"mirrorUrl"`
	FileName    *string `json:"fileName"`
	SizeBytes   *int64  `json:"sizeBytes"`
	Sha256      *string `json:"sha256"`
}

// AdminDownloadsStatus is the compact status shown by the /admin screen.
type AdminDownloadsStatus struct {
	Enabled              bool   `json:"enabled"`
	DisabledMessage      string `json:"disabledMessage"`
	ActivePlatformsCount int    `json:"activePlatformsCount"`
}

// ToggleDownloadsRequest changes the global client download switch.
type ToggleDownloadsRequest struct {
	ActorTelegramID int64  `json:"actorTelegramId"`
	Enabled         bool   `json:"enabled"`
	DisabledMessage string `json:"disabledMessage,omitempty"`
}

// ToggleDownloadsResponse confirms the new global switch state.
type ToggleDownloadsResponse struct {
	Enabled         bool   `json:"enabled"`
	DisabledMessage string `json:"disabledMessage"`
}

// SupportStatus is returned by GET /api/internal/v1/telegram/support/status.
type SupportStatus struct {
	SupportEnabled      bool `json:"supportEnabled"`
	OpenTicketID        *int `json:"openTicketId"`
	CooldownSecondsLeft int  `json:"cooldownSecondsLeft"`
}

// SupportUserProfile is the brief player card embedded into support tickets.
type SupportUserProfile struct {
	Linked       bool       `json:"linked"`
	UserID       *int64     `json:"userId"`
	Username     *string    `json:"username"`
	RealName     *string    `json:"realName"`
	Role         *string    `json:"role"`
	PlayTime     int64      `json:"playTime"`
	IsBanned     bool       `json:"isBanned"`
	BanReason    *string    `json:"banReason"`
	BanExpiresAt *time.Time `json:"banExpiresAt"`
}

// CreateSupportTicketRequest is sent when a player submits a support ticket.
type CreateSupportTicketRequest struct {
	TelegramID       int64  `json:"telegramId"`
	TelegramUsername string `json:"telegramUsername,omitempty"`
	MessageText      string `json:"messageText"`
	HasAttachment    bool   `json:"hasAttachment"`
}

// CreateSupportTicketResponse contains the new ticket id and player profile.
type CreateSupportTicketResponse struct {
	TicketID  int                `json:"ticketId"`
	Status    string             `json:"status"`
	CreatedAt time.Time          `json:"createdAt"`
	User      SupportUserProfile `json:"user"`
}

// SupportGroupMessageRequest stores the admin-group card location for a ticket.
type SupportGroupMessageRequest struct {
	GroupChatID    int64 `json:"groupChatId"`
	GroupMessageID int   `json:"groupMessageId"`
}

// SupportGroupMessageResponse confirms the stored card location.
type SupportGroupMessageResponse struct {
	TicketID       int   `json:"ticketId"`
	GroupChatID    int64 `json:"groupChatId"`
	GroupMessageID int   `json:"groupMessageId"`
}

// AppendSupportUserMessageRequest appends a player follow-up to an active ticket.
type AppendSupportUserMessageRequest struct {
	TelegramID    int64  `json:"telegramId"`
	MessageText   string `json:"messageText"`
	HasAttachment bool   `json:"hasAttachment"`
}

// AppendSupportUserMessageResponse returns the updated ticket and group card ids.
type AppendSupportUserMessageResponse struct {
	TicketID                int                   `json:"ticketId"`
	Status                  string                `json:"status"`
	ConsecutiveUserMessages int                   `json:"consecutiveUserMessages"`
	MessageID               int64                 `json:"messageId"`
	GroupChatID             *int64                `json:"groupChatId"`
	GroupMessageID          *int                  `json:"groupMessageId"`
	UpdatedAt               time.Time             `json:"updatedAt"`
	Ticket                  *SupportTicketDetails `json:"ticket,omitempty"`
}

// SupportTicketMessage is one message in a support ticket thread.
type SupportTicketMessage struct {
	ID            int64     `json:"id"`
	SenderRole    string    `json:"senderRole"`
	SenderName    *string   `json:"senderName"`
	MessageText   string    `json:"messageText"`
	HasAttachment bool      `json:"hasAttachment"`
	Delivered     bool      `json:"delivered"`
	CreatedAt     time.Time `json:"createdAt"`
}

// SupportTicketDetails is the full ticket card returned to admins.
type SupportTicketDetails struct {
	ID                      int                    `json:"id"`
	TelegramID              int64                  `json:"telegramId"`
	TelegramUsername        *string                `json:"telegramUsername"`
	Status                  string                 `json:"status"`
	GroupChatID             *int64                 `json:"groupChatId"`
	GroupMessageID          *int                   `json:"groupMessageId"`
	LastAdminName           *string                `json:"lastAdminName"`
	ConsecutiveUserMessages int                    `json:"consecutiveUserMessages"`
	CreatedAt               time.Time              `json:"createdAt"`
	UpdatedAt               time.Time              `json:"updatedAt"`
	ClosedAt                *time.Time             `json:"closedAt"`
	User                    SupportUserProfile     `json:"user"`
	Messages                []SupportTicketMessage `json:"messages"`
}

// AdminReplySupportTicketRequest stores an admin reply and delivery flag.
type AdminReplySupportTicketRequest struct {
	ActorTelegramID int64  `json:"actorTelegramId"`
	MessageText     string `json:"messageText"`
	HasAttachment   bool   `json:"hasAttachment"`
	Delivered       *bool  `json:"delivered,omitempty"`
}

// AdminReplySupportTicketResponse supplies the player Telegram id for delivery.
type AdminReplySupportTicketResponse struct {
	TicketID       int       `json:"ticketId"`
	MessageID      int64     `json:"messageId"`
	Status         string    `json:"status"`
	Delivered      bool      `json:"delivered"`
	UserTelegramID int64     `json:"userTelegramId"`
	GroupChatID    *int64    `json:"groupChatId"`
	GroupMessageID *int      `json:"groupMessageId"`
	LastAdminName  *string   `json:"lastAdminName"`
	UpdatedAt      time.Time `json:"updatedAt"`
}

// CloseSupportTicketRequest closes a ticket as an acting admin.
type CloseSupportTicketRequest struct {
	ActorTelegramID int64 `json:"actorTelegramId"`
}

// CloseSupportTicketResponse contains ids needed to notify the player and update the card.
type CloseSupportTicketResponse struct {
	TicketID       int       `json:"ticketId"`
	Status         string    `json:"status"`
	ClosedAt       time.Time `json:"closedAt"`
	UserTelegramID int64     `json:"userTelegramId"`
	GroupChatID    *int64    `json:"groupChatId"`
	GroupMessageID *int      `json:"groupMessageId"`
	LastAdminName  *string   `json:"lastAdminName"`
}

// SupportDeliveryUpdateRequest changes the delivered flag of an admin reply.
type SupportDeliveryUpdateRequest struct {
	ActorTelegramID int64 `json:"actorTelegramId"`
	Delivered       bool  `json:"delivered"`
}

// SupportDeliveryUpdateResponse confirms the delivery flag update.
type SupportDeliveryUpdateResponse struct {
	TicketID  int   `json:"ticketId"`
	MessageID int64 `json:"messageId"`
	Delivered bool  `json:"delivered"`
}

// ServersResponse is the public active-server list returned to the bot.
type ServersResponse struct {
	Servers []ServerInfo `json:"servers"`
}

// ServerInfo is a public server status item with no internal endpoints or errors.
type ServerInfo struct {
	ServerID      int64  `json:"serverId"`
	ServerName    string `json:"serverName"`
	GameVersion   string `json:"gameVersion"`
	LoaderType    string `json:"loaderType"`
	IsOnline      bool   `json:"isOnline"`
	PlayersOnline *int   `json:"playersOnline"`
	PlayersMax    *int   `json:"playersMax"`
	LatencyMs     *int   `json:"latencyMs"`
	UptimeSeconds *int64 `json:"uptimeSeconds"`
	LastCheckedAt *int64 `json:"lastCheckedAt"`
}

// UnlinkUserResponse confirms successful Telegram unlinking.
type UnlinkUserResponse struct {
	Success              bool   `json:"success"`
	Username             string `json:"username"`
	RealName             string `json:"realName"`
	VerificationRequired bool   `json:"verificationRequired"`
}

// LeaseNotificationsRequest asks the API for a batch of notifications.
type LeaseNotificationsRequest struct {
	Limit        int `json:"limit"`
	LeaseSeconds int `json:"leaseSeconds"`
}

// NotificationItem is one leased outbox row with its raw JSON payload.
type NotificationItem struct {
	ID        int64           `json:"id"`
	ChatID    int64           `json:"chatId"`
	EventType string          `json:"eventType"`
	Payload   json.RawMessage `json:"payload"`
	Attempts  int             `json:"attempts"`
	CreatedAt time.Time       `json:"createdAt"`
}

// LeaseNotificationsResponse contains the leased notification batch.
type LeaseNotificationsResponse struct {
	Items []NotificationItem `json:"items"`
}

// NotificationAckResult reports the delivery outcome for one leased notification.
type NotificationAckResult struct {
	ID                int64  `json:"id"`
	Outcome           string `json:"outcome"`
	RetryAfterSeconds int    `json:"retryAfterSeconds,omitempty"`
	Error             string `json:"error,omitempty"`
}

// AckNotificationsRequest acknowledges a processed batch.
type AckNotificationsRequest struct {
	Results []NotificationAckResult `json:"results"`
}

// AckNotificationsResponse reports how many leased rows were updated.
type AckNotificationsResponse struct {
	Processed int `json:"processed"`
}

// NotificationPrefs is the player's personal notification subscription state.
type NotificationPrefs struct {
	Username        string `json:"username"`
	RealName        string `json:"realName"`
	LoginNewIP      bool   `json:"loginNewIp"`
	PasswordChanged bool   `json:"passwordChanged"`
	BanEvents       bool   `json:"banEvents"`
	IsBotBlocked    bool   `json:"isBotBlocked"`
}

// UpdateNotificationPrefsRequest updates only the supplied subscription flags.
type UpdateNotificationPrefsRequest struct {
	LoginNewIP      *bool `json:"loginNewIp,omitempty"`
	PasswordChanged *bool `json:"passwordChanged,omitempty"`
	BanEvents       *bool `json:"banEvents,omitempty"`
}
