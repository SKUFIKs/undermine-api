package api

import (
	"context"
	"encoding/json"
	"errors"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

const testToken = "01234567890123456789012345678901"

type observedRequest struct {
	endpoint string
	status   string
}

type fakeObserver struct {
	requests  []observedRequest
	durations []time.Duration
}

func (o *fakeObserver) APIRequest(endpoint, status string) {
	o.requests = append(o.requests, observedRequest{endpoint: endpoint, status: status})
}

func (o *fakeObserver) APIDuration(_ string, duration time.Duration) {
	o.durations = append(o.durations, duration)
}

func TestIssueCodeSendsHeadersAndDecodesResponse(t *testing.T) {
	t.Parallel()

	observer := &fakeObserver{}
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			t.Errorf("method = %s, want POST", r.Method)
		}
		if got := r.Header.Get("X-Internal-Token"); got != testToken {
			t.Errorf("X-Internal-Token = %q", got)
		}
		if got := r.Header.Get("User-Agent"); got != userAgent {
			t.Errorf("User-Agent = %q", got)
		}
		if got := r.Header.Get("Accept"); got != "application/json" {
			t.Errorf("Accept = %q", got)
		}
		if got := r.Header.Get("Content-Type"); got != "application/json" {
			t.Errorf("Content-Type = %q", got)
		}

		var request IssueCodeRequest
		if err := json.NewDecoder(r.Body).Decode(&request); err != nil {
			t.Errorf("decode request: %v", err)
		}
		if request.LinkToken != "raw-token" || request.TelegramID != 42 || request.TelegramUsername != "skuf" {
			t.Errorf("unexpected request: %+v", request)
		}

		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(IssueCodeResponse{
			Code:             "482915",
			ExpiresAt:        time.Date(2026, 12, 3, 13, 30, 0, 0, time.UTC),
			ExpiresInSeconds: 600,
			Username:         "player",
			RealName:         "Player",
			Purpose:          "register",
		})
	}))
	t.Cleanup(server.Close)

	client := NewClient(server.URL+"/", testToken, time.Second, observer)
	response, err := client.IssueCode(context.Background(), IssueCodeRequest{
		LinkToken:        "raw-token",
		TelegramID:       42,
		TelegramUsername: "skuf",
	})
	if err != nil {
		t.Fatalf("IssueCode: %v", err)
	}

	if response.Code != "482915" || response.ExpiresInSeconds != 600 || response.Purpose != "register" {
		t.Fatalf("unexpected response: %+v", response)
	}
	if len(observer.requests) != 1 || observer.requests[0] != (observedRequest{"issue_code", "200"}) {
		t.Fatalf("observer requests = %+v", observer.requests)
	}
	if len(observer.durations) != 1 {
		t.Fatalf("observer durations = %d", len(observer.durations))
	}
}

func TestIssueCodeMapsHTTPErrorsToAPIError(t *testing.T) {
	t.Parallel()

	tests := []struct {
		name      string
		status    int
		body      string
		code      string
		message   string
		requestID string
	}{
		{
			name:      "unauthorized",
			status:    http.StatusUnauthorized,
			body:      `{"status":401,"error":"UNAUTHORIZED","message":"A valid token is required.","request_id":"req-1"}`,
			code:      "UNAUTHORIZED",
			message:   "A valid token is required.",
			requestID: "req-1",
		},
		{
			name:    "challenge not found",
			status:  http.StatusNotFound,
			body:    `{"status":404,"error":"CHALLENGE_NOT_FOUND","message":"Verification challenge not found."}`,
			code:    "CHALLENGE_NOT_FOUND",
			message: "Verification challenge not found.",
		},
		{
			name:    "already linked",
			status:  http.StatusConflict,
			body:    `{"status":409,"error":"TELEGRAM_ALREADY_LINKED","message":"Already linked."}`,
			code:    "TELEGRAM_ALREADY_LINKED",
			message: "Already linked.",
		},
		{
			name:    "expired",
			status:  http.StatusGone,
			body:    `{"status":410,"error":"CHALLENGE_EXPIRED","message":"Challenge expired."}`,
			code:    "CHALLENGE_EXPIRED",
			message: "Challenge expired.",
		},
		{
			name:    "disabled",
			status:  http.StatusServiceUnavailable,
			body:    `{"status":503,"error":"TELEGRAM_BOT_DISABLED","message":"Disabled."}`,
			code:    "TELEGRAM_BOT_DISABLED",
			message: "Disabled.",
		},
		{
			name:    "access gate",
			status:  http.StatusForbidden,
			body:    `{"status":403,"error":"ACCESS_GATE_REQUIRED","message":"Apply first."}`,
			code:    "ACCESS_GATE_REQUIRED",
			message: "Apply first.",
		},
		{
			name:    "non-json",
			status:  http.StatusBadGateway,
			body:    "upstream is unavailable",
			code:    "HTTP_502",
			message: "upstream is unavailable",
		},
		{
			name:    "malformed-json",
			status:  http.StatusBadRequest,
			body:    `{"status":`,
			code:    "HTTP_400",
			message: `{"status":`,
		},
	}

	for _, test := range tests {
		test := test
		t.Run(test.name, func(t *testing.T) {
			t.Parallel()

			server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
				w.WriteHeader(test.status)
				_, _ = w.Write([]byte(test.body))
			}))
			t.Cleanup(server.Close)

			client := NewClient(server.URL, testToken, time.Second, nil)
			_, err := client.IssueCode(context.Background(), IssueCodeRequest{
				LinkToken:  "x",
				TelegramID: 1,
			})

			var apiErr *APIError
			if !errors.As(err, &apiErr) {
				t.Fatalf("error %T is not *APIError: %v", err, err)
			}
			if apiErr.StatusCode != test.status || apiErr.Code != test.code {
				t.Fatalf("APIError = %+v, want status=%d code=%s", apiErr, test.status, test.code)
			}
			if apiErr.Message != test.message {
				t.Fatalf("message = %q, want %q", apiErr.Message, test.message)
			}
			if apiErr.RequestID != test.requestID {
				t.Fatalf("request id = %q, want %q", apiErr.RequestID, test.requestID)
			}
		})
	}
}

func TestGetUserByTelegramID(t *testing.T) {
	t.Parallel()

	t.Run("active profile", func(t *testing.T) {
		t.Parallel()

		server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			if r.URL.Path != "/api/internal/v1/telegram/users/123456789" {
				t.Errorf("path = %q", r.URL.Path)
			}
			if r.Header.Get("X-Internal-Token") != testToken || r.Header.Get("User-Agent") != userAgent {
				t.Error("required headers are missing")
			}

			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{
				"userId":42,
				"username":"player",
				"realName":"Player",
				"uuid":"00000000-0000-0000-0000-000000000000",
				"role":"user",
				"isBanned":false,
				"banReason":null,
				"banExpiresAt":null,
				"telegramLinkedAt":"2026-12-03T13:20:00Z",
				"statistics":{
					"playTime":120,
					"murders":18,
					"deaths":4,
					"playTimeSeconds":120,
					"distanceMeters":2233,
					"mobKills":15,
					"playerKills":3,
					"damageDealt":750,
					"damageTaken":400,
					"hasServerStats":true
				}
			}`))
		}))
		t.Cleanup(server.Close)

		client := NewClient(server.URL, testToken, time.Second, nil)
		profile, err := client.GetUserByTelegramID(context.Background(), 123456789)
		if err != nil {
			t.Fatalf("GetUserByTelegramID: %v", err)
		}

		if profile.UserID != 42 || profile.RealName != "Player" || profile.IsBanned {
			t.Fatalf("unexpected profile: %+v", profile)
		}
		if profile.Statistics.PlayTime != 120 || profile.Statistics.Murders != 18 ||
			profile.Statistics.PlayTimeSeconds != 120 ||
			profile.Statistics.DistanceMeters != 2233 ||
			profile.Statistics.MobKills != 15 ||
			profile.Statistics.PlayerKills != 3 ||
			profile.Statistics.DamageDealt != 750 ||
			profile.Statistics.DamageTaken != 400 ||
			!profile.Statistics.HasServerStats {
			t.Fatalf("unexpected statistics: %+v", profile.Statistics)
		}
		if profile.TelegramLinkedAt == nil {
			t.Fatal("TelegramLinkedAt is nil")
		}
	})

	t.Run("banned profile", func(t *testing.T) {
		t.Parallel()

		server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{
				"userId":42,
				"username":"player",
				"realName":"Player",
				"uuid":"x",
				"role":"user",
				"isBanned":true,
				"banReason":"cheating",
				"banExpiresAt":"2027-01-01T00:00:00Z",
				"telegramLinkedAt":null,
				"statistics":{"playTime":0,"murders":0,"deaths":0}
			}`))
		}))
		t.Cleanup(server.Close)

		client := NewClient(server.URL, testToken, time.Second, nil)
		profile, err := client.GetUserByTelegramID(context.Background(), 1)
		if err != nil {
			t.Fatalf("GetUserByTelegramID: %v", err)
		}

		if !profile.IsBanned || profile.BanReason == nil || *profile.BanReason != "cheating" {
			t.Fatalf("unexpected ban state: %+v", profile)
		}
		if profile.BanExpiresAt == nil {
			t.Fatal("BanExpiresAt is nil")
		}
	})
}

func TestGetUserByTelegramIDNotFound(t *testing.T) {
	t.Parallel()

	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
		w.WriteHeader(http.StatusNotFound)
		_, _ = w.Write([]byte(`{"status":404,"error":"USER_NOT_FOUND","message":"No user is linked."}`))
	}))
	t.Cleanup(server.Close)

	client := NewClient(server.URL, testToken, time.Second, nil)
	_, err := client.GetUserByTelegramID(context.Background(), 1)

	var apiErr *APIError
	if !errors.As(err, &apiErr) || !apiErr.HasCode("USER_NOT_FOUND") {
		t.Fatalf("unexpected error: %v", err)
	}
}

func TestInvalidJSONOnSuccessIsAnError(t *testing.T) {
	t.Parallel()

	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
		w.WriteHeader(http.StatusOK)
		_, _ = w.Write([]byte("not json"))
	}))
	t.Cleanup(server.Close)

	client := NewClient(server.URL, testToken, time.Second, nil)
	_, err := client.IssueCode(context.Background(), IssueCodeRequest{LinkToken: "x", TelegramID: 1})
	if err == nil {
		t.Fatal("expected an error")
	}

	var apiErr *APIError
	if errors.As(err, &apiErr) {
		t.Fatalf("invalid 200 response must not be APIError: %+v", apiErr)
	}
}

func TestTimeoutIsReported(t *testing.T) {
	t.Parallel()

	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
		time.Sleep(200 * time.Millisecond)
		w.WriteHeader(http.StatusOK)
	}))
	t.Cleanup(server.Close)

	observer := &fakeObserver{}
	client := NewClient(server.URL, testToken, 30*time.Millisecond, observer)
	_, err := client.GetUserByTelegramID(context.Background(), 1)
	if err == nil {
		t.Fatal("expected a timeout error")
	}

	var apiErr *APIError
	if errors.As(err, &apiErr) {
		t.Fatalf("timeout must not be APIError: %+v", apiErr)
	}
	if len(observer.requests) != 1 || observer.requests[0].status != "timeout" {
		t.Fatalf("observer requests = %+v", observer.requests)
	}
}

func TestGetDownloadsSendsHeadersAndDecodesCatalog(t *testing.T) {
	t.Parallel()

	observer := &fakeObserver{}
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			t.Errorf("method = %s, want GET", r.Method)
		}
		if r.URL.Path != "/api/internal/v1/telegram/downloads" {
			t.Errorf("path = %q", r.URL.Path)
		}
		if r.URL.Query().Get("telegramId") != "123" {
			t.Errorf("telegramId = %q", r.URL.Query().Get("telegramId"))
		}
		if r.Header.Get("X-Internal-Token") != testToken {
			t.Errorf("missing internal token header")
		}

		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{
			"enabled": true,
			"disabledMessage": "closed",
			"accessGateBlocked": true,
			"platforms": [
				{
					"platform": "windows",
					"notes": "smart screen",
					"artifacts": [
						{
							"variant": "setup_exe",
							"title": "Download Setup.exe",
							"version": "v1.2.2",
							"downloadUrl": "https://cdn.test/downloads/windows/setup_exe/setup.exe",
							"mirrorUrl": null,
							"fileName": "setup.exe",
							"sizeBytes": 123,
							"sha256": "abc"
						}
					]
				}
			]
		}`))
	}))
	t.Cleanup(server.Close)

	client := NewClient(server.URL, testToken, time.Second, observer)
	catalog, err := client.GetDownloads(context.Background(), 123)
	if err != nil {
		t.Fatalf("GetDownloads: %v", err)
	}
	if !catalog.Enabled || !catalog.AccessGateBlocked ||
		catalog.DisabledMessage != "closed" || len(catalog.Platforms) != 1 {
		t.Fatalf("unexpected catalog: %+v", catalog)
	}
	platform := catalog.Platforms[0]
	if platform.Platform != "windows" || platform.Notes != "smart screen" || len(platform.Artifacts) != 1 {
		t.Fatalf("unexpected platform: %+v", platform)
	}
	artifact := platform.Artifacts[0]
	if artifact.DownloadURL != "https://cdn.test/downloads/windows/setup_exe/setup.exe" ||
		artifact.MirrorURL != nil || artifact.SizeBytes == nil || *artifact.SizeBytes != 123 {
		t.Fatalf("unexpected artifact: %+v", artifact)
	}
	if len(observer.requests) != 1 || observer.requests[0] != (observedRequest{"get_downloads", "200"}) {
		t.Fatalf("observer requests = %+v", observer.requests)
	}
}

func TestGetCaptchaSettings_DecodesRuntimeConfig(t *testing.T) {
	t.Parallel()

	observer := &fakeObserver{}
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			t.Errorf("method = %s, want GET", r.Method)
		}
		if r.URL.Path != "/api/internal/v1/telegram/captcha/settings" {
			t.Errorf("path = %q", r.URL.Path)
		}
		if r.Header.Get("X-Internal-Token") != testToken {
			t.Errorf("missing internal token header")
		}
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{
			"enabled": true,
			"protectedChatIds": [-1002472898790, -1002319978148],
			"timeoutSec": 120,
			"maxAttempts": 3,
			"optionsCount": 4
		}`))
	}))
	t.Cleanup(server.Close)

	client := NewClient(server.URL, testToken, time.Second, observer)
	settings, err := client.GetCaptchaSettings(context.Background())
	if err != nil {
		t.Fatalf("GetCaptchaSettings: %v", err)
	}
	if settings == nil || !settings.Enabled ||
		len(settings.ProtectedChatIDs) != 2 ||
		settings.ProtectedChatIDs[0] != -1002472898790 ||
		settings.ProtectedChatIDs[1] != -1002319978148 ||
		settings.TimeoutSec != 120 ||
		settings.MaxAttempts != 3 ||
		settings.OptionsCount != 4 {
		t.Fatalf("unexpected captcha settings: %+v", settings)
	}
	if len(observer.requests) != 1 ||
		observer.requests[0] != (observedRequest{"get_captcha_settings", "200"}) {
		t.Fatalf("observer requests = %+v", observer.requests)
	}
}

func TestGetAdminDownloadsAndToggle(t *testing.T) {
	t.Parallel()

	observer := &fakeObserver{}
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		switch {
		case r.Method == http.MethodGet && r.URL.Path == "/api/internal/v1/telegram/admin/downloads":
			if r.URL.Query().Get("actorTelegramId") != "123456" {
				t.Errorf("actorTelegramId = %q", r.URL.Query().Get("actorTelegramId"))
			}
			_, _ = w.Write([]byte(`{"enabled":false,"disabledMessage":"closed","activePlatformsCount":2}`))
		case r.Method == http.MethodPost && r.URL.Path == "/api/internal/v1/telegram/admin/downloads/toggle":
			var request ToggleDownloadsRequest
			if err := json.NewDecoder(r.Body).Decode(&request); err != nil {
				t.Errorf("decode toggle request: %v", err)
			}
			if request.ActorTelegramID != 123456 || request.Enabled {
				t.Errorf("unexpected toggle request: %+v", request)
			}
			_, _ = w.Write([]byte(`{"enabled":false,"disabledMessage":"closed"}`))
		default:
			t.Errorf("unexpected request %s %s", r.Method, r.URL.Path)
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	t.Cleanup(server.Close)

	client := NewClient(server.URL, testToken, time.Second, observer)
	status, err := client.GetAdminDownloads(context.Background(), 123456)
	if err != nil {
		t.Fatalf("GetAdminDownloads: %v", err)
	}
	if status.Enabled || status.ActivePlatformsCount != 2 || status.DisabledMessage != "closed" {
		t.Fatalf("unexpected status: %+v", status)
	}

	toggle, err := client.ToggleDownloads(context.Background(), 123456, false, "")
	if err != nil {
		t.Fatalf("ToggleDownloads: %v", err)
	}
	if toggle.Enabled || toggle.DisabledMessage != "closed" {
		t.Fatalf("unexpected toggle response: %+v", toggle)
	}
	if len(observer.requests) != 2 ||
		observer.requests[0] != (observedRequest{"get_admin_downloads", "200"}) ||
		observer.requests[1] != (observedRequest{"toggle_downloads", "200"}) {
		t.Fatalf("observer requests = %+v", observer.requests)
	}
}

func TestErrorBodyIsTruncated(t *testing.T) {
	t.Parallel()

	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
		w.WriteHeader(http.StatusInternalServerError)
		_, _ = w.Write([]byte(strings.Repeat("x", maxErrorBody+100)))
	}))
	t.Cleanup(server.Close)

	client := NewClient(server.URL, testToken, time.Second, nil)
	_, err := client.IssueCode(context.Background(), IssueCodeRequest{LinkToken: "x", TelegramID: 1})

	var apiErr *APIError
	if !errors.As(err, &apiErr) {
		t.Fatalf("unexpected error: %v", err)
	}
	if len(apiErr.Message) != maxErrorBody {
		t.Fatalf("message length = %d, want %d", len(apiErr.Message), maxErrorBody)
	}
}

func TestSupportEndpointsAndMetrics(t *testing.T) {
	t.Parallel()

	observer := &fakeObserver{}
	requests := []string{}
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		requests = append(requests, r.Method+" "+r.URL.RequestURI())
		if r.Header.Get("X-Internal-Token") != testToken {
			t.Errorf("missing internal token")
		}
		w.Header().Set("Content-Type", "application/json")
		switch {
		case r.URL.Path == "/api/internal/v1/telegram/support/status":
			_, _ = w.Write([]byte(`{"supportEnabled":true,"openTicketId":42,"cooldownSecondsLeft":0}`))
		case r.Method == http.MethodPost && r.URL.Path == "/api/internal/v1/telegram/support/tickets":
			_, _ = w.Write([]byte(`{"ticketId":42,"status":"open","createdAt":"2026-12-16T15:10:00Z","user":{"linked":true,"userId":7,"username":"steve","realName":"Steve","role":"user","playTime":10,"isBanned":false,"banReason":null,"banExpiresAt":null}}`))
		case r.Method == http.MethodPatch && r.URL.Path == "/api/internal/v1/telegram/support/tickets/42/group-message":
			_, _ = w.Write([]byte(`{"ticketId":42,"groupChatId":-100123,"groupMessageId":77}`))
		case r.Method == http.MethodPost && r.URL.Path == "/api/internal/v1/telegram/support/tickets/42/user-message":
			_, _ = w.Write([]byte(`{"ticketId":42,"status":"open","consecutiveUserMessages":2,"messageId":5,"groupChatId":-100123,"groupMessageId":77,"updatedAt":"2026-12-16T15:11:00Z"}`))
		case r.Method == http.MethodGet && r.URL.Path == "/api/internal/v1/telegram/support/tickets/42":
			if r.URL.Query().Get("actorTelegramId") != "900" {
				t.Errorf("actorTelegramId = %q", r.URL.Query().Get("actorTelegramId"))
			}
			_, _ = w.Write([]byte(`{"id":42,"telegramId":123,"telegramUsername":"steve_tg","status":"open","groupChatId":-100123,"groupMessageId":77,"lastAdminName":null,"consecutiveUserMessages":1,"createdAt":"2026-12-16T15:10:00Z","updatedAt":"2026-12-16T15:10:00Z","closedAt":null,"user":{"linked":false},"messages":[{"id":1,"senderRole":"user","senderName":"steve_tg","messageText":"help me","hasAttachment":false,"delivered":true,"createdAt":"2026-12-16T15:10:00Z"}]}`))
		case r.Method == http.MethodPost && r.URL.Path == "/api/internal/v1/telegram/support/tickets/42/admin-reply":
			_, _ = w.Write([]byte(`{"ticketId":42,"messageId":701,"status":"answered","delivered":true,"userTelegramId":123,"groupChatId":-100123,"groupMessageId":77,"lastAdminName":"admin","updatedAt":"2026-12-16T15:12:00Z"}`))
		case r.Method == http.MethodPost && r.URL.Path == "/api/internal/v1/telegram/support/tickets/42/close":
			_, _ = w.Write([]byte(`{"ticketId":42,"status":"closed","closedAt":"2026-12-16T15:13:00Z","userTelegramId":123,"groupChatId":-100123,"groupMessageId":77,"lastAdminName":"admin"}`))
		case r.Method == http.MethodPatch && r.URL.Path == "/api/internal/v1/telegram/support/tickets/42/messages/701/delivery":
			_, _ = w.Write([]byte(`{"ticketId":42,"messageId":701,"delivered":false}`))
		default:
			t.Errorf("unexpected request: %s %s", r.Method, r.URL.RequestURI())
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	t.Cleanup(server.Close)

	client := NewClient(server.URL, testToken, time.Second, observer)
	status, err := client.GetSupportStatus(context.Background(), 123)
	if err != nil || !status.SupportEnabled || status.OpenTicketID == nil || *status.OpenTicketID != 42 {
		t.Fatalf("GetSupportStatus = %+v err=%v", status, err)
	}
	created, err := client.CreateSupportTicket(context.Background(), CreateSupportTicketRequest{
		TelegramID: 123, TelegramUsername: "steve_tg", MessageText: "help me",
	})
	if err != nil || created.TicketID != 42 || !created.User.Linked || created.User.PlayTime != 10 {
		t.Fatalf("CreateSupportTicket = %+v err=%v", created, err)
	}
	if _, err := client.SetSupportGroupMessage(context.Background(), 42, -100123, 77); err != nil {
		t.Fatalf("SetSupportGroupMessage: %v", err)
	}
	if _, err := client.AppendSupportUserMessage(context.Background(), 42, AppendSupportUserMessageRequest{
		TelegramID: 123, MessageText: "more info",
	}); err != nil {
		t.Fatalf("AppendSupportUserMessage: %v", err)
	}
	ticket, err := client.GetSupportTicket(context.Background(), 42, 900)
	if err != nil || ticket.ID != 42 || len(ticket.Messages) != 1 || ticket.Messages[0].MessageText != "help me" {
		t.Fatalf("GetSupportTicket = %+v err=%v", ticket, err)
	}
	if _, err := client.AddSupportAdminReply(context.Background(), 42, AdminReplySupportTicketRequest{
		ActorTelegramID: 900, MessageText: "try this",
	}); err != nil {
		t.Fatalf("AddSupportAdminReply: %v", err)
	}
	if _, err := client.CloseSupportTicket(context.Background(), 42, 900); err != nil {
		t.Fatalf("CloseSupportTicket: %v", err)
	}
	if _, err := client.MarkSupportReplyDelivered(context.Background(), 42, 701, 900, false); err != nil {
		t.Fatalf("MarkSupportReplyDelivered: %v", err)
	}

	if len(requests) != 8 {
		t.Fatalf("requests = %d: %v", len(requests), requests)
	}
	if len(observer.requests) != 8 {
		t.Fatalf("observed requests = %+v", observer.requests)
	}
	for _, want := range []string{"support_status", "support_create_ticket", "support_set_group_message",
		"support_append_user_message", "support_get_ticket", "support_admin_reply",
		"support_close_ticket", "support_mark_delivery"} {
		found := false
		for _, observed := range observer.requests {
			if observed.endpoint == want && observed.status == "200" {
				found = true
			}
		}
		if !found {
			t.Fatalf("endpoint %q not observed: %+v", want, observer.requests)
		}
	}
}

func TestServersUnlinkAndExtendedProfile(t *testing.T) {
	t.Parallel()

	observer := &fakeObserver{}
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("X-Internal-Token") != testToken {
			t.Errorf("missing internal token")
		}
		w.Header().Set("Content-Type", "application/json")
		switch {
		case r.Method == http.MethodGet && r.URL.Path == "/api/internal/v1/telegram/servers":
			_, _ = w.Write([]byte(`{"servers":[{"serverId":1,"serverName":"Main","gameVersion":"1.21.1","loaderType":"neoforge","isOnline":true,"playersOnline":14,"playersMax":50,"latencyMs":38,"uptimeSeconds":273600,"lastCheckedAt":1796400000}]}`))
		case r.Method == http.MethodPost && r.URL.Path == "/api/internal/v1/telegram/users/123/unlink":
			_, _ = w.Write([]byte(`{"success":true,"username":"steve","realName":"Steve","verificationRequired":true}`))
		case r.Method == http.MethodGet && r.URL.Path == "/api/internal/v1/telegram/users/123":
			_, _ = w.Write([]byte(`{"userId":42,"username":"steve","realName":"Steve","uuid":"x","role":"user","registeredAt":1793556600,"lastLoginAt":1797367320,"isBanned":false,"banReason":null,"banExpiresAt":null,"totalBansCount":2,"telegramLinkedAt":"2026-12-03T13:20:00Z","verificationRequired":true,"statistics":{"playTime":10,"murders":2,"deaths":3}}`))
		default:
			t.Errorf("unexpected request %s %s", r.Method, r.URL.Path)
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	t.Cleanup(server.Close)

	client := NewClient(server.URL, testToken, time.Second, observer)
	servers, err := client.GetServers(context.Background())
	if err != nil || len(servers.Servers) != 1 {
		t.Fatalf("GetServers = %+v err=%v", servers, err)
	}
	info := servers.Servers[0]
	if info.ServerID != 1 || info.ServerName != "Main" || !info.IsOnline ||
		info.PlayersOnline == nil || *info.PlayersOnline != 14 ||
		info.UptimeSeconds == nil || *info.UptimeSeconds != 273600 ||
		info.LastCheckedAt == nil || *info.LastCheckedAt != 1796400000 {
		t.Fatalf("unexpected server info: %+v", info)
	}
	unlink, err := client.UnlinkUser(context.Background(), 123)
	if err != nil || !unlink.Success || unlink.Username != "steve" || !unlink.VerificationRequired {
		t.Fatalf("UnlinkUser = %+v err=%v", unlink, err)
	}
	profile, err := client.GetUserByTelegramID(context.Background(), 123)
	if err != nil || profile.RegisteredAt == nil || *profile.RegisteredAt != 1793556600 ||
		profile.LastLoginAt == nil || *profile.LastLoginAt != 1797367320 ||
		profile.TotalBansCount != 2 || !profile.VerificationRequired {
		t.Fatalf("profile = %+v err=%v", profile, err)
	}
	for _, endpoint := range []string{"get_servers", "unlink_user", "get_user"} {
		found := false
		for _, req := range observer.requests {
			if req.endpoint == endpoint && req.status == "200" {
				found = true
			}
		}
		if !found {
			t.Fatalf("endpoint %q missing from %+v", endpoint, observer.requests)
		}
	}
}

func TestTelegramCommandAccessEndpoint(t *testing.T) {
	t.Parallel()

	observer := &fakeObserver{}
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("X-Internal-Token") != testToken {
			t.Errorf("missing internal token")
		}
		if r.Method != http.MethodGet ||
			r.URL.Path != "/api/internal/v1/telegram/commands/access" ||
			r.URL.Query().Get("telegramId") != "123" {
			t.Errorf("unexpected request %s %s", r.Method, r.URL.String())
			w.WriteHeader(http.StatusNotFound)
			return
		}
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"role":"moderator","disabledCommands":["download","support"]}`))
	}))
	t.Cleanup(server.Close)

	client := NewClient(server.URL, testToken, time.Second, observer)
	access, err := client.GetTelegramCommandAccess(context.Background(), 123)
	if err != nil {
		t.Fatalf("GetTelegramCommandAccess: %v", err)
	}
	if access.Role != "moderator" || len(access.DisabledCommands) != 2 ||
		access.DisabledCommands[0] != "download" || access.DisabledCommands[1] != "support" {
		t.Fatalf("unexpected command access: %+v", access)
	}
	if len(observer.requests) != 1 || observer.requests[0].endpoint != "get_command_access" ||
		observer.requests[0].status != "200" {
		t.Fatalf("observer requests = %+v", observer.requests)
	}
}

func TestNotificationEndpointsAndMetrics(t *testing.T) {
	t.Parallel()

	observer := &fakeObserver{}
	var sawLease, sawAck, sawPatch bool
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("X-Internal-Token") != testToken {
			t.Errorf("missing internal token")
		}
		w.Header().Set("Content-Type", "application/json")
		switch {
		case r.Method == http.MethodPost && r.URL.Path == "/api/internal/v1/telegram/notifications/lease":
			sawLease = true
			var request LeaseNotificationsRequest
			if err := json.NewDecoder(r.Body).Decode(&request); err != nil {
				t.Errorf("decode lease request: %v", err)
			}
			if request.Limit != 20 || request.LeaseSeconds != 60 {
				t.Errorf("lease request = %+v", request)
			}
			_, _ = w.Write([]byte(`{"items":[{"id":1042,"chatId":-100500,"eventType":"auth.login_new_ip","payload":{"username":"steve","ip":"203.0.113.42"},"attempts":0,"createdAt":"2026-12-16T14:05:00Z"}]}`))
		case r.Method == http.MethodPost && r.URL.Path == "/api/internal/v1/telegram/notifications/ack":
			sawAck = true
			var request AckNotificationsRequest
			if err := json.NewDecoder(r.Body).Decode(&request); err != nil {
				t.Errorf("decode ack request: %v", err)
			}
			if len(request.Results) != 2 || request.Results[0].Outcome != "sent" ||
				request.Results[1].Outcome != "retry" || request.Results[1].RetryAfterSeconds != 30 {
				t.Errorf("ack request = %+v", request)
			}
			_, _ = w.Write([]byte(`{"processed":2}`))
		case r.Method == http.MethodGet && r.URL.Path == "/api/internal/v1/telegram/users/777/notifications":
			_, _ = w.Write([]byte(`{"username":"steve","realName":"Steve","loginNewIp":true,"passwordChanged":false,"banEvents":true,"isBotBlocked":false}`))
		case r.Method == http.MethodPatch && r.URL.Path == "/api/internal/v1/telegram/users/777/notifications":
			sawPatch = true
			var request map[string]any
			if err := json.NewDecoder(r.Body).Decode(&request); err != nil {
				t.Errorf("decode prefs request: %v", err)
			}
			if request["loginNewIp"] != false || len(request) != 1 {
				t.Errorf("prefs request = %+v", request)
			}
			_, _ = w.Write([]byte(`{"username":"steve","realName":"Steve","loginNewIp":false,"passwordChanged":false,"banEvents":true,"isBotBlocked":false}`))
		default:
			t.Errorf("unexpected request %s %s", r.Method, r.URL.Path)
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	t.Cleanup(server.Close)

	client := NewClient(server.URL, testToken, time.Second, observer)
	leased, err := client.LeaseNotifications(context.Background(), 20, 60)
	if err != nil || len(leased.Items) != 1 {
		t.Fatalf("LeaseNotifications = %+v err=%v", leased, err)
	}
	item := leased.Items[0]
	if item.ID != 1042 || item.ChatID != -100500 || item.EventType != "auth.login_new_ip" ||
		len(item.Payload) == 0 || item.CreatedAt.IsZero() {
		t.Fatalf("unexpected notification item: %+v", item)
	}

	ack, err := client.AckNotifications(context.Background(), []NotificationAckResult{
		{ID: 1042, Outcome: "sent"},
		{ID: 1043, Outcome: "retry", RetryAfterSeconds: 30, Error: "telegram_429"},
	})
	if err != nil || ack.Processed != 2 {
		t.Fatalf("AckNotifications = %+v err=%v", ack, err)
	}

	prefs, err := client.GetNotificationPrefs(context.Background(), 777)
	if err != nil || prefs.Username != "steve" || !prefs.LoginNewIP || prefs.PasswordChanged {
		t.Fatalf("GetNotificationPrefs = %+v err=%v", prefs, err)
	}
	flag := false
	updated, err := client.UpdateNotificationPrefs(context.Background(), 777, UpdateNotificationPrefsRequest{LoginNewIP: &flag})
	if err != nil || updated.LoginNewIP {
		t.Fatalf("UpdateNotificationPrefs = %+v err=%v", updated, err)
	}
	if !sawLease || !sawAck || !sawPatch {
		t.Fatalf("missing requests: lease=%v ack=%v patch=%v", sawLease, sawAck, sawPatch)
	}

	for _, endpoint := range []string{
		"lease_notifications", "ack_notifications", "get_notification_prefs", "update_notification_prefs",
	} {
		found := false
		for _, req := range observer.requests {
			if req.endpoint == endpoint && req.status == "200" {
				found = true
			}
		}
		if !found {
			t.Fatalf("endpoint %q missing from %+v", endpoint, observer.requests)
		}
	}
}
