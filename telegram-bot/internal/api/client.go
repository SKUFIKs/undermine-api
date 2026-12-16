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
