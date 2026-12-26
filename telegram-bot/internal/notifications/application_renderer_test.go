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
		if !strings.Contains(rendered.Text, "Заявка одобрена") ||
			strings.Contains(rendered.Text, "#77") ||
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
			"Заявка отклонена", "&lt;script&gt;", "12 ч",
		} {
			if !strings.Contains(rendered.Text, want) {
				t.Fatalf("rejected text missing %q: %s", want, rendered.Text)
			}
		}
		if strings.Contains(rendered.Text, "#77") {
			t.Fatalf("rejected text must not expose application number: %s", rendered.Text)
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
	outcome := sender.Send(context.Background(), 42, 0, "hello", markup)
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

func TestCampaignAnnouncedRendererRendersThreadAndApplyButton(t *testing.T) {
	t.Parallel()

	const xss = "<script>alert(1)</script>"
	rendered, err := NewHTMLRenderer(nil, "@UnderMineBot").Render(
		"application.campaign_announced",
		json.RawMessage(`{
			"campaignId":7,"campaignSlug":"beta-wave","campaignTitle":"Beta `+xss+`",
			"messageText":"Открыт набор `+xss+`","threadId":42
		}`),
	)
	if err != nil {
		t.Fatalf("Render: %v", err)
	}
	if strings.Contains(rendered.Text, "<script>") || !strings.Contains(rendered.Text, "&lt;script&gt;") {
		t.Fatalf("unsafe announcement text: %s", rendered.Text)
	}
	if rendered.ThreadID != 42 {
		t.Fatalf("thread id = %d, want 42", rendered.ThreadID)
	}
	if rendered.ReplyMarkup == nil ||
		len(rendered.ReplyMarkup.InlineKeyboard) != 1 ||
		len(rendered.ReplyMarkup.InlineKeyboard[0]) != 1 {
		t.Fatalf("apply keyboard = %+v", rendered.ReplyMarkup)
	}
	button := rendered.ReplyMarkup.InlineKeyboard[0][0]
	if button.Text != "Подать заявку" ||
		button.URL != "https://t.me/UnderMineBot?start=apply_7" {
		t.Fatalf("apply button = %+v", button)
	}
}

func TestCampaignAnnouncedRendererTruncatesLongText(t *testing.T) {
	t.Parallel()

	long := strings.Repeat("<", 10000)
	payload, _ := json.Marshal(map[string]any{
		"campaignId": 7, "campaignSlug": "beta", "campaignTitle": long, "messageText": long,
	})
	rendered, err := NewHTMLRenderer(nil, "UnderMineBot").Render("application.campaign_announced", payload)
	if err != nil {
		t.Fatalf("Render: %v", err)
	}
	if utf8.RuneCountInString(rendered.Text) > maxTelegramMessageRunes {
		t.Fatalf("announcement exceeds Telegram limit: %d", utf8.RuneCountInString(rendered.Text))
	}
}

func TestCampaignAnnouncedRendererUsesSurveyTitleAndButton(t *testing.T) {
	t.Parallel()

	rendered, err := NewHTMLRenderer(nil, "@UnderMineBot").Render(
		"application.campaign_announced",
		json.RawMessage(`{
			"campaignId":9,"campaignSlug":"survey-season","campaignTitle":"Сезон",
			"campaignKind":"survey","messageText":"Расскажи, как прошёл сезон","threadId":7
		}`),
	)
	if err != nil {
		t.Fatalf("Render: %v", err)
	}
	if !strings.Contains(rendered.Text, "Опрос") {
		t.Fatalf("survey heading missing: %s", rendered.Text)
	}
	if rendered.ReplyMarkup == nil ||
		rendered.ReplyMarkup.InlineKeyboard[0][0].Text != "Пройти опрос" ||
		rendered.ReplyMarkup.InlineKeyboard[0][0].URL != "https://t.me/UnderMineBot?start=apply_9" {
		t.Fatalf("survey announcement keyboard = %+v", rendered.ReplyMarkup)
	}
}

func TestCampaignAnnouncedRendererKeepsDeepLinkPayloadWithinTelegramLimit(t *testing.T) {
	t.Parallel()

	longSlug := "podacha-zayavki-na-zakrytoe-testirovanie-sleduyuschego-sezona"
	rendered, err := NewHTMLRenderer(nil, "undermine_bot").Render(
		"application.campaign_announced",
		json.RawMessage(`{
			"campaignId":1,"campaignSlug":"`+longSlug+`","campaignTitle":"Набор",
			"campaignKind":"survey","messageText":"Открыт опрос"
		}`),
	)
	if err != nil {
		t.Fatalf("Render: %v", err)
	}
	button := rendered.ReplyMarkup.InlineKeyboard[0][0]
	const urlPrefix = "https://t.me/undermine_bot?start="
	if !strings.HasPrefix(button.URL, urlPrefix) {
		t.Fatalf("button URL = %q", button.URL)
	}
	payload := strings.TrimPrefix(button.URL, urlPrefix)
	if payload != "apply_1" || len(payload) > 64 {
		t.Fatalf("deep-link payload = %q", payload)
	}
}

func TestCampaignStartPayloadFallback(t *testing.T) {
	t.Parallel()

	if got := campaignStartPayload(0, "beta-wave"); got != "apply_beta-wave" {
		t.Fatalf("short slug payload = %q", got)
	}
	if got := campaignStartPayload(0, strings.Repeat("a", 59)); got != "" {
		t.Fatalf("oversized slug payload = %q", got)
	}
	if got := campaignStartPayload(0, "плохой"); got != "" {
		t.Fatalf("non-ascii slug payload = %q", got)
	}
}

func TestTelegramSenderIncludesMessageThreadID(t *testing.T) {
	t.Parallel()

	var body string
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		payload, _ := io.ReadAll(r.Body)
		body = string(payload)
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"ok":true,"result":{"message_id":1,"date":0,"chat":{"id":1,"type":"supergroup"},"text":"hi"}}`))
	}))
	defer server.Close()

	sender, err := NewTelegramSender("123:test", bot.WithServerURL(server.URL))
	if err != nil {
		t.Fatalf("NewTelegramSender: %v", err)
	}
	outcome := sender.Send(context.Background(), -100500, 42, "hello", nil)
	if outcome.Outcome != "sent" {
		t.Fatalf("outcome = %+v", outcome)
	}
	if !strings.Contains(body, "message_thread_id") || !strings.Contains(body, "42") {
		t.Fatalf("message_thread_id missing from request: %s", body)
	}
}

func TestWorkerPassesCampaignAnnouncementThreadID(t *testing.T) {
	t.Parallel()

	now := time.Now()
	apiClient := &fakeWorkerAPI{
		responses: []*api.LeaseNotificationsResponse{{
			Items: []api.NotificationItem{{
				ID: 1, ChatID: -100500, EventType: "application.campaign_announced",
				Payload: json.RawMessage(`{
					"campaignId":7,"campaignSlug":"beta","campaignTitle":"Beta",
					"messageText":"Открыт набор","threadId":42
				}`),
				CreatedAt: now,
			}},
		}},
	}
	sender := &fakeWorkerSender{}
	worker := NewWorker(
		apiClient,
		NewHTMLRenderer(nil, "UnderMineBot"),
		&fakeWorkerLimiter{},
		sender,
		nil,
		slog.New(slog.NewTextHandler(io.Discard, nil)),
		time.Second,
		20,
	)
	worker.processBatch(context.Background(), apiClient.responses[0].Items)
	if len(sender.threads) != 1 || sender.threads[0] != 42 {
		t.Fatalf("worker thread ids = %+v, want [42]", sender.threads)
	}
}
