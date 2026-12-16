package handlers

import (
	"context"
	"strings"
	"testing"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

func TestAdminCommandShowsStatusAndEscapesMessage(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newTestHandler()
	apiClient.adminStatus = &api.AdminDownloadsStatus{
		Enabled:              false,
		DisabledMessage:      "<script>closed</script>",
		ActivePlatformsCount: 2,
	}

	handler.Admin(context.Background(), nil, updateWithText("/admin"))

	message := lastSent(t, messenger)
	for _, want := range []string{
		"Администрирование — выдача клиента",
		"Статус: Выключена",
		"Активных платформ: 2",
		"&lt;script&gt;closed&lt;/script&gt;",
	} {
		if !strings.Contains(message.text, want) {
			t.Fatalf("admin text does not contain %q: %s", want, message.text)
		}
	}
	if strings.Contains(message.text, "<script>") {
		t.Fatalf("admin message was not escaped: %s", message.text)
	}
	if !hasCallbackButton(message.keyboard, "Включить выдачу", "adm:dl:ask:on") {
		t.Fatalf("missing toggle button: %+v", message.keyboard)
	}
	if !hasCallbackButton(message.keyboard, "Обновить", "adm:dl:view") {
		t.Fatalf("missing refresh button: %+v", message.keyboard)
	}
	if len(observer.events) != 1 || observer.events[0] != (observedCommand{"admin", "success"}) {
		t.Fatalf("events = %+v", observer.events)
	}
}

func TestAdminCallbacksTwoStepConfirmation(t *testing.T) {
	t.Parallel()

	t.Run("ask off", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, _ := newTestHandler()
		apiClient.adminStatus = &api.AdminDownloadsStatus{
			Enabled: true, DisabledMessage: "closed", ActivePlatformsCount: 1,
		}

		result := handler.HandleAdminCallback(context.Background(), 123, "ask", "off")

		if result.Result != "success" || !strings.Contains(result.Text, "Выключить выдачу клиента?") {
			t.Fatalf("unexpected confirm result: %+v", result)
		}
		if !hasCallbackButton(result.Keyboard, "Подтвердить выключение", "adm:dl:set:off") ||
			!hasCallbackButton(result.Keyboard, "Отмена", "adm:dl:view") {
			t.Fatalf("unexpected confirm keyboard: %+v", result.Keyboard)
		}
	})

	t.Run("ask on", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, _ := newTestHandler()
		apiClient.adminStatus = &api.AdminDownloadsStatus{
			Enabled: false, DisabledMessage: "closed", ActivePlatformsCount: 1,
		}

		result := handler.HandleAdminCallback(context.Background(), 123, "ask", "on")

		if result.Result != "success" || !strings.Contains(result.Text, "Включить выдачу клиента?") {
			t.Fatalf("unexpected confirm result: %+v", result)
		}
		if !hasCallbackButton(result.Keyboard, "Подтвердить включение", "adm:dl:set:on") ||
			!hasCallbackButton(result.Keyboard, "Отмена", "adm:dl:view") {
			t.Fatalf("unexpected confirm keyboard: %+v", result.Keyboard)
		}
	})

	t.Run("already desired state", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, _ := newTestHandler()
		apiClient.adminStatus = &api.AdminDownloadsStatus{
			Enabled: true, DisabledMessage: "closed", ActivePlatformsCount: 1,
		}

		result := handler.HandleAdminCallback(context.Background(), 123, "ask", "on")
		if result.AnswerText != "Выдача клиента уже включена." || result.Result != "success" {
			t.Fatalf("unexpected result: %+v", result)
		}
	})
}

func TestAdminCallbackSetCallsToggleAndRefreshes(t *testing.T) {
	t.Parallel()

	handler, apiClient, _, _ := newTestHandler()
	apiClient.toggleResponse = &api.ToggleDownloadsResponse{
		Enabled: false, DisabledMessage: "closed",
	}
	apiClient.refreshStatus = &api.AdminDownloadsStatus{
		Enabled: false, DisabledMessage: "closed", ActivePlatformsCount: 0,
	}

	result := handler.HandleAdminCallback(context.Background(), 555, "set", "off")

	if apiClient.toggleCalls != 1 {
		t.Fatalf("toggleCalls = %d", apiClient.toggleCalls)
	}
	if apiClient.lastToggle.ActorTelegramID != 555 || apiClient.lastToggle.Enabled ||
		apiClient.lastToggle.DisabledMessage != "" {
		t.Fatalf("unexpected toggle request: %+v", apiClient.lastToggle)
	}
	if apiClient.adminCalls != 1 || apiClient.lastAdminActor != 555 {
		t.Fatalf("admin refresh calls = %d actor = %d", apiClient.adminCalls, apiClient.lastAdminActor)
	}
	if result.Result != "success" || result.AnswerText != "Выдача клиента выключена." {
		t.Fatalf("unexpected result: %+v", result)
	}
	if !strings.Contains(result.Text, "Статус: Выключена") ||
		!hasCallbackButton(result.Keyboard, "Включить выдачу", "adm:dl:ask:on") {
		t.Fatalf("unexpected status screen: %+v", result)
	}
}

func TestAdminCallbackErrors(t *testing.T) {
	t.Parallel()

	tests := []struct {
		name       string
		err        error
		wantText   string
		wantResult string
	}{
		{"forbidden", apiError(403, "FORBIDDEN", "x"), "Недостаточно прав", "user_error"},
		{"banned", apiError(403, "ACCOUNT_BANNED", "x"), "заблокирован", "user_error"},
		{"unlinked", apiError(404, "USER_NOT_FOUND", "x"), "не привязан", "user_error"},
		{"maintenance", apiError(503, "MAINTENANCE", "x"), "техническом обслуживании", "api_error"},
		{"network", apiError(500, "INTERNAL_ERROR", "x"), "Временная ошибка", "api_error"},
	}

	for _, test := range tests {
		test := test
		t.Run(test.name, func(t *testing.T) {
			t.Parallel()
			handler, apiClient, _, _ := newTestHandler()
			apiClient.adminStatusErr = test.err

			result := handler.HandleAdminCallback(context.Background(), 123, "view", "")

			if result.Result != test.wantResult || !strings.Contains(result.Text, test.wantText) {
				t.Fatalf("unexpected result: %+v", result)
			}
		})
	}
}
