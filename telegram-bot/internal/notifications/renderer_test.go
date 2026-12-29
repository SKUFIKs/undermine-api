package notifications

import (
	"encoding/json"
	"errors"
	"strings"
	"testing"
	"unicode/utf8"
)

func TestRenderer_AllTemplatesEscapeFields(t *testing.T) {
	t.Parallel()

	xss := "<script>alert(1)</script> & <b>"
	tests := []struct {
		eventType string
		payload   string
		want      []string
		notWant   []string
	}{
		{
			"auth.login_new_ip",
			`{"username":"steve","realName":"` + xss + `","ip":"203.0.113.42","occurredAt":1797429900}`,
			[]string{"Вход с нового IP-адреса", "203.0.113.42", "16.12.2026 14:05 UTC", "&lt;script&gt;"},
			nil,
		},
		{
			"auth.password_changed",
			`{"username":"steve","realName":"Steve","initiatedBy":"admin","occurredAt":1797429900}`,
			[]string{"Пароль изменён", "администратором", "Steve"},
			nil,
		},
		{
			"account.banned",
			`{"username":"steve","realName":"Steve","reason":"` + xss + `","expiresAt":1798036200,"occurredAt":1797429900}`,
			[]string{"Ваш аккаунт заблокирован", "Причина:", "Срок: до", "&lt;script&gt;"},
			nil,
		},
		{
			"account.unbanned",
			`{"username":"steve","realName":"Steve","occurredAt":1797429900}`,
			[]string{"Блокировка снята", "Аккаунт:", "Steve"},
			nil,
		},
		{
			"server.down",
			`{"serverId":1,"serverName":"` + xss + `","address":"127.0.0.1:25565","lastSuccessAt":1797429800,"occurredAt":1797429900}`,
			[]string{"Сервер", "недоступен", "127.0.0.1:25565", "Последний ответ:", "&lt;script&gt;"},
			nil,
		},
		{
			"server.up",
			`{"serverId":1,"serverName":"Main","downtimeSeconds":120,"latencyMs":42,"occurredAt":1797429900}`,
			[]string{"восстановлен", "2 мин", "42 мс"},
			nil,
		},
		{
			"server.low_tps",
			`{"serverId":1,"serverName":"Main","tps":10.5,"mspt":80.2,"playersOnline":14,"occurredAt":1797429900}`,
			[]string{"Низкий TPS", "10.5", "80.2", "Игроков онлайн: 14"},
			nil,
		},
		{
			"build.completed",
			`{"buildId":48,"name":"` + xss + `","mcVersion":"1.21.1","loaderType":"neoforge","loaderVersion":"21.1.0","totalFiles":128,"durationSeconds":3600,"occurredAt":1797429900}`,
			[]string{"Сборка #48 завершена", "1.21.1", "neoforge 21.1.0", "Файлов: 128", "&lt;script&gt;"},
			nil,
		},
		{
			"build.failed",
			`{"buildId":48,"name":"Tech Pack","mcVersion":"1.21.1","loaderType":"neoforge","loaderVersion":null,"attempts":3,"error":"` + xss + `","occurredAt":1797429900}`,
			[]string{"Ошибка сборки #48", "Попыток: 3", "Причина:", "&lt;script&gt;"},
			nil,
		},
		{
			"report.created",
			`{"reportId":112,"kind":"minecraft","title":"` + xss + `","username":"steve","deviceId":"device-1","minecraftVersion":"1.21.1","loader":"neoforge","os":"Windows 11","occurredAt":1797429900}`,
			[]string{"Краш-репорт #112", "minecraft", "steve", "1.21.1", "Windows 11", "&lt;script&gt;"},
			nil,
		},
		{
			"report.status_changed",
			`{"reportId":112,"title":"` + xss + `","previousStatus":"new","status":"investigating","occurredAt":1797429900}`,
			[]string{"Обращение по краш-репорту #112", "обновлено", "&lt;script&gt;"},
			[]string{"Статус", "В работе", "Новый"},
		},
		{
			"report.reply",
			`{"reportId":112,"title":"` + xss + `","status":"resolved","reply":"` + xss + `","occurredAt":1797429900}`,
			[]string{"Ответ по краш-репорту #112", "&lt;script&gt;", "16.12.2026 14:05 UTC"},
			[]string{"Статус", "Решён"},
		},
	}

	for _, test := range tests {
		test := test
		t.Run(test.eventType, func(t *testing.T) {
			t.Parallel()
			text, err := (HTMLRenderer{}).Render(test.eventType, json.RawMessage(test.payload))
			if err != nil {
				t.Fatalf("Render: %v", err)
			}
			if strings.Contains(text.Text, "<script>") || strings.Contains(text.Text, "<b>alert") {
				t.Fatalf("raw HTML leaked into message: %s", text.Text)
			}
			for _, want := range test.want {
				if !strings.Contains(text.Text, want) {
					t.Fatalf("message missing %q: %s", want, text.Text)
				}
			}
			for _, forbidden := range test.notWant {
				if strings.Contains(text.Text, forbidden) {
					t.Fatalf("message must hide %q: %s", forbidden, text.Text)
				}
			}
		})
	}
}

func TestRenderer_TruncatesLongFieldsAndRejectsUnknownOrMalformed(t *testing.T) {
	t.Parallel()

	longReason := strings.Repeat("<", 5000)
	payload, _ := json.Marshal(map[string]any{
		"username": "steve", "realName": "Steve", "reason": longReason, "occurredAt": 1797429900,
	})
	text, err := (HTMLRenderer{}).Render("account.banned", payload)
	if err != nil {
		t.Fatalf("Render: %v", err)
	}
	if utf8.RuneCountInString(text.Text) > maxTelegramMessageRunes {
		t.Fatalf("message exceeds Telegram limit: %d", utf8.RuneCountInString(text.Text))
	}
	if strings.Count(text.Text, "&lt;") > 301 {
		t.Fatalf("reason was not truncated before escaping: %d entities", strings.Count(text.Text, "&lt;"))
	}

	longReply, _ := json.Marshal(map[string]any{
		"reportId":   112,
		"title":      "Crash",
		"status":     "resolved",
		"reply":      longReason,
		"occurredAt": 1797429900,
	})
	replyText, err := (HTMLRenderer{}).Render("report.reply", longReply)
	if err != nil {
		t.Fatalf("Render report.reply: %v", err)
	}
	if utf8.RuneCountInString(replyText.Text) > maxTelegramMessageRunes {
		t.Fatalf("reply message exceeds Telegram limit: %d", utf8.RuneCountInString(replyText.Text))
	}
	if strings.Count(replyText.Text, "&lt;") > 2001 {
		t.Fatalf("reply was not truncated before escaping: %d entities", strings.Count(replyText.Text, "&lt;"))
	}

	if _, err := (HTMLRenderer{}).Render("unknown.event", json.RawMessage(`{}`)); !errors.Is(err, ErrUnknownEventType) {
		t.Fatalf("unknown event error = %v, want ErrUnknownEventType", err)
	}
	if _, err := (HTMLRenderer{}).Render("server.down", json.RawMessage(`{bad`)); err == nil {
		t.Fatal("malformed payload must fail")
	}
}
