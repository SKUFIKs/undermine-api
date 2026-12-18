package notifications

import (
	"context"
	"net/http"
	"net/http/httptest"
	"testing"

	"github.com/go-telegram/bot"
)

func TestTelegramSender_MapsTelegramErrors(t *testing.T) {
	t.Parallel()

	tests := []struct {
		name           string
		response       string
		wantOutcome    string
		wantRetryAfter int
		wantError      string
	}{
		{
			"ok",
			`{"ok":true,"result":{"message_id":1,"date":0,"chat":{"id":1,"type":"private"},"text":"hi"}}`,
			"sent", 0, "",
		},
		{
			"429",
			`{"ok":false,"error_code":429,"description":"Too Many Requests","parameters":{"retry_after":7}}`,
			"retry", 7, "telegram_429",
		},
		{
			"403 blocked",
			`{"ok":false,"error_code":403,"description":"Forbidden: bot was blocked by the user"}`,
			"blocked", 0, "bot_blocked_by_user",
		},
		{
			"400 bad request",
			`{"ok":false,"error_code":400,"description":"Bad Request: chat not found"}`,
			"failed", 0, "telegram_400",
		},
		{
			"500 server error",
			`{"ok":false,"error_code":500,"description":"Internal Server Error"}`,
			"retry", 0, "telegram_network",
		},
	}

	for _, test := range tests {
		test := test
		t.Run(test.name, func(t *testing.T) {
			t.Parallel()
			server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				if r.URL.Path != "/bot123:test/sendMessage" {
					t.Errorf("unexpected path %s", r.URL.Path)
				}
				w.Header().Set("Content-Type", "application/json")
				_, _ = w.Write([]byte(test.response))
			}))
			defer server.Close()

			sender, err := NewTelegramSender("123:test", bot.WithServerURL(server.URL))
			if err != nil {
				t.Fatalf("NewTelegramSender: %v", err)
			}
			outcome := sender.Send(context.Background(), 42, 0, "hello", nil)
			if outcome.Outcome != test.wantOutcome ||
				outcome.RetryAfterSeconds != test.wantRetryAfter ||
				outcome.ErrorCode != test.wantError {
				t.Fatalf("outcome = %+v, want outcome=%q retry=%d error=%q",
					outcome, test.wantOutcome, test.wantRetryAfter, test.wantError)
			}
		})
	}
}
