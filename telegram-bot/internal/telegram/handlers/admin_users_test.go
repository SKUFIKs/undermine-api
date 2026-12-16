package handlers

import (
	"context"
	"strings"
	"testing"
	"time"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

func TestAdminMenuRespectsPermissionsAndRole(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	handler, apiClient, messenger, _, _ := newAdminTestHandler(t)

	apiClient.adminMe = &api.AdminMe{
		UserID:      2,
		Username:    "mod",
		RealName:    "Moderator",
		Role:        "moderator",
		Permissions: []string{"reports.view", "servers.view", "users.ban"},
	}
	handler.Admin(ctx, nil, updateWithText("/admin"))

	message := latestSent(t, messenger)
	for _, want := range []string{
		"Панель управления UnderMine",
		"Вы вошли как: Moderator (модератор)",
		"Режим техработ: Выключен",
	} {
		if !strings.Contains(message.text, want) {
			t.Fatalf("moderator menu missing %q: %s", want, message.text)
		}
	}
	for _, button := range []struct{ label, data string }{
		{"Краш-репорты", "adm:rep:list:new:1"},
		{"Игровой чат", "adm:chat:pick"},
		{"Поиск игрока", "adm:usr:search"},
		{"Закрыть", "adm:close"},
	} {
		if !hasCallbackButton(message.keyboard, button.label, button.data) {
			t.Fatalf("moderator menu missing %s/%s: %+v", button.label, button.data, message.keyboard)
		}
	}
	if hasCallbackButton(message.keyboard, "Выдача клиента: Вкл", "adm:dl:view") ||
		hasCallbackButton(message.keyboard, "Выдача клиента: Выкл", "adm:dl:view") ||
		hasCallbackButton(message.keyboard, "Техработы: Выкл", "adm:mnt:view") ||
		hasCallbackButton(message.keyboard, "Техработы: Вкл", "adm:mnt:view") {
		t.Fatalf("moderator must not see admin-only sections: %+v", message.keyboard)
	}

	// An administrator sees admin-only sections and bucket states.
	apiClient.adminMe = &api.AdminMe{
		UserID:                 1,
		Username:               "skuf",
		RealName:               "Skuf",
		Role:                   "admin",
		Permissions:            []string{"reports.view", "reports.manage", "servers.view", "users.ban"},
		MaintenanceEnabled:     true,
		ClientDownloadsEnabled: false,
	}
	adminMenu := handler.HandleAdminMenuCallback(ctx, 123, "menu", "")
	if adminMenu.Result != "success" || !strings.Contains(adminMenu.Text, "Режим техработ: Включён") {
		t.Fatalf("admin menu = %+v", adminMenu)
	}
	for _, button := range []struct{ label, data string }{
		{"Краш-репорты", "adm:rep:list:new:1"},
		{"Игровой чат", "adm:chat:pick"},
		{"Поиск игрока", "adm:usr:search"},
		{"Выдача клиента: Выкл", "adm:dl:view"},
		{"Техработы: Вкл", "adm:mnt:view"},
		{"Закрыть", "adm:close"},
	} {
		if !hasCallbackButton(adminMenu.Keyboard, button.label, button.data) {
			t.Fatalf("admin menu missing %s/%s: %+v", button.label, button.data, adminMenu.Keyboard)
		}
	}

	// Effective permissions without an admin role deny the menu.
	apiClient.adminMe = &api.AdminMe{UserID: 3, Username: "plain", Role: "user"}
	denied := handler.HandleAdminMenuCallback(ctx, 123, "menu", "")
	if denied.Result != "user_error" || denied.Text != adminDeniedText {
		t.Fatalf("empty-permission menu = %+v", denied)
	}

	// The close button always works and clears the keyboard.
	closed := handler.HandleAdminMenuCallback(ctx, 123, "close", "")
	if closed.Result != "success" || !strings.Contains(closed.Text, "закрыто") || closed.Keyboard == nil || len(closed.Keyboard.InlineKeyboard) != 0 {
		t.Fatalf("close result = %+v", closed)
	}
}

func TestUserCommandHintRequiresPermission(t *testing.T) {
	t.Parallel()

	t.Run("allowed", func(t *testing.T) {
		t.Parallel()
		ctx := context.Background()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
		apiClient.adminMe = &api.AdminMe{Role: "moderator", Permissions: []string{"users.ban"}}

		handler.User(ctx, nil, updateWithText("/user"))

		message := latestSent(t, messenger)
		if message.text != adminUserSearchHint {
			t.Fatalf("hint = %q", message.text)
		}
		if !hasCallbackButton(message.keyboard, "В админ-меню", "adm:menu") {
			t.Fatalf("hint keyboard = %+v", message.keyboard)
		}
		if len(observer.events) != 1 || observer.events[0] != (observedCommand{"user", "success"}) {
			t.Fatalf("events = %+v", observer.events)
		}
	})

	t.Run("denied by missing permission", func(t *testing.T) {
		t.Parallel()
		ctx := context.Background()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
		apiClient.adminMe = &api.AdminMe{Role: "moderator", Permissions: []string{"reports.view"}}

		handler.User(ctx, nil, updateWithText("/user"))

		message := latestSent(t, messenger)
		if message.text != adminDeniedText {
			t.Fatalf("denied text = %q", message.text)
		}
		if len(observer.events) != 1 || observer.events[0] != (observedCommand{"user", "user_error"}) {
			t.Fatalf("events = %+v", observer.events)
		}
	})

	t.Run("denied by API", func(t *testing.T) {
		t.Parallel()
		ctx := context.Background()
		handler, apiClient, messenger, _, _ := newAdminTestHandler(t)
		apiClient.adminMeErr = apiError(403, "FORBIDDEN", "forbidden")

		handler.Admin(ctx, nil, updateWithText("/admin"))

		message := latestSent(t, messenger)
		if message.text != adminDeniedText {
			t.Fatalf("denied text = %q", message.text)
		}
	})

	t.Run("search callback enforces permission", func(t *testing.T) {
		t.Parallel()
		ctx := context.Background()
		handler, apiClient, _, _, _ := newAdminTestHandler(t)
		apiClient.adminMe = &api.AdminMe{Role: "moderator", Permissions: []string{"users.ban"}}
		allowed := handler.HandleAdminUserCallback(ctx, 123, "search", "")
		if allowed.Result != "success" || allowed.Text != adminUserSearchHint ||
			!hasCallbackButton(allowed.Keyboard, "В админ-меню", "adm:menu") {
			t.Fatalf("search callback = %+v", allowed)
		}

		apiClient.adminMe = &api.AdminMe{Role: "moderator", Permissions: []string{"reports.view"}}
		denied := handler.HandleAdminUserCallback(ctx, 123, "search", "")
		if denied.Result != "user_error" || denied.Text != adminDeniedText {
			t.Fatalf("search callback denied = %+v", denied)
		}
	})

	t.Run("group command ignored", func(t *testing.T) {
		t.Parallel()
		ctx := context.Background()
		handler, apiClient, messenger, _, _ := newAdminTestHandler(t)
		apiClient.adminMe = &api.AdminMe{Role: "admin", Permissions: []string{"users.ban"}}

		handler.User(ctx, nil, updateInGroup("/user steve"))
		handler.Admin(ctx, nil, updateInGroup("/admin"))

		if len(messenger.messages) != 0 || apiClient.adminMeCalls != 0 || apiClient.adminSearchCalls != 0 {
			t.Fatalf("messages=%d meCalls=%d searchCalls=%d", len(messenger.messages), apiClient.adminMeCalls, apiClient.adminSearchCalls)
		}
	})
}

func TestUserSearchResults(t *testing.T) {
	t.Parallel()

	t.Run("no matches", func(t *testing.T) {
		t.Parallel()
		ctx := context.Background()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)

		handler.User(ctx, nil, updateWithText("/user ghost"))

		message := latestSent(t, messenger)
		if !strings.Contains(message.text, "Игроки по запросу не найдены.") ||
			!hasCallbackButton(message.keyboard, "В админ-меню", "adm:menu") {
			t.Fatalf("empty search = %+v", message)
		}
		if apiClient.lastAdminSearchQuery != "ghost" || apiClient.lastAdminActor != 123 {
			t.Fatalf("search request actor=%d query=%q", apiClient.lastAdminActor, apiClient.lastAdminSearchQuery)
		}
		requireAdminEvent(t, observer, "user_search", "success")
	})

	t.Run("multiple matches", func(t *testing.T) {
		t.Parallel()
		ctx := context.Background()
		handler, apiClient, messenger, _, _ := newAdminTestHandler(t)
		apiClient.adminSearchResults = []api.AdminUserSearchItem{
			{UserID: 1, Username: "steve<script>", RealName: "Steve", Role: "moderator"},
			{UserID: 2, Username: "alex", RealName: "Alex", Role: "user", IsBanned: true},
		}

		handler.User(ctx, nil, updateWithText("/user ste"))

		message := latestSent(t, messenger)
		if !strings.Contains(message.text, "Найдено несколько игроков:") {
			t.Fatalf("search text = %q", message.text)
		}
		if !hasCallbackButton(message.keyboard, "steve&lt;script&gt; (модератор)", "adm:usr:view:1") ||
			!hasCallbackButton(message.keyboard, "alex (игрок)", "adm:usr:view:2") ||
			!hasCallbackButton(message.keyboard, "В админ-меню", "adm:menu") {
			t.Fatalf("search keyboard = %+v", message.keyboard)
		}
	})

	t.Run("single match opens card", func(t *testing.T) {
		t.Parallel()
		ctx := context.Background()
		handler, apiClient, messenger, _, _ := newAdminTestHandler(t)
		apiClient.adminSearchResults = []api.AdminUserSearchItem{
			{UserID: 42, Username: "steve", RealName: "Steve", Role: "user"},
		}
		apiClient.adminUserCard = standardAdminCard()

		handler.User(ctx, nil, updateWithText("/user steve"))

		message := latestSent(t, messenger)
		if !strings.Contains(message.text, "Карточка игрока") || !strings.Contains(message.text, "Steve") {
			t.Fatalf("single search card = %q", message.text)
		}
		if apiClient.adminUserCalls != 1 || apiClient.lastAdminUserID != 42 || apiClient.lastAdminActor != 123 {
			t.Fatalf("user card request calls=%d id=%d actor=%d", apiClient.adminUserCalls, apiClient.lastAdminUserID, apiClient.lastAdminActor)
		}
	})

	t.Run("search error is observed", func(t *testing.T) {
		t.Parallel()
		ctx := context.Background()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
		apiClient.adminSearchErr = apiError(403, "FORBIDDEN", "forbidden")

		handler.User(ctx, nil, updateWithText("/user steve"))

		message := latestSent(t, messenger)
		if message.text != adminDeniedText {
			t.Fatalf("error text = %q", message.text)
		}
		requireAdminEvent(t, observer, "user_search", "denied")
		if len(observer.events) != 1 || observer.events[0] != (observedCommand{"user", "user_error"}) {
			t.Fatalf("command events = %+v", observer.events)
		}
	})
}

func TestUserCardRenderingAndUnbanCallbacks(t *testing.T) {
	t.Parallel()

	ctx := context.Background()

	t.Run("banned card escapes and shows unban only", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, _, _ := newAdminTestHandler(t)
		apiClient.adminUserCard = &api.AdminUserCard{
			UserID:         42,
			Username:       "steve",
			RealName:       "Steve <Admin>",
			UUID:           "uuid",
			Role:           "user",
			RegisteredAt:   1797000000,
			LastLoginAt:    int64Ptr(1797429600),
			PlayTime:       151500,
			Murders:        18,
			Deaths:         7,
			TotalBansCount: 3,
			IsBanned:       true,
			BanReason:      stringPtr("Cheating <script>"),
			BanExpiresAt:   int64Ptr(1798036200),
			BannedBy:       stringPtr("root<mod>"),
			CanBan:         false,
			CanUnban:       true,
		}

		result := handler.HandleAdminUserCallback(ctx, 123, "view", "42")
		if result.Result != "success" {
			t.Fatalf("card result = %+v", result)
		}
		for _, want := range []string{
			"Карточка игрока <b>Steve &lt;Admin&gt;</b> (ID: 42)",
			"Роль: игрок",
			"Статус: Заблокирован",
			"Причина: Cheating &lt;script&gt;",
			"Блокировка: до",
			"Кем выдан: root&lt;mod&gt;",
			"Банов за всё время: 3",
			"Время в игре: 42 ч 5 мин",
			"Убийства: 18 · Смерти: 7",
		} {
			if !strings.Contains(result.Text, want) {
				t.Fatalf("card missing %q:\n%s", want, result.Text)
			}
		}
		if strings.Contains(result.Text, "<script>") || strings.Contains(result.Text, "<Admin>") {
			t.Fatalf("card was not escaped: %s", result.Text)
		}
		if !hasCallbackButton(result.Keyboard, "Разбанить", "adm:usr:unban:42") ||
			hasCallbackButton(result.Keyboard, "Забанить", "adm:usr:ban:42") ||
			!hasCallbackButton(result.Keyboard, "Обновить", "adm:usr:view:42") ||
			!hasCallbackButton(result.Keyboard, "В админ-меню", "adm:menu") {
			t.Fatalf("banned card keyboard = %+v", result.Keyboard)
		}
	})

	t.Run("active and self cards", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, _, _ := newAdminTestHandler(t)
		apiClient.adminUserCard = standardAdminCard()

		active := handler.HandleAdminUserCallback(ctx, 123, "view", "42")
		if !strings.Contains(active.Text, "Статус: Активен") ||
			!hasCallbackButton(active.Keyboard, "Забанить", "adm:usr:ban:42") ||
			hasCallbackButton(active.Keyboard, "Разбанить", "adm:usr:unban:42") {
			t.Fatalf("active card = %+v", active)
		}

		self := standardAdminCard()
		self.UserID = 123
		self.CanBan = false
		self.CanUnban = false
		apiClient.adminUserCard = self
		selfResult := handler.HandleAdminUserCallback(ctx, 123, "view", "123")
		if hasCallbackButton(selfResult.Keyboard, "Забанить", "adm:usr:ban:123") ||
			hasCallbackButton(selfResult.Keyboard, "Разбанить", "adm:usr:unban:123") ||
			!hasCallbackButton(selfResult.Keyboard, "Обновить", "adm:usr:view:123") {
			t.Fatalf("self card keyboard = %+v", selfResult.Keyboard)
		}
	})

	t.Run("invalid id and API errors", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, _, _ := newAdminTestHandler(t)
		stale := handler.HandleAdminUserCallback(ctx, 123, "view", "abc")
		if stale.Result != "user_error" || !strings.Contains(stale.Text, "устарела") {
			t.Fatalf("stale card = %+v", stale)
		}
		apiClient.adminUserCardErr = apiError(403, "FORBIDDEN", "forbidden")
		denied := handler.HandleAdminUserCallback(ctx, 123, "view", "42")
		if denied.Result != "user_error" || denied.Text != adminDeniedText {
			t.Fatalf("denied card = %+v", denied)
		}
		apiClient.adminUserCardErr = apiError(500, "INTERNAL_ERROR", "boom")
		failed := handler.HandleAdminUserCallback(ctx, 123, "view", "42")
		if failed.Result != "api_error" || !strings.Contains(failed.Text, "Временная ошибка") {
			t.Fatalf("failed card = %+v", failed)
		}
	})

	t.Run("unban confirm and success", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, observer, _ := newAdminTestHandler(t)
		apiClient.adminUserCard = &api.AdminUserCard{
			UserID: 42, Username: "steve", RealName: "Steve", Role: "user",
			IsBanned: true, CanBan: false, CanUnban: true,
		}

		confirm := handler.HandleAdminUserCallback(ctx, 123, "unban", "42")
		if confirm.Result != "success" ||
			!strings.Contains(confirm.Text, "Снять активную блокировку с игрока <b>Steve</b>?") ||
			!hasCallbackButton(confirm.Keyboard, "Да, разбанить", "adm:usr:unban_ok:42") ||
			!hasCallbackButton(confirm.Keyboard, "Отмена", "adm:usr:view:42") {
			t.Fatalf("unban confirm = %+v", confirm)
		}

		apiClient.unbanResponse = &api.AdminUnbanResponse{Success: true, Username: "steve", RemovedBansCount: 1}
		apiClient.adminUserCardAfterUnban = standardAdminCard()
		ok := handler.HandleAdminUserCallback(ctx, 123, "unban_ok", "42")
		if ok.Result != "success" || ok.AnswerText != "Игрок steve разбанен." ||
			!strings.Contains(ok.Text, "Статус: Активен") ||
			!hasCallbackButton(ok.Keyboard, "Забанить", "adm:usr:ban:42") {
			t.Fatalf("unban result = %+v", ok)
		}
		if apiClient.unbanCalls != 1 || apiClient.lastUnbanActor != 123 || apiClient.lastUnbanUser != 42 {
			t.Fatalf("unban calls=%d actor=%d user=%d", apiClient.unbanCalls, apiClient.lastUnbanActor, apiClient.lastUnbanUser)
		}
		requireAdminEvent(t, observer, "unban", "success")

		apiClient.adminUserCard = &api.AdminUserCard{UserID: 42, Username: "steve", CanUnban: false}
		cannot := handler.HandleAdminUserCallback(ctx, 123, "unban", "42")
		if cannot.Result != "user_error" || !strings.Contains(cannot.Text, "нельзя разбанить") {
			t.Fatalf("cannot unban = %+v", cannot)
		}
	})

	t.Run("unban error", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, observer, _ := newAdminTestHandler(t)
		apiClient.unbanErr = apiError(403, "FORBIDDEN", "forbidden")

		result := handler.HandleAdminUserCallback(ctx, 123, "unban_ok", "42")
		if result.Result != "user_error" || result.Text != adminDeniedText {
			t.Fatalf("unban error = %+v", result)
		}
		requireAdminEvent(t, observer, "unban", "denied")
	})
}

func TestBanFlowFiveStepsWithEvidence(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	handler, apiClient, messenger, observer, downloader := newAdminTestHandler(t)
	now := fixAdminClock(handler)
	apiClient.adminUserCard = standardAdminCard()
	apiClient.banReadFiles = true
	apiClient.banAdminResponse = &api.AdminBanResponse{Success: true, BanID: 88, Username: "steve"}
	apiClient.adminUserCardAfterBan = &api.AdminUserCard{
		UserID: 42, Username: "steve", RealName: "Steve", Role: "user",
		IsBanned: true, BanReason: stringPtr("Cheating in ranked matches"),
		BannedBy: stringPtr("skuf"), CanBan: false, CanUnban: true,
	}
	downloader.files["photo-1"] = "jpeg-bytes"
	downloader.files["doc-1"] = "log-bytes"

	start := handler.HandleAdminUserCallback(ctx, 123, "ban", "42")
	if start.Result != "success" || !strings.Contains(start.Text, "Шаг 2 из 5") {
		t.Fatalf("start screen = %+v", start)
	}
	for _, button := range []struct{ label, data string }{
		{"+1 час", "adm:ban:dur:1h"},
		{"+24 часа", "adm:ban:dur:24h"},
		{"+7 дней", "adm:ban:dur:7d"},
		{"+30 дней", "adm:ban:dur:30d"},
		{"Навсегда", "adm:ban:dur:perm"},
		{"Отмена", "adm:fsm:cancel"},
	} {
		if !hasCallbackButton(start.Keyboard, button.label, button.data) {
			t.Fatalf("duration screen missing %s/%s: %+v", button.label, button.data, start.Keyboard)
		}
	}
	if observer.fsmActive != 1 {
		t.Fatalf("gauge after start = %d", observer.fsmActive)
	}

	duration := handler.HandleAdminBanCallback(ctx, 123, "dur", "7d")
	if duration.Result != "success" || !strings.Contains(duration.Text, "Шаг 3 из 5") {
		t.Fatalf("reason prompt = %+v", duration)
	}
	state, ok := handler.adminFSM.Get(123, now)
	if !ok || state.Step != adminFSMBanReason ||
		state.ExpiresAt == nil || *state.ExpiresAt != now.Unix()+7*24*3600 {
		t.Fatalf("state after duration = %+v ok=%v", state, ok)
	}

	// Short reason keeps the session on step 3.
	handler.Default(ctx, nil, updateWithText("short"))
	if msg := latestSent(t, messenger); !strings.Contains(msg.text, "Отправьте причину блокировки текстом") {
		t.Fatalf("short reason error = %q", msg.text)
	}
	if afterShort, ok := handler.adminFSM.Get(123, now); !ok || afterShort.Step != adminFSMBanReason {
		t.Fatalf("state after short reason = %+v ok=%v", afterShort, ok)
	}

	handler.Default(ctx, nil, updateWithText("Cheating in ranked matches"))
	handler.Default(ctx, nil, updateWithPhoto("photo-1", 1024))
	if msg := latestSent(t, messenger); !strings.Contains(msg.text, "Принято файлов: 1 из 5") {
		t.Fatalf("first evidence screen = %q", msg.text)
	}
	handler.Default(ctx, nil, updateWithDocument("doc-1", "chat.log", 2048))
	if msg := latestSent(t, messenger); !strings.Contains(msg.text, "Принято файлов: 2 из 5") {
		t.Fatalf("second evidence screen = %q", msg.text)
	}
	// The same file_id in an album is ignored without adding a duplicate.
	handler.Default(ctx, nil, updateWithDocument("doc-1", "chat.log", 2048))
	if stateAfterDup, ok := handler.adminFSM.Get(123, now); !ok || len(stateAfterDup.Files) != 2 {
		t.Fatalf("duplicate changed files = %+v ok=%v", stateAfterDup.Files, ok)
	}

	done := handler.HandleAdminBanCallback(ctx, 123, "done_files", "")
	if done.Result != "success" || !strings.Contains(done.Text, "Подтверждение блокировки") {
		t.Fatalf("confirm screen = %+v", done)
	}
	for _, want := range []string{
		"Игрок: steve (ID: 42)",
		"Причина: Cheating in ranked matches",
		"Доказательства: 2 файла",
		"photo.jpg",
		"chat.log",
	} {
		if !strings.Contains(done.Text, want) {
			t.Fatalf("confirm screen missing %q:\n%s", want, done.Text)
		}
	}
	if !hasCallbackButton(done.Keyboard, "Подтвердить бан", "adm:ban:confirm") ||
		!hasCallbackButton(done.Keyboard, "Отмена", "adm:fsm:cancel") {
		t.Fatalf("confirm keyboard = %+v", done.Keyboard)
	}

	confirmed := handler.HandleAdminBanCallback(ctx, 123, "confirm", "")
	if confirmed.Result != "success" || confirmed.AnswerText != "Игрок steve забанен." {
		t.Fatalf("confirm result = %+v", confirmed)
	}
	if !strings.Contains(confirmed.Text, "Статус: Заблокирован") ||
		!hasCallbackButton(confirmed.Keyboard, "Разбанить", "adm:usr:unban:42") {
		t.Fatalf("post-ban card = %+v", confirmed)
	}
	if apiClient.banAdminCalls != 1 || apiClient.lastBanActor != 123 || apiClient.lastBanUser != 42 {
		t.Fatalf("ban calls=%d actor=%d user=%d", apiClient.banAdminCalls, apiClient.lastBanActor, apiClient.lastBanUser)
	}
	if apiClient.lastBanReason != "Cheating in ranked matches" {
		t.Fatalf("ban reason = %q", apiClient.lastBanReason)
	}
	if apiClient.lastBanExpiresAt == nil || *apiClient.lastBanExpiresAt != now.Unix()+7*24*3600 {
		t.Fatalf("ban expiresAt = %v", apiClient.lastBanExpiresAt)
	}
	if len(apiClient.lastBanFiles) != 2 ||
		apiClient.lastBanFiles[0].FileName != "photo.jpg" ||
		apiClient.lastBanFiles[1].FileName != "chat.log" {
		t.Fatalf("ban files = %+v", apiClient.lastBanFiles)
	}
	calls, maxes := downloader.snapshotCalls()
	if len(calls) != 2 || calls[0] != "photo-1" || calls[1] != "doc-1" {
		t.Fatalf("downloader calls = %+v", calls)
	}
	for _, max := range maxes {
		if max != adminMaxEvidenceFile {
			t.Fatalf("download limit = %d, want %d", max, adminMaxEvidenceFile)
		}
	}
	requireAdminEvent(t, observer, "ban", "success")
	if observer.fsmActive != 0 {
		t.Fatalf("gauge after ban = %d", observer.fsmActive)
	}
	if _, exists := handler.adminFSM.Get(123, now); exists {
		t.Fatal("FSM session must be removed after success")
	}
}

func TestBanStepValidationAndLimits(t *testing.T) {
	t.Parallel()

	ctx := context.Background()

	t.Run("duration presets", func(t *testing.T) {
		t.Parallel()
		now := int64(1_800_000_000)
		expires, label, ok := adminBanDuration("1h", now)
		if !ok || label != "+1 час" || expires == nil || *expires != now+3600 {
			t.Fatalf("1h = %v %q %v", expires, label, ok)
		}
		expires, label, ok = adminBanDuration("24h", now)
		if !ok || label != "+24 часа" || expires == nil || *expires != now+24*3600 {
			t.Fatalf("24h = %v %q %v", expires, label, ok)
		}
		expires, label, ok = adminBanDuration("30d", now)
		if !ok || label != "+30 дней" || expires == nil || *expires != now+30*24*3600 {
			t.Fatalf("30d = %v %q %v", expires, label, ok)
		}
		expires, label, ok = adminBanDuration("perm", now)
		if !ok || label != "Навсегда" || expires != nil {
			t.Fatalf("perm = %v %q %v", expires, label, ok)
		}
		if _, _, ok := adminBanDuration("bogus", now); ok {
			t.Fatal("bogus duration must be rejected")
		}
	})

	t.Run("reason and file validation", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
		fixAdminClock(handler)
		apiClient.adminUserCard = standardAdminCard()

		start := handler.HandleAdminUserCallback(ctx, 123, "ban", "42")
		if start.Result != "success" {
			t.Fatalf("start = %+v", start)
		}
		handler.HandleAdminBanCallback(ctx, 123, "dur", "perm")

		// Photo/document on step 3 is rejected and keeps the step.
		handler.Default(ctx, nil, updateWithPhoto("early-photo", 10))
		if msg := latestSent(t, messenger); !strings.Contains(msg.text, "Отправьте причину блокировки текстом") {
			t.Fatalf("reason photo error = %q", msg.text)
		}
		handler.Default(ctx, nil, updateWithText("Cheating in ranked matches"))

		beforeFiles, _ := handler.adminFSM.Get(123, handler.now())
		if beforeFiles.Step != adminFSMBanFiles {
			t.Fatalf("step = %v, want files", beforeFiles.Step)
		}
		doneEarly := handler.HandleAdminBanCallback(ctx, 123, "done_files", "")
		if doneEarly.Result != "user_error" || !strings.Contains(doneEarly.Text, "хотя бы один файл") {
			t.Fatalf("done without files = %+v", doneEarly)
		}

		handler.Default(ctx, nil, updateWithDocument("bad-name", "", 100))
		if msg := latestSent(t, messenger); !strings.Contains(msg.text, "имя и расширение") {
			t.Fatalf("missing name error = %q", msg.text)
		}
		handler.Default(ctx, nil, updateWithDocument("bad-ext", "virus.exe", 100))
		if msg := latestSent(t, messenger); !strings.Contains(msg.text, "Недопустимый формат") {
			t.Fatalf("bad extension error = %q", msg.text)
		}
		handler.Default(ctx, nil, updateWithDocument("huge-doc", "huge.log", adminMaxEvidenceFile+1))
		if msg := latestSent(t, messenger); !strings.Contains(msg.text, "лимит 10 МБ на файл") {
			t.Fatalf("huge document error = %q", msg.text)
		}
		handler.Default(ctx, nil, updateWithPhoto("huge-photo", adminMaxEvidenceFile+1))
		if msg := latestSent(t, messenger); !strings.Contains(msg.text, "лимит 10 МБ на файл") {
			t.Fatalf("huge photo error = %q", msg.text)
		}
		handler.Default(ctx, nil, updateWithSourceSticker("sticker-1"))
		if msg := latestSent(t, messenger); !strings.Contains(msg.text, "только фото или документ") {
			t.Fatalf("sticker error = %q", msg.text)
		}
		state, _ := handler.adminFSM.Get(123, handler.now())
		if len(state.Files) != 0 {
			t.Fatalf("invalid inputs added files: %+v", state.Files)
		}

		// Photo albums pick the largest size; duplicates do not add a second row.
		album := updateWithText("")
		album.Message.Photo = []models.PhotoSize{
			{FileID: "small", FileSize: 10, Width: 10, Height: 10},
			{FileID: "largest", FileSize: 2048, Width: 1920, Height: 1080},
		}
		handler.Default(ctx, nil, album)
		handler.Default(ctx, nil, album)
		state, _ = handler.adminFSM.Get(123, handler.now())
		if len(state.Files) != 1 || state.Files[0].FileID != "largest" ||
			state.Files[0].FileName != "photo.jpg" || state.Files[0].Size != 2048 {
			t.Fatalf("album state = %+v", state.Files)
		}
		if msg := latestSent(t, messenger); !strings.Contains(msg.text, "Принято файлов: 1 из 5") ||
			!hasCallbackButton(msg.keyboard, "Готово", "adm:ban:done_files") {
			t.Fatalf("evidence screen = %+v", msg)
		}
		if observer.fsmActive != 1 {
			t.Fatalf("gauge = %d", observer.fsmActive)
		}
	})

	t.Run("five file and forty megabyte limits", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, _, _ := newAdminTestHandler(t)
		fixAdminClock(handler)
		apiClient.adminUserCard = standardAdminCard()
		handler.HandleAdminUserCallback(ctx, 123, "ban", "42")
		handler.HandleAdminBanCallback(ctx, 123, "dur", "perm")
		handler.Default(ctx, nil, updateWithText("Cheating in ranked matches"))

		for i, id := range []string{"nine-1", "nine-2", "nine-3", "nine-4"} {
			handler.Default(ctx, nil, updateWithDocument(id, id+".log", 9*1024*1024))
			state, _ := handler.adminFSM.Get(123, handler.now())
			if len(state.Files) != i+1 {
				t.Fatalf("after %s files = %d, want %d", id, len(state.Files), i+1)
			}
		}
		handler.Default(ctx, nil, updateWithDocument("nine-5", "nine-5.log", 9*1024*1024))
		if msg := latestSent(t, messenger); !strings.Contains(msg.text, "40 МБ суммарно") {
			t.Fatalf("total limit error = %q", msg.text)
		}
		state, _ := handler.adminFSM.Get(123, handler.now())
		if len(state.Files) != 4 {
			t.Fatalf("over-total file was accepted: %+v", state.Files)
		}

		handler.Default(ctx, nil, updateWithDocument("tiny-5", "tiny-5.txt", 100))
		state, _ = handler.adminFSM.Get(123, handler.now())
		if len(state.Files) != 5 {
			t.Fatalf("fifth file files = %d, want 5", len(state.Files))
		}
		handler.Default(ctx, nil, updateWithDocument("tiny-6", "tiny-6.txt", 100))
		if msg := latestSent(t, messenger); !strings.Contains(msg.text, "лимит 5 файлов") {
			t.Fatalf("file count limit error = %q", msg.text)
		}
		state, _ = handler.adminFSM.Get(123, handler.now())
		if len(state.Files) != 5 {
			t.Fatalf("sixth file was accepted: %d", len(state.Files))
		}
	})
}

func updateWithSourceSticker(fileID string) *models.Update {
	update := updateWithText("")
	update.Message.Sticker = &models.Sticker{FileID: fileID}
	return update
}

func TestBanFailureResetsLockFSMAndGauge(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	const reason = "Cheating in ranked matches"

	t.Run("API error clears session and allows restart", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, observer, downloader := newAdminTestHandler(t)
		fixAdminClock(handler)
		downloader.files["photo-1"] = "jpeg"
		advanceBanToConfirm(t, handler, apiClient, reason)
		apiClient.banReadFiles = true
		apiClient.banAdminErr = apiError(403, "FORBIDDEN", "forbidden")

		result := handler.HandleAdminBanCallback(ctx, 123, "confirm", "")
		if result.Result != "user_error" || result.Text != adminDeniedText {
			t.Fatalf("failed ban result = %+v", result)
		}
		if _, exists := handler.adminFSM.Get(123, handler.now()); exists {
			t.Fatal("FSM session must be cleared on failure")
		}
		if observer.fsmActive != 0 {
			t.Fatalf("gauge after failure = %d, want 0", observer.fsmActive)
		}
		requireAdminEvent(t, observer, "ban", "denied")

		// A repeated tap on the old button must not send a second request.
		repeat := handler.HandleAdminBanCallback(ctx, 123, "confirm", "")
		if repeat.Result != "user_error" || !strings.Contains(repeat.Text, "Сессия истекла") {
			t.Fatalf("repeat after failure = %+v", repeat)
		}
		if apiClient.banAdminCalls != 1 {
			t.Fatalf("ban calls = %d, want 1", apiClient.banAdminCalls)
		}

		// Starting a new attempt works and updates the gauge again.
		apiClient.adminUserCard = standardAdminCard()
		restart := handler.HandleAdminUserCallback(ctx, 123, "ban", "42")
		if restart.Result != "success" || observer.fsmActive != 1 {
			t.Fatalf("restart = %+v gauge=%d", restart, observer.fsmActive)
		}
	})

	t.Run("nil response clears session", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, observer, _ := newAdminTestHandler(t)
		fixAdminClock(handler)
		advanceBanToConfirm(t, handler, apiClient, reason)
		apiClient.banAdminResponse = nil

		result := handler.HandleAdminBanCallback(ctx, 123, "confirm", "")
		if result.Result != "api_error" || !strings.Contains(result.Text, "Временная ошибка") {
			t.Fatalf("nil response result = %+v", result)
		}
		if _, exists := handler.adminFSM.Get(123, handler.now()); exists || observer.fsmActive != 0 {
			t.Fatalf("session=%v gauge=%d", exists, observer.fsmActive)
		}
		requireAdminEvent(t, observer, "ban", "api_error")
	})

	t.Run("missing downloader clears session", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, observer := newTestHandler()
		fixAdminClock(handler)
		advanceBanToConfirm(t, handler, apiClient, reason)

		result := handler.HandleAdminBanCallback(ctx, 123, "confirm", "")
		if result.Result != "api_error" || !strings.Contains(result.Text, "Не удалось скачать доказательства") {
			t.Fatalf("missing downloader = %+v", result)
		}
		if _, exists := handler.adminFSM.Get(123, handler.now()); exists || observer.fsmActive != 0 {
			t.Fatalf("session=%v gauge=%d", exists, observer.fsmActive)
		}
		requireAdminEvent(t, observer, "ban", "api_error")
	})

	t.Run("submitting guard rejects double confirm", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, observer, _ := newAdminTestHandler(t)
		fixAdminClock(handler)
		advanceBanToConfirm(t, handler, apiClient, reason)
		_, mutated := handler.adminFSM.Mutate(123, handler.now(), func(state *adminFSMState) bool {
			state.Submitting = true
			return true
		})
		if !mutated {
			t.Fatal("failed to set submitting flag")
		}

		result := handler.HandleAdminBanCallback(ctx, 123, "confirm", "")
		if !result.SkipEdit || result.Result != "user_error" ||
			!strings.Contains(result.AnswerText, "Бан уже отправляется") {
			t.Fatalf("double confirm = %+v", result)
		}
		if apiClient.banAdminCalls != 0 {
			t.Fatalf("ban calls = %d, want 0", apiClient.banAdminCalls)
		}
		if observer.fsmActive != 1 {
			t.Fatalf("gauge = %d, want 1 while submitting", observer.fsmActive)
		}
	})
}

func TestBanCancelAndFSMMutualExclusionWithSupport(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
	handler.ConfigureSupport(-100999, 0, 10*time.Minute, 777)
	apiClient.supportStatus = &api.SupportStatus{SupportEnabled: true}
	apiClient.adminUserCard = standardAdminCard()

	// Starting an admin ban clears an active support FSM.
	handler.supportState.setState(123, supportFSMAppend, 42, time.Minute, handler.now())
	startBan := handler.HandleAdminUserCallback(ctx, 123, "ban", "42")
	if startBan.Result != "success" {
		t.Fatalf("start ban = %+v", startBan)
	}
	if _, ok := handler.supportState.getState(123, handler.now()); ok {
		t.Fatal("support FSM must be cleared when admin FSM starts")
	}
	if observer.fsmActive != 1 {
		t.Fatalf("gauge = %d, want 1", observer.fsmActive)
	}

	// Starting a support FSM clears the admin FSM and its gauge.
	supportStart := handler.HandleSupportCallback(ctx, 123, "start", "")
	if supportStart.Result != "success" || !strings.Contains(supportStart.Text, "Опишите вашу проблему") {
		t.Fatalf("support start = %+v", supportStart)
	}
	if _, ok := handler.adminFSM.Get(123, handler.now()); ok {
		t.Fatal("admin FSM must be cleared when support FSM starts")
	}
	if state, ok := handler.supportState.getState(123, handler.now()); !ok || state.kind != supportFSMCreate {
		t.Fatalf("support state = %+v ok=%v", state, ok)
	}
	if observer.fsmActive != 0 {
		t.Fatalf("gauge after support start = %d, want 0", observer.fsmActive)
	}

	// /cancel clears both FSM kinds in a private chat.
	handler.adminFSM.Start(123, adminFSMState{Step: adminFSMBanReason, TargetUserID: 42}, handler.now())
	handler.supportState.setState(123, supportFSMCreate, 0, time.Minute, handler.now())
	handler.Cancel(ctx, nil, updateWithText("/cancel"))
	if _, ok := handler.adminFSM.Get(123, handler.now()); ok {
		t.Fatal("/cancel must clear admin FSM")
	}
	if _, ok := handler.supportState.getState(123, handler.now()); ok {
		t.Fatal("/cancel must clear support FSM")
	}
	if observer.fsmActive != 0 || latestSent(t, messenger).text != supportCancelDone {
		t.Fatalf("cancel gauge=%d message=%q", observer.fsmActive, latestSent(t, messenger).text)
	}

	// The inline cancel button also clears both and reports the gauge.
	handler.adminFSM.Start(123, adminFSMState{Step: adminFSMBanFiles, TargetUserID: 42}, handler.now())
	handler.supportState.setState(123, supportFSMAppend, 42, time.Minute, handler.now())
	cancelled := handler.HandleAdminBanCallback(ctx, 123, "cancel", "")
	if cancelled.Result != "success" || cancelled.Text != supportCancelDone {
		t.Fatalf("inline cancel = %+v", cancelled)
	}
	if _, ok := handler.adminFSM.Get(123, handler.now()); ok {
		t.Fatal("inline cancel must clear admin FSM")
	}
	if _, ok := handler.supportState.getState(123, handler.now()); ok {
		t.Fatal("inline cancel must clear support FSM")
	}
	if observer.fsmActive != 0 {
		t.Fatalf("gauge after inline cancel = %d, want 0", observer.fsmActive)
	}
}

func TestAdminFSMPrivateOnlyAndMediaOutsideFSM(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	handler, apiClient, messenger, observer, downloader := newAdminTestHandler(t)
	apiClient.adminUserCard = standardAdminCard()
	handler.HandleAdminUserCallback(ctx, 123, "ban", "42")
	handler.HandleAdminBanCallback(ctx, 123, "dur", "24h")

	// A group message never reaches the private admin FSM.
	handler.Default(ctx, nil, updateInGroup("Cheating in ranked matches"))
	state, ok := handler.adminFSM.Get(123, handler.now())
	if !ok || state.Step != adminFSMBanReason || state.Reason != "" {
		t.Fatalf("group message changed admin FSM: %+v", state)
	}

	// A private photo outside any FSM is rejected without downloading.
	handler.adminFSM.Clear(123, handler.now())
	handler.Default(ctx, nil, updateWithPhoto("photo-outside", 1024))
	if msg := latestSent(t, messenger); !strings.Contains(msg.text, "Неизвестная команда") {
		t.Fatalf("media outside FSM = %q", msg.text)
	}
	if calls, _ := downloader.snapshotCalls(); len(calls) != 0 {
		t.Fatalf("downloader was called outside FSM: %+v", calls)
	}
	if observer.fsmActive != 0 {
		t.Fatalf("gauge = %d", observer.fsmActive)
	}

	// Admin commands are ignored in group chats.
	apiClient.adminMe = &api.AdminMe{Role: "admin", Permissions: []string{"reports.view"}}
	before := len(messenger.messages)
	handler.Reports(ctx, nil, updateInGroup("/reports"))
	handler.Chat(ctx, nil, updateInGroup("/chat"))
	handler.Maintenance(ctx, nil, updateInGroup("/maintenance"))
	if len(messenger.messages) != before {
		t.Fatalf("group admin commands produced %d messages", len(messenger.messages)-before)
	}
}
