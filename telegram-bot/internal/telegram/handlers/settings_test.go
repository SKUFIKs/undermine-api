package handlers

import (
	"context"
	"strings"
	"testing"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

func TestSettingsCommandAndScreen(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newSupportTestHandler()
	apiClient.prefs = &api.NotificationPrefs{
		Username: "steve", RealName: "Steve <b>",
		LoginNewIP: true, PasswordChanged: false, BanEvents: true,
	}

	handler.Settings(context.Background(), nil, updateWithText("/settings"))

	message := lastSent(t, messenger)
	for _, want := range []string{
		"Настройки уведомлений", "Steve &lt;b&gt;",
		"Вход с нового IP: Вкл", "Смена пароля: Выкл", "Блокировки аккаунта: Вкл",
	} {
		if !strings.Contains(message.text, want) {
			t.Fatalf("settings text missing %q: %s", want, message.text)
		}
	}
	if strings.Contains(message.text, "Steve <b>") {
		t.Fatalf("settings name was not escaped: %s", message.text)
	}
	for _, button := range []struct{ label, data string }{
		{"Вход с нового IP: Вкл", "notify:toggle:login_new_ip"},
		{"Смена пароля: Выкл", "notify:toggle:password_changed"},
		{"Блокировки аккаунта: Вкл", "notify:toggle:ban_events"},
		{"Назад в профиль", "profile:open"},
	} {
		if !hasCallbackButton(message.keyboard, button.label, button.data) {
			t.Fatalf("settings keyboard missing %s/%s: %+v", button.label, button.data, message.keyboard)
		}
	}
	if len(observer.events) != 1 || observer.events[0] != (observedCommand{"settings", "success"}) {
		t.Fatalf("events = %+v", observer.events)
	}
	if apiClient.lastPrefsTelegramID != 123 || apiClient.getPrefsCalls != 1 || apiClient.updatePrefsCalls != 0 {
		t.Fatalf("prefs calls: get=%d update=%d id=%d",
			apiClient.getPrefsCalls, apiClient.updatePrefsCalls, apiClient.lastPrefsTelegramID)
	}
}

func TestNotifyOpenAndToggleCallbacks(t *testing.T) {
	t.Parallel()

	handler, apiClient, _, _ := newSupportTestHandler()
	apiClient.prefs = &api.NotificationPrefs{
		Username: "steve", RealName: "Steve",
		LoginNewIP: true, PasswordChanged: true, BanEvents: true,
	}

	open := handler.HandleNotifyCallback(context.Background(), 123, "open", "")
	if open.Result != "success" || !strings.Contains(open.Text, "Настройки уведомлений") ||
		!hasCallbackButton(open.Keyboard, "Назад в профиль", "profile:open") {
		t.Fatalf("unexpected notify:open result: %+v", open)
	}

	updated := *apiClient.prefs
	updated.LoginNewIP = false
	apiClient.updatedPrefs = &updated
	toggled := handler.HandleNotifyCallback(context.Background(), 123, "toggle", "login_new_ip")
	if toggled.Result != "success" ||
		!strings.Contains(toggled.Text, "Вход с нового IP: Выкл") ||
		apiClient.updatePrefsCalls != 1 {
		t.Fatalf("unexpected login toggle result: %+v calls=%d", toggled, apiClient.updatePrefsCalls)
	}
	if apiClient.lastPrefsRequest.LoginNewIP == nil || *apiClient.lastPrefsRequest.LoginNewIP != false ||
		apiClient.lastPrefsRequest.PasswordChanged != nil || apiClient.lastPrefsRequest.BanEvents != nil {
		t.Fatalf("login toggle request = %+v", apiClient.lastPrefsRequest)
	}

	updated = *apiClient.prefs
	updated.PasswordChanged = false
	apiClient.updatedPrefs = &updated
	toggled = handler.HandleNotifyCallback(context.Background(), 123, "toggle", "password_changed")
	if !strings.Contains(toggled.Text, "Смена пароля: Выкл") ||
		apiClient.lastPrefsRequest.PasswordChanged == nil ||
		*apiClient.lastPrefsRequest.PasswordChanged != false ||
		apiClient.lastPrefsRequest.LoginNewIP != nil {
		t.Fatalf("password toggle = %+v request=%+v", toggled, apiClient.lastPrefsRequest)
	}

	updated = *apiClient.prefs
	updated.BanEvents = false
	apiClient.updatedPrefs = &updated
	toggled = handler.HandleNotifyCallback(context.Background(), 123, "toggle", "ban_events")
	if !strings.Contains(toggled.Text, "Блокировки аккаунта: Выкл") ||
		apiClient.lastPrefsRequest.BanEvents == nil ||
		*apiClient.lastPrefsRequest.BanEvents != false {
		t.Fatalf("ban toggle = %+v request=%+v", toggled, apiClient.lastPrefsRequest)
	}

	invalid := handler.HandleNotifyCallback(context.Background(), 123, "toggle", "unknown")
	if invalid.Result != "user_error" || !strings.Contains(invalid.Text, "Кнопка устарела") {
		t.Fatalf("invalid field result = %+v", invalid)
	}
	if apiClient.updatePrefsCalls != 3 {
		t.Fatalf("invalid toggle must not call API: %d", apiClient.updatePrefsCalls)
	}
}

func TestSettingsUnlinkedAndErrors(t *testing.T) {
	t.Parallel()

	handler, apiClient, _, _ := newSupportTestHandler()
	apiClient.prefsErr = apiError(404, "USER_NOT_FOUND", "no")

	unlinked := handler.HandleNotifyCallback(context.Background(), 123, "open", "")
	if unlinked.Result != "user_error" || !strings.Contains(unlinked.Text, "не привязан") ||
		!hasCallbackButton(unlinked.Keyboard, downloadButtonLabel, "dl:open") ||
		!hasCallbackButton(unlinked.Keyboard, "Серверы", "servers:open") {
		t.Fatalf("unexpected unlinked settings result: %+v", unlinked)
	}

	apiClient.prefsErr = apiError(503, "MAINTENANCE", "maintenance")
	maintenance := handler.settingsScreen(context.Background(), 123)
	if maintenance.Result != "api_error" || !strings.Contains(maintenance.Text, "техническом обслуживании") {
		t.Fatalf("unexpected maintenance result: %+v", maintenance)
	}

	apiClient.prefsErr = apiError(500, "INTERNAL_ERROR", "oops")
	failed := handler.settingsScreen(context.Background(), 123)
	if failed.Result != "api_error" || !strings.Contains(failed.Text, "Временная ошибка") {
		t.Fatalf("unexpected temporary error result: %+v", failed)
	}

	apiClient.prefsErr = nil
	apiClient.prefs = nil
	empty := handler.settingsScreen(context.Background(), 123)
	if empty.Result != "api_error" || !strings.Contains(empty.Text, "Временная ошибка") {
		t.Fatalf("unexpected empty prefs result: %+v", empty)
	}
}
