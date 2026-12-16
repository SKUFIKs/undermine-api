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
				"statistics":{"playTime":10,"murders":2,"deaths":3}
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
		if profile.Statistics.PlayTime != 10 || profile.Statistics.Murders != 2 {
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
		if r.Header.Get("X-Internal-Token") != testToken {
			t.Errorf("missing internal token header")
		}

		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{
			"enabled": true,
			"disabledMessage": "closed",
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
	catalog, err := client.GetDownloads(context.Background())
	if err != nil {
		t.Fatalf("GetDownloads: %v", err)
	}
	if !catalog.Enabled || catalog.DisabledMessage != "closed" || len(catalog.Platforms) != 1 {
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
