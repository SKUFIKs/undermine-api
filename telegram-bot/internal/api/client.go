// Package api is a small HTTP adapter for the private UnderMineApi bot endpoints.
package api

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"mime/multipart"
	"net"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"time"
)

const (
	userAgent                = "UnderMineTgBot/1.0"
	maxResponseBytes         = 1 << 20
	maxErrorBody             = 512
	maxBanEvidenceFileBytes  = 10 * 1024 * 1024
	maxBanEvidenceTotalBytes = 40 * 1024 * 1024
)

// Observer receives API request telemetry. Metrics implements it; tests may use nil.
type Observer interface {
	APIRequest(endpoint, status string)
	APIDuration(endpoint string, duration time.Duration)
}

// Client talks only to the internal UnderMineApi endpoints.
type Client struct {
	baseURL          string
	token            string
	httpClient       *http.Client
	uploadHTTPClient *http.Client
	observer         Observer
}

// NewClient builds a client with the shared bot token and a bounded request timeout.
func NewClient(baseURL, token string, timeout time.Duration, observer Observer) *Client {
	return NewClientWithUploadTimeout(baseURL, token, timeout, 60*time.Second, observer)
}

// NewClientWithUploadTimeout builds a client with a separate timeout for multipart uploads.
func NewClientWithUploadTimeout(
	baseURL, token string,
	timeout, uploadTimeout time.Duration,
	observer Observer,
) *Client {
	if timeout <= 0 {
		timeout = 10 * time.Second
	}
	if uploadTimeout <= 0 {
		uploadTimeout = 60 * time.Second
	}

	return &Client{
		baseURL: strings.TrimRight(baseURL, "/"),
		token:   token,
		httpClient: &http.Client{
			Timeout: timeout,
		},
		uploadHTTPClient: &http.Client{
			Timeout: uploadTimeout,
		},
		observer: observer,
	}
}

// IssueCode validates a deep link and returns the one-time code for the player.
func (c *Client) IssueCode(ctx context.Context, request IssueCodeRequest) (*IssueCodeResponse, error) {
	var response IssueCodeResponse
	if err := c.do(ctx, http.MethodPost, "issue_code",
		"/api/internal/v1/telegram/issue-code", request, &response); err != nil {
		return nil, fmt.Errorf("issue telegram code: %w", err)
	}

	return &response, nil
}

// GetUserByTelegramID returns the profile linked to the Telegram account.
func (c *Client) GetUserByTelegramID(ctx context.Context, telegramID int64) (*UserProfile, error) {
	var response UserProfile
	path := "/api/internal/v1/telegram/users/" + strconv.FormatInt(telegramID, 10)

	if err := c.do(ctx, http.MethodGet, "get_user", path, nil, &response); err != nil {
		return nil, fmt.Errorf("get telegram user: %w", err)
	}

	return &response, nil
}

// GetConfig returns the bot runtime configuration (notably the display time zone).
func (c *Client) GetConfig(ctx context.Context) (*BotConfig, error) {
	var response BotConfig
	if err := c.do(ctx, http.MethodGet, "get_bot_config",
		"/api/internal/v1/telegram/config", nil, &response); err != nil {
		return nil, fmt.Errorf("get bot config: %w", err)
	}

	return &response, nil
}

// GetCaptchaSettings returns the admin-managed join-request captcha configuration.
func (c *Client) GetCaptchaSettings(ctx context.Context) (*CaptchaSettings, error) {
	var response CaptchaSettings
	if err := c.do(ctx, http.MethodGet, "get_captcha_settings",
		"/api/internal/v1/telegram/captcha/settings", nil, &response); err != nil {
		return nil, fmt.Errorf("get captcha settings: %w", err)
	}

	return &response, nil
}

// SyncChat stores a group/channel membership update for announcement targeting.
func (c *Client) SyncChat(
	ctx context.Context,
	request TelegramKnownChatSyncRequest,
) (*TelegramKnownChat, error) {
	var response TelegramKnownChat
	if err := c.do(ctx, http.MethodPost, "sync_chat",
		"/api/internal/v1/telegram/chats/sync", request, &response); err != nil {
		return nil, fmt.Errorf("sync telegram chat: %w", err)
	}
	return &response, nil
}

// GetDownloads returns the public client download catalog for one Telegram account.
func (c *Client) GetDownloads(ctx context.Context, telegramID int64) (*DownloadsResponse, error) {
	var response DownloadsResponse
	path := "/api/internal/v1/telegram/downloads?telegramId=" + strconv.FormatInt(telegramID, 10)
	if err := c.do(ctx, http.MethodGet, "get_downloads",
		path, nil, &response); err != nil {
		return nil, fmt.Errorf("get downloads: %w", err)
	}

	return &response, nil
}

// GetOpenCampaigns returns currently open recruitment campaigns for a Telegram account.
func (c *Client) GetOpenCampaigns(
	ctx context.Context,
	telegramID int64,
) (*TelegramOpenCampaignsResponse, error) {
	var response TelegramOpenCampaignsResponse
	path := "/api/internal/v1/telegram/applications/open?telegramId=" +
		strconv.FormatInt(telegramID, 10)
	if err := c.do(ctx, http.MethodGet, "get_open_campaigns", path, nil, &response); err != nil {
		return nil, fmt.Errorf("get open campaigns: %w", err)
	}
	return &response, nil
}

// GetApplicationAvailability returns which participation commands are currently relevant.
func (c *Client) GetApplicationAvailability(
	ctx context.Context,
) (*ApplicationAvailability, error) {
	var response ApplicationAvailability
	if err := c.do(ctx, http.MethodGet, "get_application_availability",
		"/api/internal/v1/telegram/applications/availability", nil, &response); err != nil {
		return nil, fmt.Errorf("get application availability: %w", err)
	}
	return &response, nil
}

// GetCampaignDetails returns one campaign with its active questions and player status.
func (c *Client) GetCampaignDetails(
	ctx context.Context,
	campaignID, telegramID int64,
) (*TelegramApplicationCampaignResponse, error) {
	var response TelegramApplicationCampaignResponse
	path := "/api/internal/v1/telegram/applications/campaigns/" +
		strconv.FormatInt(campaignID, 10) +
		"?telegramId=" + strconv.FormatInt(telegramID, 10)
	if err := c.do(ctx, http.MethodGet, "get_campaign_details", path, nil, &response); err != nil {
		return nil, fmt.Errorf("get campaign details: %w", err)
	}
	return &response, nil
}

// SubmitApplication creates one recruitment application.
func (c *Client) SubmitApplication(
	ctx context.Context,
	request TelegramApplicationSubmitRequest,
) (*TelegramApplicationSubmitResponse, error) {
	var response TelegramApplicationSubmitResponse
	if err := c.do(ctx, http.MethodPost, "submit_application",
		"/api/internal/v1/telegram/applications", request, &response); err != nil {
		return nil, fmt.Errorf("submit application: %w", err)
	}
	return &response, nil
}

// WithdrawApplication withdraws an active application owned by the Telegram account.
func (c *Client) WithdrawApplication(
	ctx context.Context,
	applicationID, telegramID int64,
) (*TelegramApplicationSubmitResponse, error) {
	var response TelegramApplicationSubmitResponse
	path := "/api/internal/v1/telegram/applications/" +
		strconv.FormatInt(applicationID, 10) + "/withdraw"
	request := TelegramApplicationWithdrawRequest{TelegramID: telegramID}
	if err := c.do(ctx, http.MethodPost, "withdraw_application", path, request, &response); err != nil {
		return nil, fmt.Errorf("withdraw application: %w", err)
	}
	return &response, nil
}

// GetAdminDownloads returns the download switch state for the Telegram admin screen.
func (c *Client) GetAdminDownloads(ctx context.Context, actorTelegramID int64) (*AdminDownloadsStatus, error) {
	var response AdminDownloadsStatus
	path := "/api/internal/v1/telegram/admin/downloads?actorTelegramId=" +
		strconv.FormatInt(actorTelegramID, 10)

	if err := c.do(ctx, http.MethodGet, "get_admin_downloads", path, nil, &response); err != nil {
		return nil, fmt.Errorf("get admin downloads: %w", err)
	}

	return &response, nil
}

// ToggleDownloads changes the global client download switch as a Telegram admin.
func (c *Client) ToggleDownloads(
	ctx context.Context,
	actorTelegramID int64,
	enabled bool,
	disabledMessage string,
) (*ToggleDownloadsResponse, error) {
	var response ToggleDownloadsResponse
	request := ToggleDownloadsRequest{
		ActorTelegramID: actorTelegramID,
		Enabled:         enabled,
		DisabledMessage: disabledMessage,
	}

	if err := c.do(ctx, http.MethodPost, "toggle_downloads",
		"/api/internal/v1/telegram/admin/downloads/toggle", request, &response); err != nil {
		return nil, fmt.Errorf("toggle downloads: %w", err)
	}

	return &response, nil
}

func (c *Client) do(
	ctx context.Context,
	method string,
	endpoint string,
	path string,
	payload any,
	target any,
) error {
	var body io.Reader
	if payload != nil {
		encoded, err := json.Marshal(payload)
		if err != nil {
			return fmt.Errorf("encode request: %w", err)
		}
		body = bytes.NewReader(encoded)
	}

	request, err := http.NewRequestWithContext(ctx, method, c.baseURL+path, body)
	if err != nil {
		return fmt.Errorf("build request: %w", err)
	}

	request.Header.Set("X-Internal-Token", c.token)
	request.Header.Set("User-Agent", userAgent)
	request.Header.Set("Accept", "application/json")
	if payload != nil {
		request.Header.Set("Content-Type", "application/json")
	}

	started := time.Now()
	response, err := c.httpClient.Do(request)
	if err != nil {
		c.observe(endpoint, statusFromError(err), time.Since(started))
		return fmt.Errorf("http request: %w", err)
	}
	defer response.Body.Close()

	c.observe(endpoint, strconv.Itoa(response.StatusCode), time.Since(started))

	responseBody, err := io.ReadAll(io.LimitReader(response.Body, maxResponseBytes))
	if err != nil {
		return fmt.Errorf("read response: %w", err)
	}

	if response.StatusCode < http.StatusOK || response.StatusCode >= http.StatusMultipleChoices {
		return parseAPIError(response.StatusCode, responseBody)
	}

	if target == nil {
		return nil
	}

	if err := json.Unmarshal(responseBody, target); err != nil {
		return fmt.Errorf("decode response: %w", err)
	}

	return nil
}

func (c *Client) observe(endpoint, status string, duration time.Duration) {
	if c.observer == nil {
		return
	}

	c.observer.APIRequest(endpoint, status)
	c.observer.APIDuration(endpoint, duration)
}

func parseAPIError(statusCode int, body []byte) *APIError {
	var envelope errorEnvelope
	if err := json.Unmarshal(body, &envelope); err == nil {
		code := strings.TrimSpace(envelope.Error)
		if code == "" {
			code = fmt.Sprintf("HTTP_%d", statusCode)
		}

		message := strings.TrimSpace(envelope.Message)
		if message == "" {
			message = fallbackMessage(statusCode, body)
		}

		return &APIError{
			StatusCode: statusCode,
			Code:       code,
			Message:    message,
			RequestID:  envelope.RequestID,
		}
	}

	return &APIError{
		StatusCode: statusCode,
		Code:       fmt.Sprintf("HTTP_%d", statusCode),
		Message:    fallbackMessage(statusCode, body),
	}
}

func fallbackMessage(statusCode int, body []byte) string {
	message := strings.Join(strings.Fields(string(body)), " ")
	if message == "" {
		message = http.StatusText(statusCode)
	}
	if message == "" {
		message = "request failed"
	}
	if len(message) > maxErrorBody {
		message = message[:maxErrorBody]
	}

	return message
}

func statusFromError(err error) string {
	if errors.Is(err, context.DeadlineExceeded) {
		return "timeout"
	}

	var netError net.Error
	if errors.As(err, &netError) && netError.Timeout() {
		return "timeout"
	}

	return "error"
}

// GetSupportStatus returns support availability, active ticket and cooldown for a player.
func (c *Client) GetSupportStatus(ctx context.Context, telegramID int64) (*SupportStatus, error) {
	var response SupportStatus
	path := "/api/internal/v1/telegram/support/status?telegramId=" + strconv.FormatInt(telegramID, 10)
	if err := c.do(ctx, http.MethodGet, "support_status", path, nil, &response); err != nil {
		return nil, fmt.Errorf("get support status: %w", err)
	}
	return &response, nil
}

// CreateSupportTicket creates a support ticket with its first message.
func (c *Client) CreateSupportTicket(ctx context.Context, request CreateSupportTicketRequest) (*CreateSupportTicketResponse, error) {
	var response CreateSupportTicketResponse
	if err := c.do(ctx, http.MethodPost, "support_create_ticket",
		"/api/internal/v1/telegram/support/tickets", request, &response); err != nil {
		return nil, fmt.Errorf("create support ticket: %w", err)
	}
	return &response, nil
}

// SetSupportGroupMessage saves the admin-group card location for a ticket.
func (c *Client) SetSupportGroupMessage(ctx context.Context, ticketID int, groupChatID int64, groupMessageID int) (*SupportGroupMessageResponse, error) {
	var response SupportGroupMessageResponse
	path := "/api/internal/v1/telegram/support/tickets/" + strconv.Itoa(ticketID) + "/group-message"
	request := SupportGroupMessageRequest{GroupChatID: groupChatID, GroupMessageID: groupMessageID}
	if err := c.do(ctx, http.MethodPatch, "support_set_group_message", path, request, &response); err != nil {
		return nil, fmt.Errorf("set support group message: %w", err)
	}
	return &response, nil
}

// AppendSupportUserMessage appends a player follow-up to an active ticket.
func (c *Client) AppendSupportUserMessage(ctx context.Context, ticketID int, request AppendSupportUserMessageRequest) (*AppendSupportUserMessageResponse, error) {
	var response AppendSupportUserMessageResponse
	path := "/api/internal/v1/telegram/support/tickets/" + strconv.Itoa(ticketID) + "/user-message"
	if err := c.do(ctx, http.MethodPost, "support_append_user_message", path, request, &response); err != nil {
		return nil, fmt.Errorf("append support user message: %w", err)
	}
	return &response, nil
}

// GetSupportTicket returns full ticket details for an acting admin.
func (c *Client) GetSupportTicket(ctx context.Context, ticketID int, actorTelegramID int64) (*SupportTicketDetails, error) {
	var response SupportTicketDetails
	path := "/api/internal/v1/telegram/support/tickets/" + strconv.Itoa(ticketID) +
		"?actorTelegramId=" + strconv.FormatInt(actorTelegramID, 10)
	if err := c.do(ctx, http.MethodGet, "support_get_ticket", path, nil, &response); err != nil {
		return nil, fmt.Errorf("get support ticket: %w", err)
	}
	return &response, nil
}

// AddSupportAdminReply stores an admin reply on a ticket.
func (c *Client) AddSupportAdminReply(ctx context.Context, ticketID int, request AdminReplySupportTicketRequest) (*AdminReplySupportTicketResponse, error) {
	var response AdminReplySupportTicketResponse
	path := "/api/internal/v1/telegram/support/tickets/" + strconv.Itoa(ticketID) + "/admin-reply"
	if err := c.do(ctx, http.MethodPost, "support_admin_reply", path, request, &response); err != nil {
		return nil, fmt.Errorf("add support admin reply: %w", err)
	}
	return &response, nil
}

// CloseSupportTicket closes a ticket as an acting admin.
func (c *Client) CloseSupportTicket(ctx context.Context, ticketID int, actorTelegramID int64) (*CloseSupportTicketResponse, error) {
	var response CloseSupportTicketResponse
	path := "/api/internal/v1/telegram/support/tickets/" + strconv.Itoa(ticketID) + "/close"
	request := CloseSupportTicketRequest{ActorTelegramID: actorTelegramID}
	if err := c.do(ctx, http.MethodPost, "support_close_ticket", path, request, &response); err != nil {
		return nil, fmt.Errorf("close support ticket: %w", err)
	}
	return &response, nil
}

// MarkSupportReplyDelivered updates the delivered flag of an admin reply.
func (c *Client) MarkSupportReplyDelivered(ctx context.Context, ticketID int, messageID int64, actorTelegramID int64, delivered bool) (*SupportDeliveryUpdateResponse, error) {
	var response SupportDeliveryUpdateResponse
	path := "/api/internal/v1/telegram/support/tickets/" + strconv.Itoa(ticketID) +
		"/messages/" + strconv.FormatInt(messageID, 10) + "/delivery"
	request := SupportDeliveryUpdateRequest{ActorTelegramID: actorTelegramID, Delivered: delivered}
	if err := c.do(ctx, http.MethodPatch, "support_mark_delivery", path, request, &response); err != nil {
		return nil, fmt.Errorf("mark support reply delivery: %w", err)
	}
	return &response, nil
}

// GetServers returns active game servers for the public /servers command.
func (c *Client) GetServers(ctx context.Context) (*ServersResponse, error) {
	var response ServersResponse
	if err := c.do(ctx, http.MethodGet, "get_servers",
		"/api/internal/v1/telegram/servers", nil, &response); err != nil {
		return nil, fmt.Errorf("get servers: %w", err)
	}
	return &response, nil
}

// GetTelegramCommandAccess returns the disabled bot commands for the user's role.
func (c *Client) GetTelegramCommandAccess(ctx context.Context, telegramID int64) (*TelegramCommandAccess, error) {
	var response TelegramCommandAccess
	path := "/api/internal/v1/telegram/commands/access?telegramId=" + strconv.FormatInt(telegramID, 10)
	if err := c.do(ctx, http.MethodGet, "get_command_access", path, nil, &response); err != nil {
		return nil, fmt.Errorf("get telegram command access: %w", err)
	}
	return &response, nil
}

// UnlinkUser unlinks the Telegram account linked to telegramID.
func (c *Client) UnlinkUser(ctx context.Context, telegramID int64) (*UnlinkUserResponse, error) {
	var response UnlinkUserResponse
	path := "/api/internal/v1/telegram/users/" + strconv.FormatInt(telegramID, 10) + "/unlink"
	if err := c.do(ctx, http.MethodPost, "unlink_user", path, nil, &response); err != nil {
		return nil, fmt.Errorf("unlink telegram user: %w", err)
	}
	return &response, nil
}

// LeaseNotifications claims a batch of pending or lease-expired outbox rows.
func (c *Client) LeaseNotifications(ctx context.Context, limit, leaseSeconds int) (*LeaseNotificationsResponse, error) {
	var response LeaseNotificationsResponse
	request := LeaseNotificationsRequest{Limit: limit, LeaseSeconds: leaseSeconds}
	if err := c.do(ctx, http.MethodPost, "lease_notifications",
		"/api/internal/v1/telegram/notifications/lease", request, &response); err != nil {
		return nil, fmt.Errorf("lease notifications: %w", err)
	}
	return &response, nil
}

// AckNotifications acknowledges the outcomes of a leased notification batch.
func (c *Client) AckNotifications(ctx context.Context, results []NotificationAckResult) (*AckNotificationsResponse, error) {
	var response AckNotificationsResponse
	request := AckNotificationsRequest{Results: results}
	if err := c.do(ctx, http.MethodPost, "ack_notifications",
		"/api/internal/v1/telegram/notifications/ack", request, &response); err != nil {
		return nil, fmt.Errorf("ack notifications: %w", err)
	}
	return &response, nil
}

// GetNotificationPrefs returns a player's Telegram notification subscriptions.
func (c *Client) GetNotificationPrefs(ctx context.Context, telegramID int64) (*NotificationPrefs, error) {
	var response NotificationPrefs
	path := "/api/internal/v1/telegram/users/" + strconv.FormatInt(telegramID, 10) + "/notifications"
	if err := c.do(ctx, http.MethodGet, "get_notification_prefs", path, nil, &response); err != nil {
		return nil, fmt.Errorf("get notification prefs: %w", err)
	}
	return &response, nil
}

// GetAdminMe returns the acting admin's capabilities and menu state.
func (c *Client) GetAdminMe(ctx context.Context, actorTelegramID int64) (*AdminMe, error) {
	var response AdminMe
	path := adminPath("me", actorTelegramID)
	if err := c.do(ctx, http.MethodGet, "get_admin_me", path, nil, &response); err != nil {
		return nil, fmt.Errorf("get admin me: %w", err)
	}
	return &response, nil
}

// GetAdminReports returns a filtered page of crash reports.
func (c *Client) GetAdminReports(
	ctx context.Context,
	actorTelegramID int64,
	status string,
	page, pageSize int,
) (*AdminReportPage, error) {
	var response AdminReportPage
	values := url.Values{}
	values.Set("actorTelegramId", strconv.FormatInt(actorTelegramID, 10))
	if status != "" {
		values.Set("status", status)
	}
	values.Set("page", strconv.Itoa(page))
	values.Set("pageSize", strconv.Itoa(pageSize))
	path := "/api/internal/v1/telegram/admin/reports?" + values.Encode()
	if err := c.do(ctx, http.MethodGet, "get_admin_reports", path, nil, &response); err != nil {
		return nil, fmt.Errorf("get admin reports: %w", err)
	}
	return &response, nil
}

// GetAdminReport returns one crash report with file metadata only.
func (c *Client) GetAdminReport(ctx context.Context, actorTelegramID, reportID int64) (*AdminReportDetails, error) {
	var response AdminReportDetails
	path := "/api/internal/v1/telegram/admin/reports/" + strconv.FormatInt(reportID, 10) +
		"?actorTelegramId=" + strconv.FormatInt(actorTelegramID, 10)
	if err := c.do(ctx, http.MethodGet, "get_admin_report", path, nil, &response); err != nil {
		return nil, fmt.Errorf("get admin report: %w", err)
	}
	return &response, nil
}

// UpdateAdminReport changes report status and/or admin note.
func (c *Client) UpdateAdminReport(
	ctx context.Context,
	actorTelegramID, reportID int64,
	request UpdateAdminReportRequest,
) (*AdminReportDetails, error) {
	var response AdminReportDetails
	request.ActorTelegramID = actorTelegramID
	path := "/api/internal/v1/telegram/admin/reports/" + strconv.FormatInt(reportID, 10)
	if err := c.do(ctx, http.MethodPatch, "update_admin_report", path, request, &response); err != nil {
		return nil, fmt.Errorf("update admin report: %w", err)
	}
	return &response, nil
}

// SearchAdminUsers searches players for moderation.
func (c *Client) SearchAdminUsers(
	ctx context.Context,
	actorTelegramID int64,
	query string,
) ([]AdminUserSearchItem, error) {
	var response []AdminUserSearchItem
	path := adminPath("users/search", actorTelegramID) + "&query=" + url.QueryEscape(query)
	if err := c.do(ctx, http.MethodGet, "search_admin_users", path, nil, &response); err != nil {
		return nil, fmt.Errorf("search admin users: %w", err)
	}
	return response, nil
}

// GetAdminUser returns a player's moderation card.
func (c *Client) GetAdminUser(ctx context.Context, actorTelegramID, userID int64) (*AdminUserCard, error) {
	var response AdminUserCard
	path := "/api/internal/v1/telegram/admin/users/" + strconv.FormatInt(userID, 10) +
		"?actorTelegramId=" + strconv.FormatInt(actorTelegramID, 10)
	if err := c.do(ctx, http.MethodGet, "get_admin_user", path, nil, &response); err != nil {
		return nil, fmt.Errorf("get admin user: %w", err)
	}
	return &response, nil
}

// BanAdminUser streams evidence files in multipart form data to the API.
func (c *Client) BanAdminUser(
	ctx context.Context,
	actorTelegramID, userID int64,
	reason string,
	expiresAt *int64,
	files []EvidenceUpload,
) (*AdminBanResponse, error) {
	pr, pw := io.Pipe()
	writer := multipart.NewWriter(pw)
	writeDone := make(chan error, 1)

	go func() {
		err := func() error {
			if err := writer.WriteField("actorTelegramId", strconv.FormatInt(actorTelegramID, 10)); err != nil {
				return err
			}
			if err := writer.WriteField("reason", reason); err != nil {
				return err
			}
			if expiresAt != nil {
				if err := writer.WriteField("expiresAt", strconv.FormatInt(*expiresAt, 10)); err != nil {
					return err
				}
			}
			var total int64
			for _, file := range files {
				if file.Open == nil {
					return fmt.Errorf("evidence file %q has no opener", file.FileName)
				}
				part, err := writer.CreateFormFile("evidence", file.FileName)
				if err != nil {
					return err
				}
				reader, err := file.Open(ctx)
				if err != nil {
					return err
				}
				written, copyErr := io.Copy(part, io.LimitReader(reader, maxBanEvidenceFileBytes+1))
				closeErr := reader.Close()
				if copyErr != nil {
					return copyErr
				}
				if closeErr != nil {
					return closeErr
				}
				if written > maxBanEvidenceFileBytes {
					return fmt.Errorf("evidence file %q exceeds 10 MB limit", file.FileName)
				}
				total += written
				if total > maxBanEvidenceTotalBytes {
					return fmt.Errorf("evidence files exceed 40 MB total limit")
				}
			}
			return writer.Close()
		}()

		if err != nil {
			_ = pw.CloseWithError(err)
		} else {
			_ = pw.Close()
		}
		writeDone <- err
	}()

	path := "/api/internal/v1/telegram/admin/users/" + strconv.FormatInt(userID, 10) + "/ban"
	request, err := http.NewRequestWithContext(ctx, http.MethodPost, c.baseURL+path, pr)
	if err != nil {
		_ = pw.CloseWithError(err)
		_ = pr.Close()
		<-writeDone
		return nil, fmt.Errorf("ban user upload: build request: %w", err)
	}
	request.Header.Set("X-Internal-Token", c.token)
	request.Header.Set("User-Agent", userAgent)
	request.Header.Set("Accept", "application/json")
	request.Header.Set("Content-Type", writer.FormDataContentType())

	started := time.Now()
	response, err := c.uploadHTTPClient.Do(request)
	if err != nil {
		_ = pr.Close()
		writeErr := <-writeDone
		c.observe("ban_admin_user", statusFromError(err), time.Since(started))
		if writeErr != nil {
			return nil, fmt.Errorf("ban user upload: %w", writeErr)
		}
		return nil, fmt.Errorf("ban user upload: http request: %w", err)
	}
	defer response.Body.Close()

	c.observe("ban_admin_user", strconv.Itoa(response.StatusCode), time.Since(started))

	if response.StatusCode < http.StatusOK || response.StatusCode >= http.StatusMultipleChoices {
		_ = pr.Close()
		writeErr := <-writeDone
		body, readErr := io.ReadAll(io.LimitReader(response.Body, maxResponseBytes))
		if readErr != nil {
			return nil, fmt.Errorf("ban user upload: read error response: %w", readErr)
		}
		apiErr := parseAPIError(response.StatusCode, body)
		if writeErr != nil {
			return nil, fmt.Errorf("ban user upload: %w", writeErr)
		}
		return nil, apiErr
	}

	body, readErr := io.ReadAll(io.LimitReader(response.Body, maxResponseBytes))
	writeErr := <-writeDone
	if readErr != nil {
		return nil, fmt.Errorf("ban user upload: read response: %w", readErr)
	}
	if writeErr != nil {
		return nil, fmt.Errorf("ban user upload: %w", writeErr)
	}

	var result AdminBanResponse
	if err := json.Unmarshal(body, &result); err != nil {
		return nil, fmt.Errorf("ban user upload: decode response: %w", err)
	}
	return &result, nil
}

// UnbanAdminUser removes active bans from a player.
func (c *Client) UnbanAdminUser(ctx context.Context, actorTelegramID, userID int64) (*AdminUnbanResponse, error) {
	var response AdminUnbanResponse
	request := struct {
		ActorTelegramID int64 `json:"actorTelegramId"`
	}{ActorTelegramID: actorTelegramID}
	path := "/api/internal/v1/telegram/admin/users/" + strconv.FormatInt(userID, 10) + "/unban"
	if err := c.do(ctx, http.MethodPost, "unban_admin_user", path, request, &response); err != nil {
		return nil, fmt.Errorf("unban admin user: %w", err)
	}
	return &response, nil
}

// GetAdminChat returns chat messages and selectable servers for the admin view.
func (c *Client) GetAdminChat(
	ctx context.Context,
	actorTelegramID int64,
	serverID *int64,
	page, pageSize int,
) (*AdminChatResponse, error) {
	var response AdminChatResponse
	values := url.Values{}
	values.Set("actorTelegramId", strconv.FormatInt(actorTelegramID, 10))
	if serverID != nil {
		values.Set("serverId", strconv.FormatInt(*serverID, 10))
	}
	values.Set("page", strconv.Itoa(page))
	values.Set("pageSize", strconv.Itoa(pageSize))
	path := "/api/internal/v1/telegram/admin/chat?" + values.Encode()
	if err := c.do(ctx, http.MethodGet, "get_admin_chat", path, nil, &response); err != nil {
		return nil, fmt.Errorf("get admin chat: %w", err)
	}
	return &response, nil
}

// GetAdminMaintenance returns the maintenance mode state.
func (c *Client) GetAdminMaintenance(ctx context.Context, actorTelegramID int64) (*AdminMaintenanceResponse, error) {
	var response AdminMaintenanceResponse
	if err := c.do(ctx, http.MethodGet, "get_admin_maintenance",
		adminPath("maintenance", actorTelegramID), nil, &response); err != nil {
		return nil, fmt.Errorf("get admin maintenance: %w", err)
	}
	return &response, nil
}

// SetAdminMaintenance toggles maintenance mode.
func (c *Client) SetAdminMaintenance(
	ctx context.Context,
	actorTelegramID int64,
	enabled bool,
) (*AdminMaintenanceResponse, error) {
	var response AdminMaintenanceResponse
	request := struct {
		ActorTelegramID int64 `json:"actorTelegramId"`
		Enabled         bool  `json:"enabled"`
	}{ActorTelegramID: actorTelegramID, Enabled: enabled}
	if err := c.do(ctx, http.MethodPost, "set_admin_maintenance",
		"/api/internal/v1/telegram/admin/maintenance", request, &response); err != nil {
		return nil, fmt.Errorf("set admin maintenance: %w", err)
	}
	return &response, nil
}

func adminPath(resource string, actorTelegramID int64) string {
	return "/api/internal/v1/telegram/admin/" + resource +
		"?actorTelegramId=" + strconv.FormatInt(actorTelegramID, 10)
}

// UpdateNotificationPrefs updates selected notification subscription flags.
func (c *Client) UpdateNotificationPrefs(
	ctx context.Context,
	telegramID int64,
	request UpdateNotificationPrefsRequest,
) (*NotificationPrefs, error) {
	var response NotificationPrefs
	path := "/api/internal/v1/telegram/users/" + strconv.FormatInt(telegramID, 10) + "/notifications"
	if err := c.do(ctx, http.MethodPatch, "update_notification_prefs", path, request, &response); err != nil {
		return nil, fmt.Errorf("update notification prefs: %w", err)
	}
	return &response, nil
}
