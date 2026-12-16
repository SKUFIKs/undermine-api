// Package api is a small HTTP adapter for the private UnderMineApi bot endpoints.
package api

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"strconv"
	"strings"
	"time"
)

const (
	userAgent        = "UnderMineTgBot/1.0"
	maxResponseBytes = 1 << 20
	maxErrorBody     = 512
)

// Observer receives API request telemetry. Metrics implements it; tests may use nil.
type Observer interface {
	APIRequest(endpoint, status string)
	APIDuration(endpoint string, duration time.Duration)
}

// Client talks only to the internal UnderMineApi endpoints.
type Client struct {
	baseURL    string
	token      string
	httpClient *http.Client
	observer   Observer
}

// NewClient builds a client with the shared bot token and a bounded request timeout.
func NewClient(baseURL, token string, timeout time.Duration, observer Observer) *Client {
	if timeout <= 0 {
		timeout = 10 * time.Second
	}

	return &Client{
		baseURL: strings.TrimRight(baseURL, "/"),
		token:   token,
		httpClient: &http.Client{
			Timeout: timeout,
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

// GetDownloads returns the public client download catalog.
func (c *Client) GetDownloads(ctx context.Context) (*DownloadsResponse, error) {
	var response DownloadsResponse
	if err := c.do(ctx, http.MethodGet, "get_downloads",
		"/api/internal/v1/telegram/downloads", nil, &response); err != nil {
		return nil, fmt.Errorf("get downloads: %w", err)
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
