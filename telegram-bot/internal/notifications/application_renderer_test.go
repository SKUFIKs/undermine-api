package notifications

import (
	"context"
	"encoding/json"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
	"unicode/utf8"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

func TestApplicationRendererTemplatesEscapingAndApprovedKeyboard(t *testing.T) {
	t.Parallel()

	const xss = "<script>alert(1)</script>"
	t.Run("submitted", func(t *testing.T) {
		t.Parallel()
		rendered, err := (HTMLRenderer{}).Render(
			"application.submitted",
			json.RawMessage(`{
				"applicationId":77,"campaignId":7,"campaignTitle":"Beta `+xss+`",
				"telegramId":123,"telegramUsername":"player","username":"steve"
			}`),
		)
		if err != nil {
			t.Fatalf("Render: %v", err)
		}
		if !strings.Contains(rendered.Text, "Новая заявка #77") ||
			!strings.Contains(rendered.Text, "&lt;script&gt;") ||
			rendered.ReplyMarkup != nil {
			t.Fatalf("unexpected submitted render: %+v", rendered)
		}
		if strings.Contains(rendered.Text, "<script>") {
			t.Fatalf("raw HTML leaked: %s", rendered.Text)
		}
	})

	t.Run("approved with grant keyboard", func(t *testing.T) {
		t.Parallel()
		rendered, err := (HTMLRenderer{}).Render(
			"application.approved",
			json.RawMessage(`{
				"applicationId":77,"campaignId":7,"campaignTitle":"`+xss+`",
				"grantsAccess":true,"approvedMessage":"Welcome `+xss+`"
			}`),
		)
		if err != nil {
			t.Fatalf("Render: %v", err)
		}
		if !strings.Contains(rendered.Text, "Заявка #77 одобрена") ||
			!strings.Contains(rendered.Text, "&lt;script&gt;") ||
			!strings.Contains(rendered.Text, "Доступ к проекту открыт") {
			t.Fatalf("unexpected approved render: %+v", rendered)
		}
		if rendered.ReplyMarkup == nil ||
			len(rendered.ReplyMarkup.InlineKeyboard) != 1 ||
			rendered.ReplyMarkup.InlineKeyboard[0][0].Text != "Скачать клиент" ||
			rendered.ReplyMarkup.InlineKeyboard[0][0].CallbackData != "dl:open" {
			t.Fatalf("approved keyboard = %+v", rendered.ReplyMarkup)
		}
	})

	t.Run("approved without grant has no keyboard", func(t *testing.T) {
		t.Parallel()
		rendered, err := (HTMLRenderer{}).Render(
			"application.approved",
			json.RawMessage(`{"applicationId":77,"campaignId":7,"campaignTitle":"Beta","grantsAccess":false}`),
		)
		if err != nil {
			t.Fatalf("Render: %v", err)
		}
		if rendered.ReplyMarkup != nil {
			t.Fatalf("keyboard must be absent without grantsAccess: %+v", rendered.ReplyMarkup)
		}
	})

	t.Run("rejected", func(t *testing.T) {
		t.Parallel()
		rendered, err := (HTMLRenderer{}).Render(
			"application.rejected",
			json.RawMessage(`{
				"applicationId":77,"campaignId":7,"campaignTitle":"Beta",
				"rejectedMessage":"Reject `+xss+`","decisionComment":"Fix `+xss+`",
				"allowResubmit":true,"resubmitCooldownHours":12
			}`),
		)
		if err != nil {
			t.Fatalf("Render: %v", err)
		}
		for _, want := range []string{
			"Заявка #77 отклонена", "&lt;script&gt;", "12 ч",
		} {
			if !strings.Contains(rendered.Text, want) {
				t.Fatalf("rejected text missing %q: %s", want, rendered.Text)
			}
		}
		if strings.Contains(rendered.Text, "<script>") {
			t.Fatalf("raw HTML leaked: %s", rendered.Text)
		}
	})
}

func TestApplicationRendererTruncatesToTelegramLimit(t *testing.T) {
	t.Parallel()
	long := strings.Repeat("<", 10000)
	payload, _ := json.Marshal(map[string]any{
		"applicationId":   77,
		"campaignId":      7,
		"campaignTitle":   long,
		"approvedMessage": long,
		"grantsAccess":    true,
	})
	rendered, err := (HTMLRenderer{}).Render("application.approved", payload)
	if err != nil {
		t.Fatalf("Render: %v", err)
	}
	if utf8.RuneCountInString(rendered.Text) > maxTelegramMessageRunes {
		t.Fatalf("message exceeds Telegram limit: %d", utf8.RuneCountInString(rendered.Text))
	}
}

func TestTelegramSenderIncludesReplyMarkup(t *testing.T) {
	t.Parallel()

	var body string
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		payload, _ := io.ReadAll(r.Body)
		body = string(payload)
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"ok":true,"result":{"message_id":1,"date":0,"chat":{"id":1,"type":"private"},"text":"hi"}}`))
	}))
	defer server.Close()

	sender, err := NewTelegramSender("123:test", bot.WithServerURL(server.URL))
	if err != nil {
		t.Fatalf("NewTelegramSender: %v", err)
	}
	markup := &models.InlineKeyboardMarkup{
		InlineKeyboard: [][]models.InlineKeyboardButton{{
			{Text: "Скачать клиент", CallbackData: "dl:open"},
		}},
	}
	outcome := sender.Send(context.Background(), 42, "hello", markup)
	if outcome.Outcome != "sent" {
		t.Fatalf("outcome = %+v", outcome)
	}
	if !strings.Contains(body, `"dl:open"`) || !strings.Contains(body, `"Скачать клиент"`) {
		t.Fatalf("reply markup missing from request: %s", body)
	}
}

func TestWorkerPassesApprovedReplyMarkup(t *testing.T) {
	t.Parallel()

	now := time.Now()
	apiClient := &fakeWorkerAPI{
		responses: []*api.LeaseNotificationsResponse{{
			Items: []api.NotificationItem{{
				ID: 1, ChatID: 123, EventType: "application.approved",
				Payload: json.RawMessage(`{
					"applicationId":77,"campaignId":7,"campaignTitle":"Beta",
					"grantsAccess":true,"approvedMessage":"Welcome"
				}`),
				CreatedAt: now,
			}},
		}},
	}
	sender := &fakeWorkerSender{}
	worker := NewWorker(
		apiClient,
		HTMLRenderer{},
		&fakeWorkerLimiter{},
		sender,
		nil,
		slog.New(slog.NewTextHandler(io.Discard, nil)),
		time.Second,
		20,
	)
	worker.processBatch(context.Background(), apiClient.responses[0].Items)
	if len(sender.markups) != 1 || sender.markups[0] == nil ||
		len(sender.markups[0].InlineKeyboard) != 1 ||
		sender.markups[0].InlineKeyboard[0][0].CallbackData != "dl:open" {
		t.Fatalf("worker markups = %+v", sender.markups)
	}
}
