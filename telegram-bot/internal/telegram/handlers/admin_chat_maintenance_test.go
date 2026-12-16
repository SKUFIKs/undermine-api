package handlers

import (
	"context"
	"strings"
	"testing"
	"unicode/utf8"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

func TestChatCommandEmptyDisabledAndServerPicker(t *testing.T) {
	t.Parallel()

	ctx := context.Background()

	t.Run("disabled chat stub", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
		apiClient.adminChatResponse = &api.AdminChatResponse{
			Enabled: false,
			Servers: []api.AdminChatServer{{ServerID: 7, ServerName: "Main"}},
		}

		handler.Chat(ctx, nil, updateWithText("/chat"))

		message := latestSent(t, messenger)
		if message.text != "Сообщений в чате пока нет." ||
			!hasCallbackButton(message.keyboard, "В админ-меню", "adm:menu") {
			t.Fatalf("disabled chat screen = %+v", message)
		}
		if apiClient.adminChatCalls != 1 || len(observer.events) != 1 ||
			observer.events[0] != (observedCommand{"chat", "success"}) {
			t.Fatalf("calls=%d events=%+v", apiClient.adminChatCalls, observer.events)
		}
		requireAdminEvent(t, observer, "chat_view", "success")
	})

	t.Run("enabled but empty", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
		apiClient.adminChatResponse = &api.AdminChatResponse{
			Enabled: true,
			Servers: []api.AdminChatServer{{ServerID: 7, ServerName: "Main"}},
			Page:    1, PageSize: 15,
		}

		handler.Chat(ctx, nil, updateWithText("/chat"))

		message := latestSent(t, messenger)
		if message.text != "Сообщений в чате пока нет." {
			t.Fatalf("empty chat text = %q", message.text)
		}
		if apiClient.adminChatCalls != 2 || apiClient.lastChatServerID == nil ||
			*apiClient.lastChatServerID != 7 || apiClient.lastChatPage != 1 || apiClient.lastChatPageSize != 15 {
			t.Fatalf("chat calls=%d server=%v page=%d size=%d",
				apiClient.adminChatCalls, apiClient.lastChatServerID, apiClient.lastChatPage, apiClient.lastChatPageSize)
		}
		requireAdminEvent(t, observer, "chat_view", "success")
	})

	t.Run("multiple servers open picker", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
		apiClient.adminChatResponse = &api.AdminChatResponse{
			Enabled: true,
			Servers: []api.AdminChatServer{
				{ServerID: 7, ServerName: "Main <1>"},
				{ServerID: 8, ServerName: "Second & Co"},
			},
		}

		handler.Chat(ctx, nil, updateWithText("/chat"))

		message := latestSent(t, messenger)
		if !strings.Contains(message.text, "Выберите сервер") {
			t.Fatalf("picker text = %q", message.text)
		}
		if !hasCallbackButton(message.keyboard, "Main &lt;1&gt;", "adm:chat:srv:7:1") ||
			!hasCallbackButton(message.keyboard, "Second &amp; Co", "adm:chat:srv:8:1") ||
			!hasCallbackButton(message.keyboard, "В админ-меню", "adm:menu") {
			t.Fatalf("picker keyboard = %+v", message.keyboard)
		}
		if apiClient.adminChatCalls != 1 || apiClient.lastChatServerID != nil {
			t.Fatalf("picker should not load a server page: calls=%d server=%v", apiClient.adminChatCalls, apiClient.lastChatServerID)
		}
		requireAdminEvent(t, observer, "chat_view", "success")
	})
}

func TestChatChronologicalEscapedPaginationAndTruncation(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
	fixAdminClock(handler)
	apiClient.adminChatResponse = &api.AdminChatResponse{
		Enabled: true,
		Items: []api.AdminChatMessage{
			{ID: 1, PlayerName: "Steve", Message: "one", SentAt: 300},
			{ID: 2, PlayerName: "Alex <b>", Message: "two & <script>", SentAt: 100},
			{ID: 3, PlayerName: "Herobrine", Message: "three", SentAt: 200},
		},
		TotalCount: 20,
		Page:       1,
		PageSize:   15,
		TotalPages: 2,
		Servers:    []api.AdminChatServer{{ServerID: 7, ServerName: "Main"}},
	}

	handler.Chat(ctx, nil, updateWithText("/chat"))

	message := latestSent(t, messenger)
	if !strings.Contains(message.text, "Игровой чат — Main (стр. 1)") ||
		!strings.Contains(message.text, "Обновлено: 12:34:56 UTC") {
		t.Fatalf("chat screen text = %q", message.text)
	}
	one := strings.Index(message.text, "one")
	two := strings.Index(message.text, "two &amp; &lt;script&gt;")
	three := strings.Index(message.text, "three")
	if one < 0 || two < 0 || three < 0 || !(two < three && three < one) {
		t.Fatalf("chat messages not chronological/escaped:\n%s", message.text)
	}
	if strings.Contains(message.text, "<script>") || strings.Contains(message.text, "Alex <b>") {
		t.Fatalf("chat screen not escaped:\n%s", message.text)
	}
	for _, button := range []struct{ label, data string }{
		{"Обновить", "adm:chat:srv:7:1"},
		{"Старше →", "adm:chat:srv:7:2"},
		{"Другой сервер", "adm:chat:pick"},
		{"В админ-меню", "adm:menu"},
	} {
		if !hasCallbackButton(message.keyboard, button.label, button.data) {
			t.Fatalf("chat keyboard missing %s/%s: %+v", button.label, button.data, message.keyboard)
		}
	}
	if hasCallbackButton(message.keyboard, "← Новее", "adm:chat:srv:7:0") {
		t.Fatalf("page 1 must not have newer button: %+v", message.keyboard)
	}
	if apiClient.adminChatCalls != 2 || apiClient.lastChatServerID == nil || *apiClient.lastChatServerID != 7 {
		t.Fatalf("chat calls=%d server=%v", apiClient.adminChatCalls, apiClient.lastChatServerID)
	}
	requireAdminEvent(t, observer, "chat_view", "success")

	// Page 2 callback shows older messages and the "newer" button.
	apiClient.adminChatResponse = &api.AdminChatResponse{
		Enabled: true,
		Items: []api.AdminChatMessage{
			{ID: 9, PlayerName: "Steve", Message: "older", SentAt: 50},
		},
		TotalCount: 30,
		Page:       2,
		PageSize:   15,
		TotalPages: 2,
		Servers:    []api.AdminChatServer{{ServerID: 7, ServerName: "Main"}},
	}
	paged := handler.HandleAdminChatCallback(ctx, 123, "srv", "7:2")
	if paged.Result != "success" || !strings.Contains(paged.Text, "Игровой чат — Main (стр. 2)") ||
		!strings.Contains(paged.Text, "older") {
		t.Fatalf("page 2 screen = %+v", paged)
	}
	if apiClient.lastChatServerID == nil || *apiClient.lastChatServerID != 7 || apiClient.lastChatPage != 2 {
		t.Fatalf("page 2 request server=%v page=%d", apiClient.lastChatServerID, apiClient.lastChatPage)
	}
	if !hasCallbackButton(paged.Keyboard, "← Новее", "adm:chat:srv:7:1") ||
		!hasCallbackButton(paged.Keyboard, "Обновить", "adm:chat:srv:7:2") ||
		hasCallbackButton(paged.Keyboard, "Старше →", "adm:chat:srv:7:3") {
		t.Fatalf("page 2 keyboard = %+v", paged.Keyboard)
	}

	stale := handler.HandleAdminChatCallback(ctx, 123, "srv", "7:abc")
	if stale.Result != "user_error" || !strings.Contains(stale.Text, "устарела") {
		t.Fatalf("stale chat callback = %+v", stale)
	}

	// Very long messages are escaped and the whole screen stays within Telegram's limit.
	longHandler, longAPI, longMessenger, _, _ := newAdminTestHandler(t)
	fixAdminClock(longHandler)
	items := make([]api.AdminChatMessage, 0, 15)
	for i := 0; i < 15; i++ {
		items = append(items, api.AdminChatMessage{
			ID:         int64(i + 1),
			PlayerName: "Player",
			Message:    "<script>" + strings.Repeat("x", 600),
			SentAt:     int64(i),
		})
	}
	longAPI.adminChatResponse = &api.AdminChatResponse{
		Enabled:    true,
		Items:      items,
		TotalCount: 15,
		Page:       1,
		PageSize:   15,
		TotalPages: 1,
		Servers:    []api.AdminChatServer{{ServerID: 7, ServerName: "Main"}},
	}
	longHandler.Chat(ctx, nil, updateWithText("/chat"))
	longText := latestSent(t, longMessenger).text
	if utf8.RuneCountInString(longText) > 4096 {
		t.Fatalf("chat message length = %d runes, want <= 4096", utf8.RuneCountInString(longText))
	}
	if !strings.Contains(longText, "…") || !strings.Contains(longText, "Обновлено: 12:34:56 UTC") {
		t.Fatalf("expected truncated footer:\n%s", longText)
	}
	if strings.Contains(longText, "<script>") {
		t.Fatalf("long chat text was not escaped")
	}
}

func TestChatPickCallbackAndErrors(t *testing.T) {
	t.Parallel()

	ctx := context.Background()

	t.Run("pick loads single server", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, _, _ := newAdminTestHandler(t)
		apiClient.adminChatResponse = &api.AdminChatResponse{
			Enabled: true,
			Items: []api.AdminChatMessage{
				{ID: 1, PlayerName: "Steve", Message: "hello", SentAt: 10},
			},
			Page: 1, PageSize: 15, TotalPages: 1,
			Servers: []api.AdminChatServer{{ServerID: 7, ServerName: "Main"}},
		}

		result := handler.HandleAdminChatCallback(ctx, 123, "pick", "")
		if result.Result != "success" || !strings.Contains(result.Text, "hello") {
			t.Fatalf("pick single server = %+v", result)
		}
		if apiClient.adminChatCalls != 2 || apiClient.lastChatServerID == nil || *apiClient.lastChatServerID != 7 {
			t.Fatalf("pick calls=%d server=%v", apiClient.adminChatCalls, apiClient.lastChatServerID)
		}
	})

	t.Run("pick multiple servers", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, _, _ := newAdminTestHandler(t)
		apiClient.adminChatResponse = &api.AdminChatResponse{
			Enabled: true,
			Servers: []api.AdminChatServer{
				{ServerID: 7, ServerName: "Main"},
				{ServerID: 8, ServerName: "Second"},
			},
		}
		result := handler.HandleAdminChatCallback(ctx, 123, "pick", "")
		if result.Result != "success" || !strings.Contains(result.Text, "Выберите сервер") ||
			!hasCallbackButton(result.Keyboard, "Main", "adm:chat:srv:7:1") {
			t.Fatalf("pick multiple = %+v", result)
		}
	})

	t.Run("pick disabled", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, _, _ := newAdminTestHandler(t)
		apiClient.adminChatResponse = &api.AdminChatResponse{
			Enabled: false,
			Servers: []api.AdminChatServer{{ServerID: 7, ServerName: "Main"}},
		}
		result := handler.HandleAdminChatCallback(ctx, 123, "pick", "")
		if result.Result != "success" || result.Text != "Сообщений в чате пока нет." {
			t.Fatalf("pick disabled = %+v", result)
		}
	})

	t.Run("command and callback errors", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
		apiClient.adminChatErr = apiError(403, "FORBIDDEN", "forbidden")

		handler.Chat(ctx, nil, updateWithText("/chat"))
		if msg := latestSent(t, messenger); msg.text != adminDeniedText {
			t.Fatalf("chat error text = %q", msg.text)
		}
		if len(observer.events) != 1 || observer.events[0] != (observedCommand{"chat", "user_error"}) {
			t.Fatalf("command events = %+v", observer.events)
		}
		requireAdminEvent(t, observer, "chat_view", "denied")

		stale := handler.HandleAdminChatCallback(ctx, 123, "unknown", "")
		if stale.Result != "user_error" || !strings.Contains(stale.Text, "устарела") {
			t.Fatalf("unknown chat action = %+v", stale)
		}
	})
}

func TestMaintenanceCommandAndTwoStepToggle(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
	apiClient.adminMaintenance = &api.AdminMaintenanceResponse{Enabled: false}

	handler.Maintenance(ctx, nil, updateWithText("/maintenance"))
	message := latestSent(t, messenger)
	if !strings.Contains(message.text, "Режим технических работ: Выключен") ||
		!hasCallbackButton(message.keyboard, "Включить техработы", "adm:mnt:ask:on") ||
		!hasCallbackButton(message.keyboard, "Обновить", "adm:mnt:view") ||
		!hasCallbackButton(message.keyboard, "В админ-меню", "adm:menu") {
		t.Fatalf("maintenance screen = %+v", message)
	}
	if len(observer.events) != 1 || observer.events[0] != (observedCommand{"maintenance", "success"}) {
		t.Fatalf("command events = %+v", observer.events)
	}

	confirm := handler.HandleAdminMaintenanceCallback(ctx, 123, "ask", "on")
	if confirm.Result != "success" || !strings.Contains(confirm.Text, "Включить режим технических работ?") ||
		!hasCallbackButton(confirm.Keyboard, "Да, включить", "adm:mnt:set:on") ||
		!hasCallbackButton(confirm.Keyboard, "Отмена", "adm:mnt:view") {
		t.Fatalf("maintenance confirm = %+v", confirm)
	}

	alreadyOff := handler.HandleAdminMaintenanceCallback(ctx, 123, "ask", "off")
	if alreadyOff.Result != "success" || alreadyOff.AnswerText != "Техработы уже выключены." ||
		!strings.Contains(alreadyOff.Text, "Выключен") {
		t.Fatalf("already off = %+v", alreadyOff)
	}

	apiClient.adminMaintenance = &api.AdminMaintenanceResponse{Enabled: true}
	enabled := handler.HandleAdminMaintenanceCallback(ctx, 123, "set", "on")
	if enabled.Result != "success" || enabled.AnswerText != "Техработы включены." ||
		!strings.Contains(enabled.Text, "Режим технических работ: Включён") ||
		!hasCallbackButton(enabled.Keyboard, "Выключить техработы", "adm:mnt:ask:off") {
		t.Fatalf("enable maintenance = %+v", enabled)
	}
	if apiClient.setMaintenanceCalls != 1 || apiClient.lastMaintenanceActor != 123 || !apiClient.lastMaintenanceEnabled {
		t.Fatalf("set calls=%d actor=%d enabled=%v",
			apiClient.setMaintenanceCalls, apiClient.lastMaintenanceActor, apiClient.lastMaintenanceEnabled)
	}
	requireAdminEvent(t, observer, "maintenance", "success")

	apiClient.adminMaintenance = &api.AdminMaintenanceResponse{Enabled: false}
	disabled := handler.HandleAdminMaintenanceCallback(ctx, 123, "set", "off")
	if disabled.Result != "success" || disabled.AnswerText != "Техработы выключены." ||
		!strings.Contains(disabled.Text, "Режим технических работ: Выключен") {
		t.Fatalf("disable maintenance = %+v", disabled)
	}
	if apiClient.setMaintenanceCalls != 2 || apiClient.lastMaintenanceEnabled {
		t.Fatalf("disable calls=%d enabled=%v", apiClient.setMaintenanceCalls, apiClient.lastMaintenanceEnabled)
	}

	alreadyOn := handler.HandleAdminMaintenanceCallback(ctx, 123, "view", "")
	if alreadyOn.Result != "success" || !strings.Contains(alreadyOn.Text, "Выключен") {
		t.Fatalf("view maintenance = %+v", alreadyOn)
	}

	for _, action := range []struct{ action, arg string }{
		{"ask", "maybe"}, {"set", "invalid"}, {"unknown", ""},
	} {
		stale := handler.HandleAdminMaintenanceCallback(ctx, 123, action.action, action.arg)
		if stale.Result != "user_error" || !strings.Contains(stale.Text, "устарела") {
			t.Fatalf("stale maintenance %+v = %+v", action, stale)
		}
	}
}

func TestMaintenanceErrorsAndPermissionDenial(t *testing.T) {
	t.Parallel()

	ctx := context.Background()

	t.Run("toggle error", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, observer, _ := newAdminTestHandler(t)
		apiClient.adminMaintenanceErr = apiError(403, "FORBIDDEN", "forbidden")

		result := handler.HandleAdminMaintenanceCallback(ctx, 123, "set", "on")
		if result.Result != "user_error" || result.Text != adminDeniedText {
			t.Fatalf("toggle error = %+v", result)
		}
		requireAdminEvent(t, observer, "maintenance", "denied")
	})

	t.Run("view api error", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, _, _ := newAdminTestHandler(t)
		apiClient.adminMaintenanceErr = apiError(500, "INTERNAL_ERROR", "boom")

		handler.Maintenance(ctx, nil, updateWithText("/maintenance"))
		if msg := latestSent(t, messenger); !strings.Contains(msg.text, "Временная ошибка") {
			t.Fatalf("view error text = %q", msg.text)
		}
	})

	t.Run("nil maintenance get response", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, _, _ := newAdminTestHandler(t)
		apiClient.adminMaintenance = nil
		ask := handler.HandleAdminMaintenanceCallback(ctx, 123, "ask", "on")
		if ask.Result != "api_error" || !strings.Contains(ask.Text, "Временная ошибка") {
			t.Fatalf("nil maintenance response = %+v", ask)
		}
	})
}
