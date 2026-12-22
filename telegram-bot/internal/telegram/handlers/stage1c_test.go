package handlers

import (
	"context"
	"strings"
	"testing"
	"time"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

const testCheckedAt int64 = 1_700_000_000

func TestServersCommandFormattingEscapingAndEmpty(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newSupportTestHandler()
	apiClient.serversResponse = &api.ServersResponse{Servers: []api.ServerInfo{
		{
			ServerID: 1, ServerName: "Main <&>", GameVersion: "1.21.1<", LoaderType: "neo&forge",
			IsOnline: true, PlayersOnline: intPtr(14), PlayersMax: intPtr(50),
			LatencyMs: intPtr(38), UptimeSeconds: int64Ptr(273600), LastCheckedAt: int64Ptr(testCheckedAt),
		},
		{
			ServerID: 2, ServerName: "Test", GameVersion: "1.21.1", LoaderType: "fabric",
			IsOnline: false, PlayersOnline: intPtr(99), PlayersMax: intPtr(999),
			LatencyMs: intPtr(500), UptimeSeconds: int64Ptr(1000), LastCheckedAt: int64Ptr(testCheckedAt),
		},
		{
			ServerID: 3, ServerName: "Fresh", GameVersion: "1.20.1", LoaderType: "forge",
		},
	}}

	handler.Servers(context.Background(), nil, updateWithText("/servers"))

	message := lastSent(t, messenger)
	for _, want := range []string{
		"Игровые серверы UnderMine",
		"Main &lt;&amp;&gt;", "[Онлайн]",
		"Версия: 1.21.1&lt; (neo&amp;forge)",
		"Игроки: 14 / 50",
		"Пинг: 38 мс", "Аптайм: 3 д 4 ч",
		"Test", "[Оффлайн]", "Последняя проверка:",
		"Fresh", "[Ожидает проверки]",
		"Обновлено:", "UTC",
	} {
		if !strings.Contains(message.text, want) {
			t.Fatalf("servers text missing %q: %s", want, message.text)
		}
	}
	if strings.Contains(message.text, "<&>") || strings.Contains(message.text, "99 / 999") {
		t.Fatalf("servers text leaked raw HTML or offline values: %s", message.text)
	}
	if !hasCallbackButton(message.keyboard, "Обновить", "servers:refresh") ||
		!hasCallbackButton(message.keyboard, "Профиль", "profile:open") {
		t.Fatalf("missing server keyboard buttons: %+v", message.keyboard)
	}
	if len(observer.events) != 1 || observer.events[0] != (observedCommand{"servers", "success"}) {
		t.Fatalf("events = %+v", observer.events)
	}

	apiClient.serversResponse = &api.ServersResponse{}
	messenger.messages = nil
	handler.Servers(context.Background(), nil, updateWithText("/servers"))
	empty := lastSent(t, messenger)
	if !strings.Contains(empty.text, "Сейчас нет доступных игровых серверов.") {
		t.Fatalf("unexpected empty servers text: %s", empty.text)
	}
	if !hasCallbackButton(empty.keyboard, "Обновить", "servers:refresh") {
		t.Fatalf("empty screen must keep refresh button: %+v", empty.keyboard)
	}
}

func TestServersRefreshCooldown(t *testing.T) {
	t.Parallel()

	handler, apiClient, _, _ := newSupportTestHandler()
	handler.ConfigureServers(5 * time.Second)
	now := time.Date(2026, 12, 16, 15, 0, 0, 0, time.UTC)
	handler.now = func() time.Time { return now }
	apiClient.serversResponse = &api.ServersResponse{Servers: []api.ServerInfo{
		{ServerID: 1, ServerName: "Main", GameVersion: "1.21.1", LoaderType: "neoforge"},
	}}

	first := handler.HandleServersCallback(context.Background(), 123, "refresh")
	if first.Result != "success" || apiClient.serversCalls != 1 {
		t.Fatalf("first refresh: result=%q calls=%d", first.Result, apiClient.serversCalls)
	}

	blocked := handler.HandleServersCallback(context.Background(), 123, "refresh")
	if blocked.Result != "cooldown" || !blocked.SkipEdit ||
		!strings.Contains(blocked.AnswerText, "Подождите пару секунд") {
		t.Fatalf("unexpected cooldown result: %+v", blocked)
	}
	if apiClient.serversCalls != 1 {
		t.Fatalf("API called during cooldown: %d", apiClient.serversCalls)
	}

	// Another user has a separate cooldown bucket.
	other := handler.HandleServersCallback(context.Background(), 456, "refresh")
	if other.Result != "success" || apiClient.serversCalls != 2 {
		t.Fatalf("other user refresh: result=%q calls=%d", other.Result, apiClient.serversCalls)
	}

	now = now.Add(5 * time.Second)
	after := handler.HandleServersCallback(context.Background(), 123, "refresh")
	if after.Result != "success" || apiClient.serversCalls != 3 {
		t.Fatalf("refresh after cooldown: result=%q calls=%d", after.Result, apiClient.serversCalls)
	}
}

func TestServersGroupResponseAndCallbackHideProfileButton(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newSupportTestHandler()
	apiClient.serversResponse = &api.ServersResponse{Servers: []api.ServerInfo{
		{
			ServerID: 1, ServerName: "Main", GameVersion: "1.21.1", LoaderType: "neoforge",
			IsOnline: true, LastCheckedAt: int64Ptr(testCheckedAt),
		},
	}}

	update := updateInGroup("/servers@staging_undermine_bot")
	handler.Servers(context.Background(), nil, update)

	message := lastSent(t, messenger)
	if message.chatID != -100777 {
		t.Fatalf("group servers reply chat = %d, want -100777", message.chatID)
	}
	if !strings.Contains(message.text, "Main") {
		t.Fatalf("group servers text missing server: %s", message.text)
	}
	if !hasCallbackButton(message.keyboard, "Обновить", "servers:refresh") {
		t.Fatalf("group servers keyboard missing refresh: %+v", message.keyboard)
	}
	if hasCallbackButton(message.keyboard, "Профиль", "profile:open") {
		t.Fatalf("group servers keyboard must not expose private profile: %+v", message.keyboard)
	}
	if len(observer.events) != 1 || observer.events[0] != (observedCommand{"servers", "success"}) {
		t.Fatalf("events = %+v", observer.events)
	}

	callback := handler.HandleServersGroupCallback(context.Background(), 123, "open")
	if callback.Result != "success" {
		t.Fatalf("group servers callback result = %q", callback.Result)
	}
	if hasCallbackButton(callback.Keyboard, "Профиль", "profile:open") {
		t.Fatalf("group servers callback keyboard must not expose private profile: %+v", callback.Keyboard)
	}
}

func TestProfileExtendedFieldsKeyboardAndUnlinked(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newSupportTestHandler()
	linkedAt := time.Date(2026, 12, 3, 13, 20, 0, 0, time.UTC)
	apiClient.profile = &api.UserProfile{
		UserID: 42, Username: "steve", RealName: "Steve <b>", Role: "user",
		RegisteredAt: int64Ptr(1_793_556_600), LastLoginAt: int64Ptr(1_797_367_320),
		TelegramLinkedAt: &linkedAt, TotalBansCount: 2, VerificationRequired: true,
		Statistics: api.UserStatistics{PlayTime: 3660, Murders: 2, Deaths: 3},
	}

	handler.Profile(context.Background(), nil, updateWithText("/profile"))

	msg := lastSent(t, messenger)
	for _, want := range []string{
		"Профиль игрока", "Steve &lt;b&gt;", "Роль: игрок", "Статус: Активен",
		"Банов за всё время: 2",
		"• Регистрация: 01.11.2026 18:10 UTC",
		"• Последний вход: 15.12.2026 20:42 UTC", "• Telegram привязан: 03.12.2026 13:20 UTC",
		"• Время в игре: 1 ч 1 мин", "• Убийства: 2 · Смерти: 3",
	} {
		if !strings.Contains(msg.text, want) {
			t.Fatalf("profile text missing %q: %s", want, msg.text)
		}
	}
	if strings.Contains(msg.text, "Steve <b>") || strings.Contains(msg.text, "bannedBy") {
		t.Fatalf("profile text was not escaped: %s", msg.text)
	}
	for _, button := range []struct{ label, data string }{
		{"Серверы", "servers:open"},
		{"Уведомления", "notify:open"},
		{"Обновить", "profile:open"},
		{"Отвязать Telegram", "unlink:ask"},
		{supportButtonLabel, "sup:start"},
	} {
		if !hasCallbackButton(msg.keyboard, button.label, button.data) {
			t.Fatalf("profile keyboard missing %s/%s: %+v", button.label, button.data, msg.keyboard)
		}
	}
	if len(observer.events) != 1 || observer.events[0] != (observedCommand{"profile", "success"}) {
		t.Fatalf("events = %+v", observer.events)
	}

	// Missing dates and active ban: no unlink button, escaped reason.
	reason := "cheat <x>"
	apiClient.profile = &api.UserProfile{
		UserID: 42, Username: "steve", RealName: "Steve", Role: "user",
		RegisteredAt: nil, LastLoginAt: nil, IsBanned: true, BanReason: &reason,
		Statistics: api.UserStatistics{},
	}
	callback := handler.HandleProfileCallback(context.Background(), 123)
	if !strings.Contains(callback.Text, "Заблокирован") ||
		!strings.Contains(callback.Text, "cheat &lt;x&gt;") ||
		!strings.Contains(callback.Text, "Регистрация: неизвестно") ||
		!strings.Contains(callback.Text, "Последний вход: ещё не заходил") {
		t.Fatalf("unexpected banned profile: %+v", callback)
	}
	if hasCallbackButton(callback.Keyboard, "Отвязать Telegram", "unlink:ask") {
		t.Fatalf("unlink button must be hidden for banned player: %+v", callback.Keyboard)
	}

	// Unlinked profile callback: soft hint with download and servers buttons.
	apiClient.profile = nil
	apiClient.profileErr = apiError(404, "USER_NOT_FOUND", "no")
	unlinked := handler.HandleProfileCallback(context.Background(), 123)
	if !strings.Contains(unlinked.Text, "не привязан") ||
		strings.Contains(unlinked.Text, "Временная ошибка") {
		t.Fatalf("unexpected unlinked profile response: %+v", unlinked)
	}
	if !hasCallbackButton(unlinked.Keyboard, downloadButtonLabel, "dl:open") ||
		!hasCallbackButton(unlinked.Keyboard, "Серверы", "servers:open") {
		t.Fatalf("unlinked profile keyboard missing buttons: %+v", unlinked.Keyboard)
	}
}

func TestStartKeyboardsLinkedAndUnlinked(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newSupportTestHandler()
	apiClient.profile = &api.UserProfile{RealName: "Steve", Username: "steve", Role: "user"}
	handler.Start(context.Background(), nil, updateWithText("/start"))
	linked := lastSent(t, messenger)
	for _, button := range []struct{ label, data string }{
		{downloadButtonLabel, "dl:open"},
		{"Серверы", "servers:open"},
		{"Профиль", "profile:open"},
		{supportButtonLabel, "sup:start"},
	} {
		if !hasCallbackButton(linked.keyboard, button.label, button.data) {
			t.Fatalf("linked start keyboard missing %s/%s: %+v", button.label, button.data, linked.keyboard)
		}
	}

	apiClient.profileErr = apiError(404, "USER_NOT_FOUND", "no")
	messenger.messages = nil
	handler.Start(context.Background(), nil, updateWithText("/start"))
	unlinked := lastSent(t, messenger)
	if !hasCallbackButton(unlinked.keyboard, downloadButtonLabel, "dl:open") ||
		!hasCallbackButton(unlinked.keyboard, "Серверы", "servers:open") ||
		!hasCallbackButton(unlinked.keyboard, supportButtonLabel, "sup:start") {
		t.Fatalf("unlinked start keyboard missing buttons: %+v", unlinked.keyboard)
	}
	if hasCallbackButton(unlinked.keyboard, "Профиль", "profile:open") {
		t.Fatalf("unlinked start keyboard must not offer profile: %+v", unlinked.keyboard)
	}

	disabled, disabledAPI, disabledMessenger, _ := newTestHandler()
	disabledAPI.profileErr = apiError(404, "USER_NOT_FOUND", "no")
	disabled.Start(context.Background(), nil, updateWithText("/start"))
	noSupport := lastSent(t, disabledMessenger)
	if hasCallbackButton(noSupport.keyboard, supportButtonLabel, "sup:start") {
		t.Fatalf("support button must be hidden when support disabled: %+v", noSupport.keyboard)
	}
	if !hasCallbackButton(noSupport.keyboard, "Серверы", "servers:open") {
		t.Fatalf("unlinked start must still include servers when support disabled: %+v", noSupport.keyboard)
	}
}

func TestStartHidesUnauthorizedButtonsAndSyncsPersonalMenu(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newSupportTestHandler()
	apiClient.profileErr = apiError(404, "USER_NOT_FOUND", "no")
	apiClient.appAvailability = &api.ApplicationAvailability{}
	apiClient.commandAccess = &api.TelegramCommandAccess{
		Role:             "user",
		DisabledCommands: []string{"download", "servers", "support"},
	}

	handler.Start(context.Background(), nil, updateWithText("/start"))

	message := lastSent(t, messenger)
	for _, button := range []struct{ label, data string }{
		{downloadButtonLabel, "dl:open"},
		{"Серверы", "servers:open"},
		{supportButtonLabel, "sup:start"},
	} {
		if hasCallbackButton(message.keyboard, button.label, button.data) {
			t.Fatalf("unauthorized button %s/%s was shown: %+v",
				button.label, button.data, message.keyboard)
		}
	}
	if len(messenger.menus) != 1 {
		t.Fatalf("personal menu updates = %d, want 1", len(messenger.menus))
	}
	menu := messenger.menus[0]
	if menu.chatID != 42 {
		t.Fatalf("menu chat id = %d, want 42", menu.chatID)
	}
	var got []string
	for _, command := range menu.commands {
		got = append(got, command.Command)
	}
	want := "profile,settings,unlink,help"
	if strings.Join(got, ",") != want {
		t.Fatalf("personal menu commands = %q, want %q", strings.Join(got, ","), want)
	}
}

func TestProfileHidesUnauthorizedCommandButtons(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newSupportTestHandler()
	apiClient.profile = &api.UserProfile{
		UserID: 42, Username: "steve", RealName: "Steve", Role: "user",
		Statistics: api.UserStatistics{},
	}
	apiClient.commandAccess = &api.TelegramCommandAccess{
		Role:             "user",
		DisabledCommands: []string{"servers", "settings", "support", "unlink"},
	}

	handler.Profile(context.Background(), nil, updateWithText("/profile"))

	message := lastSent(t, messenger)
	for _, button := range []struct{ label, data string }{
		{"Серверы", "servers:open"},
		{"Уведомления", "notify:open"},
		{supportButtonLabel, "sup:start"},
		{"Отвязать Telegram", "unlink:ask"},
	} {
		if hasCallbackButton(message.keyboard, button.label, button.data) {
			t.Fatalf("unauthorized profile button %s/%s was shown: %+v",
				button.label, button.data, message.keyboard)
		}
	}
	if !hasCallbackButton(message.keyboard, "Обновить", "profile:open") {
		t.Fatalf("profile refresh button missing: %+v", message.keyboard)
	}
}

func TestUnlinkTwoStepCancelConfirmAndErrors(t *testing.T) {
	t.Parallel()

	handler, apiClient, _, _ := newSupportTestHandler()
	now := time.Date(2026, 12, 16, 16, 0, 0, 0, time.UTC)
	handler.now = func() time.Time { return now }
	apiClient.profile = &api.UserProfile{
		UserID: 42, Username: "steve", RealName: "Steve", Role: "user",
		VerificationRequired: true, Statistics: api.UserStatistics{},
	}

	// /unlink command -> confirmation with required verification warning.
	handler.Unlink(context.Background(), nil, updateWithText("/unlink"))
	ask := handler.unlinkAskScreen(context.Background(), 123, false)
	if !strings.Contains(ask.Text, "обязательная верификация") ||
		!strings.Contains(ask.Text, "<b>Steve</b>") {
		t.Fatalf("unexpected unlink confirmation: %+v", ask)
	}
	if !hasCallbackButton(ask.Keyboard, unlinkConfirmLabel, "unlink:confirm") ||
		!hasCallbackButton(ask.Keyboard, supportCancelLabel, "unlink:cancel") {
		t.Fatalf("missing unlink buttons: %+v", ask.Keyboard)
	}

	// Cancel from /unlink removes buttons and keeps cancellation text.
	cancel := handler.HandleUnlinkCallback(context.Background(), 123, "cancel")
	if cancel.Text != unlinkCancelledText || cancel.Keyboard == nil || len(cancel.Keyboard.InlineKeyboard) != 0 {
		t.Fatalf("unexpected command cancel result: %+v", cancel)
	}

	// Ask from profile then cancel returns the profile screen.
	apiClient.profile.VerificationRequired = false
	fromProfile := handler.HandleUnlinkCallback(context.Background(), 123, "ask")
	if !strings.Contains(fromProfile.Text, "снова привязать аккаунт позже") ||
		strings.Contains(fromProfile.Text, "обязательная верификация") {
		t.Fatalf("unexpected optional verification text: %+v", fromProfile)
	}
	cancelProfile := handler.HandleUnlinkCallback(context.Background(), 123, "cancel")
	if !strings.Contains(cancelProfile.Text, "Профиль игрока") {
		t.Fatalf("profile cancel must return profile card: %+v", cancelProfile)
	}

	// Confirm success removes buttons and hides admin/unneeded data.
	apiClient.unlinkResponse = &api.UnlinkUserResponse{
		Success: true, Username: "steve", RealName: "Steve", VerificationRequired: true,
	}
	confirmed := handler.HandleUnlinkCallback(context.Background(), 123, "confirm")
	if confirmed.Result != "success" ||
		!strings.Contains(confirmed.Text, "Telegram успешно отвязан от аккаунта") ||
		!strings.Contains(confirmed.Text, "Steve") {
		t.Fatalf("unexpected confirm result: %+v", confirmed)
	}
	if confirmed.Keyboard == nil || len(confirmed.Keyboard.InlineKeyboard) != 0 {
		t.Fatalf("confirm must remove buttons: %+v", confirmed.Keyboard)
	}
	if apiClient.unlinkCalls != 1 || apiClient.unlinkTelegramID != 123 {
		t.Fatalf("unlink API call: calls=%d id=%d", apiClient.unlinkCalls, apiClient.unlinkTelegramID)
	}

	// Repeated confirm after 404: politely says already unlinked.
	apiClient.unlinkErr = apiError(404, "USER_NOT_FOUND", "no")
	again := handler.HandleUnlinkCallback(context.Background(), 123, "confirm")
	if !strings.Contains(again.Text, "уже отвязан") || again.Result != "user_error" {
		t.Fatalf("unexpected repeated confirm: %+v", again)
	}

	apiClient.unlinkErr = apiError(403, "ACCOUNT_BANNED", "banned")
	bannedConfirm := handler.HandleUnlinkCallback(context.Background(), 123, "confirm")
	if !strings.Contains(bannedConfirm.Text, "недоступна во время блокировки") {
		t.Fatalf("unexpected banned confirm: %+v", bannedConfirm)
	}

	// Banned player at ask step gets no confirmation buttons.
	apiClient.unlinkErr = nil
	apiClient.profile.IsBanned = true
	bannedAsk := handler.HandleUnlinkCallback(context.Background(), 123, "ask")
	if !strings.Contains(bannedAsk.Text, "недоступна во время блокировки") ||
		hasCallbackButton(bannedAsk.Keyboard, unlinkConfirmLabel, "unlink:confirm") {
		t.Fatalf("banned ask must not offer confirmation: %+v", bannedAsk)
	}
}

func TestUxStateCleanup(t *testing.T) {
	t.Parallel()

	store := newUXStateStore()
	now := time.Date(2026, 12, 16, 16, 0, 0, 0, time.UTC)
	for i := int64(1); i <= 50; i++ {
		store.setUnlinkSource(i, true, now)
		store.allowServersRefresh(i, now, 5*time.Second)
	}
	later := now.Add(2 * time.Hour)
	// Trigger lazy cleanup by a new write/read.
	store.setUnlinkSource(1000, false, later)
	store.allowServersRefresh(1000, later, 5*time.Second)
	store.mu.Lock()
	refreshCount := len(store.lastRefresh)
	unlinkCount := len(store.unlinkSources)
	store.mu.Unlock()
	if refreshCount > 2 || unlinkCount > 2 {
		t.Fatalf("stale ux state was not cleaned: refresh=%d unlink=%d", refreshCount, unlinkCount)
	}
}
