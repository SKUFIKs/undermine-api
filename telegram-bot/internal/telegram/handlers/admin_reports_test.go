package handlers

import (
	"context"
	"strings"
	"testing"
	"time"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

func reportPageFixture() *api.AdminReportPage {
	return &api.AdminReportPage{
		Items: []api.AdminReportListItem{{
			ID:         112,
			Username:   stringPtr("Steve <b>"),
			DeviceID:   "device-0123456789abcdef",
			Kind:       "minecraft",
			Title:      "Crash <script>",
			ServerName: stringPtr("Main"),
			Status:     "new",
			CreatedAt:  1797429900,
			FileCount:  2,
			TotalBytes: 2048,
		}},
		TotalCount: 7,
		Page:       1,
		PageSize:   5,
		TotalPages: 2,
	}
}

func reportDetailsFixture(status string) *api.AdminReportDetails {
	return &api.AdminReportDetails{
		ID:               112,
		Username:         stringPtr("Steve <b>"),
		DeviceID:         "device-0123456789abcdef",
		Kind:             "minecraft",
		Title:            "Crash <script>",
		Summary:          "Stack <trace>",
		MinecraftVersion: stringPtr("1.21.1"),
		Loader:           stringPtr("NeoForge"),
		ServerName:       stringPtr("Main & <Co>"),
		Os:               stringPtr("Windows <11>"),
		Status:           status,
		AdminNote:        stringPtr("Note <b>"),
		CreatedAt:        1797429900,
		Files: []api.AdminReportFile{
			{ID: 1, Kind: "launcher_log", FileName: "launcher <1>.log", Size: 2048},
			{ID: 2, Kind: "minecraft_crash", FileName: "crash.txt", Size: 48 * 1024},
		},
	}
}

func TestReportsListFiltersPaginationAndErrors(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
	apiClient.adminReports = reportPageFixture()

	handler.Reports(ctx, nil, updateWithText("/reports"))

	message := latestSent(t, messenger)
	for _, want := range []string{
		"Краш-репорты (Новые · стр. 1/2)",
		"#112 · Minecraft · Steve &lt;b&gt;",
		"Crash &lt;script&gt;",
	} {
		if !strings.Contains(message.text, want) {
			t.Fatalf("reports list missing %q:\n%s", want, message.text)
		}
	}
	if strings.Contains(message.text, "<script>") || strings.Contains(message.text, "Steve <b>") {
		t.Fatalf("reports list not escaped: %s", message.text)
	}
	for _, button := range []struct{ label, data string }{
		{"#112", "adm:rep:view:112"},
		{"Новые*", "adm:rep:list:new:1"},
		{"В работе", "adm:rep:list:investigating:1"},
		{"Все", "adm:rep:list:all:1"},
		{"→", "adm:rep:list:new:2"},
		{"В админ-меню", "adm:menu"},
	} {
		if !hasCallbackButton(message.keyboard, button.label, button.data) {
			t.Fatalf("reports list missing %s/%s: %+v", button.label, button.data, message.keyboard)
		}
	}
	if hasCallbackButton(message.keyboard, "←", "adm:rep:list:new:0") {
		t.Fatalf("first page must not have previous button: %+v", message.keyboard)
	}
	if apiClient.lastReportStatus != "new" || apiClient.lastReportPage != 1 || apiClient.lastReportPageSize != 5 {
		t.Fatalf("reports request status=%q page=%d size=%d", apiClient.lastReportStatus, apiClient.lastReportPage, apiClient.lastReportPageSize)
	}
	if len(observer.events) != 1 || observer.events[0] != (observedCommand{"reports", "success"}) {
		t.Fatalf("command events = %+v", observer.events)
	}

	filtered := handler.HandleAdminReportsCallback(ctx, 123, "list", "investigating:2")
	if filtered.Result != "success" || !strings.Contains(filtered.Text, "Краш-репорты (В работе · стр. 1/2)") {
		t.Fatalf("filtered screen = %+v", filtered)
	}
	if apiClient.lastReportStatus != "investigating" || apiClient.lastReportPage != 2 {
		t.Fatalf("filtered request status=%q page=%d", apiClient.lastReportStatus, apiClient.lastReportPage)
	}
	if !hasCallbackButton(filtered.Keyboard, "В работе*", "adm:rep:list:investigating:1") {
		t.Fatalf("filtered keyboard = %+v", filtered.Keyboard)
	}

	for _, arg := range []string{"bad", "new:0", "new:abc"} {
		invalid := handler.HandleAdminReportsCallback(ctx, 123, "list", arg)
		if invalid.Result != "user_error" || !strings.Contains(invalid.Text, "устарела") {
			t.Fatalf("invalid list arg %q result = %+v", arg, invalid)
		}
	}

	apiClient.adminReports = &api.AdminReportPage{Page: 1, PageSize: 5, TotalPages: 0}
	empty := handler.HandleAdminReportsCallback(ctx, 123, "list", "all:1")
	if empty.Result != "success" || !strings.Contains(empty.Text, "Отчётов в этом разделе нет") ||
		!strings.Contains(empty.Text, "стр. 1/1") {
		t.Fatalf("empty list = %+v", empty)
	}

	apiClient.adminReportsErr = apiError(403, "FORBIDDEN", "forbidden")
	denied := handler.HandleAdminReportsCallback(ctx, 123, "list", "new:1")
	if denied.Result != "user_error" || denied.Text != adminDeniedText {
		t.Fatalf("denied list = %+v", denied)
	}
}

func TestReportsCardHidesManageActionsWithoutPermission(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	handler, apiClient, _, _, _ := newAdminTestHandler(t)
	apiClient.adminReport = reportDetailsFixture("resolved")
	apiClient.adminMe = &api.AdminMe{
		Role:        "moderator",
		Permissions: []string{"reports.view"},
	}

	viewOnly := handler.HandleAdminReportsCallback(ctx, 123, "view", "112")
	if viewOnly.Result != "success" {
		t.Fatalf("view result = %+v", viewOnly)
	}
	for _, want := range []string{
		"Краш-репорт #112 [resolved]",
		"Игрок: Steve &lt;b&gt;",
		"Сервер: Main &amp; &lt;Co&gt;",
		"Версия: 1.21.1 (NeoForge)",
		"ОС: Windows &lt;11&gt;",
		"Заголовок: Crash &lt;script&gt;",
		"Описание: Stack &lt;trace&gt;",
		"launcher &lt;1&gt;.log (2.0 КБ)",
		"crash.txt (48.0 КБ)",
		"Заметка админа: Note &lt;b&gt;",
	} {
		if !strings.Contains(viewOnly.Text, want) {
			t.Fatalf("report card missing %q:\n%s", want, viewOnly.Text)
		}
	}
	if strings.Contains(viewOnly.Text, "<script>") || strings.Contains(viewOnly.Text, "<trace>") ||
		strings.Contains(viewOnly.Text, "Note <b>") {
		t.Fatalf("report card not escaped:\n%s", viewOnly.Text)
	}
	if hasCallbackButton(viewOnly.Keyboard, "Взять в работу", "adm:rep:st:112:inv") ||
		hasCallbackButton(viewOnly.Keyboard, "Решён", "adm:rep:st:112:res") ||
		hasCallbackButton(viewOnly.Keyboard, "Добавить заметку", "adm:rep:note:112") ||
		hasCallbackButton(viewOnly.Keyboard, "Ответить игроку", "adm:rep:reply:112") {
		t.Fatalf("view-only card must hide manage actions: %+v", viewOnly.Keyboard)
	}
	if !hasCallbackButton(viewOnly.Keyboard, "К списку", "adm:rep:list:new:1") ||
		!hasCallbackButton(viewOnly.Keyboard, "В админ-меню", "adm:menu") {
		t.Fatalf("view-only navigation buttons = %+v", viewOnly.Keyboard)
	}

	apiClient.adminMe = &api.AdminMe{
		Role:        "admin",
		Permissions: []string{"reports.view", "reports.manage"},
	}
	manage := handler.HandleAdminReportsCallback(ctx, 123, "view", "112")
	for _, button := range []struct{ label, data string }{
		{"Взять в работу", "adm:rep:st:112:inv"},
		{"Решён", "adm:rep:st:112:res"},
		{"Добавить заметку", "adm:rep:note:112"},
		{"Ответить игроку", "adm:rep:reply:112"},
	} {
		if !hasCallbackButton(manage.Keyboard, button.label, button.data) {
			t.Fatalf("manage card missing %s/%s: %+v", button.label, button.data, manage.Keyboard)
		}
	}

	stale := handler.HandleAdminReportsCallback(ctx, 123, "view", "not-an-id")
	if stale.Result != "user_error" || !strings.Contains(stale.Text, "устарела") {
		t.Fatalf("stale view = %+v", stale)
	}

	apiClient.adminReportErr = apiError(404, "REPORT_NOT_FOUND", "missing")
	missing := handler.HandleAdminReportsCallback(ctx, 123, "view", "999")
	if missing.Result != "api_error" || !strings.Contains(missing.Text, "Временная ошибка") {
		t.Fatalf("missing report = %+v", missing)
	}
}

func TestReportsStatusUpdateMetrics(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	handler, apiClient, _, observer, _ := newAdminTestHandler(t)
	updated := reportDetailsFixture("resolved")
	apiClient.updatedAdminReport = updated

	result := handler.HandleAdminReportsCallback(ctx, 123, "st", "112:res")
	if result.Result != "success" ||
		!strings.Contains(result.Text, "Краш-репорт #112 [resolved]") ||
		result.AnswerText != "Статус отчёта обновлён." {
		t.Fatalf("status update = %+v", result)
	}
	if apiClient.lastReportID != 112 || apiClient.lastUpdateReportRequest.Status == nil ||
		*apiClient.lastUpdateReportRequest.Status != "resolved" ||
		apiClient.lastUpdateReportRequest.AdminNote != nil {
		t.Fatalf("update request = %+v", apiClient.lastUpdateReportRequest)
	}
	requireAdminEvent(t, observer, "report_status", "success")

	apiClient.updateAdminReportErr = apiError(403, "FORBIDDEN", "forbidden")
	denied := handler.HandleAdminReportsCallback(ctx, 123, "st", "112:inv")
	if denied.Result != "user_error" || denied.Text != adminDeniedText {
		t.Fatalf("status denied = %+v", denied)
	}
	requireAdminEvent(t, observer, "report_status", "denied")

	stale := handler.HandleAdminReportsCallback(ctx, 123, "st", "oops:res")
	if stale.Result != "user_error" || !strings.Contains(stale.Text, "устарела") {
		t.Fatalf("stale status = %+v", stale)
	}
	unknown := handler.HandleAdminReportsCallback(ctx, 123, "st", "112:other")
	if unknown.Result != "user_error" || !strings.Contains(unknown.Text, "устарела") {
		t.Fatalf("unknown status = %+v", unknown)
	}
}

func TestReportsNoteFSM(t *testing.T) {
	t.Parallel()

	ctx := context.Background()

	t.Run("valid note updates report", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
		fixAdminClock(handler)
		apiClient.adminMe = &api.AdminMe{
			Role:        "moderator",
			Permissions: []string{"reports.view", "reports.manage"},
		}
		apiClient.updatedAdminReport = reportDetailsFixture("investigating")
		apiClient.updatedAdminReport.AdminNote = stringPtr("Verified crash")
		handler.supportState.setState(123, supportFSMCreate, 0, time.Minute, handler.now())

		start := handler.HandleAdminReportsCallback(ctx, 123, "note", "112")
		if start.Result != "success" ||
			!strings.Contains(start.Text, "Добавление заметки к репорту #112") ||
			!hasCallbackButton(start.Keyboard, "Отмена", "adm:fsm:cancel") {
			t.Fatalf("note prompt = %+v", start)
		}
		if _, ok := handler.supportState.getState(123, handler.now()); ok {
			t.Fatal("support FSM must be cleared when report note FSM starts")
		}
		if state, ok := handler.adminFSM.Get(123, handler.now()); !ok || state.Step != adminFSMReportNote {
			t.Fatalf("note FSM state = %+v ok=%v", state, ok)
		}
		if observer.fsmActive != 1 {
			t.Fatalf("gauge = %d, want 1", observer.fsmActive)
		}

		handler.Default(ctx, nil, updateWithText(strings.Repeat("x", 1001)))
		if msg := latestSent(t, messenger); !strings.Contains(msg.text, "Отправьте заметку текстом") {
			t.Fatalf("long note error = %q", msg.text)
		}
		if _, ok := handler.adminFSM.Get(123, handler.now()); !ok {
			t.Fatal("note session must remain active after validation error")
		}
		handler.Default(ctx, nil, updateWithPhoto("note-photo", 10))
		if msg := latestSent(t, messenger); !strings.Contains(msg.text, "Отправьте заметку текстом") {
			t.Fatalf("media note error = %q", msg.text)
		}

		handler.Default(ctx, nil, updateWithText("  Verified crash  "))
		if state, ok := handler.adminFSM.Get(123, handler.now()); ok || observer.fsmActive != 0 {
			t.Fatalf("note session after success = %+v gauge=%d", state, observer.fsmActive)
		}
		if apiClient.updateAdminReportCalls != 1 ||
			apiClient.lastUpdateReportRequest.AdminNote == nil ||
			*apiClient.lastUpdateReportRequest.AdminNote != "Verified crash" ||
			apiClient.lastUpdateReportRequest.Status != nil {
			t.Fatalf("note update request = %+v", apiClient.lastUpdateReportRequest)
		}
		msg := latestSent(t, messenger)
		if !strings.Contains(msg.text, "Краш-репорт #112 [investigating]") ||
			!strings.Contains(msg.text, "Заметка админа: Verified crash") {
			t.Fatalf("note result card = %q", msg.text)
		}
		requireAdminEvent(t, observer, "report_note", "success")
	})

	t.Run("note API failure clears session", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
		fixAdminClock(handler)
		apiClient.adminMe = &api.AdminMe{
			Role:        "moderator",
			Permissions: []string{"reports.view", "reports.manage"},
		}
		handler.HandleAdminReportsCallback(ctx, 123, "note", "112")
		apiClient.updateAdminReportErr = apiError(403, "FORBIDDEN", "forbidden")

		handler.Default(ctx, nil, updateWithText("Verified crash"))

		if _, ok := handler.adminFSM.Get(123, handler.now()); ok || observer.fsmActive != 0 {
			t.Fatalf("session after failure = ok=%v gauge=%d", ok, observer.fsmActive)
		}
		if msg := latestSent(t, messenger); msg.text != adminDeniedText {
			t.Fatalf("note error text = %q", msg.text)
		}
		requireAdminEvent(t, observer, "report_note", "denied")
	})

	t.Run("note requires reports.manage", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, observer, _ := newAdminTestHandler(t)
		fixAdminClock(handler)
		apiClient.adminMe = &api.AdminMe{
			Role:        "moderator",
			Permissions: []string{"reports.view"},
		}

		result := handler.HandleAdminReportsCallback(ctx, 123, "note", "112")
		if result.Result != "user_error" || result.Text != adminDeniedText {
			t.Fatalf("note denied = %+v", result)
		}
		if _, ok := handler.adminFSM.Get(123, handler.now()); ok || observer.fsmActive != 0 {
			t.Fatalf("denied note started FSM: ok=%v gauge=%d", ok, observer.fsmActive)
		}
	})

	t.Run("reports API denial", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
		apiClient.adminReportsErr = apiError(403, "FORBIDDEN", "forbidden")

		handler.Reports(ctx, nil, updateWithText("/reports"))

		if msg := latestSent(t, messenger); msg.text != adminDeniedText {
			t.Fatalf("reports denial text = %q", msg.text)
		}
		if len(observer.events) != 1 || observer.events[0] != (observedCommand{"reports", "user_error"}) {
			t.Fatalf("command events = %+v", observer.events)
		}
	})
}

func TestReportsReplyFSM(t *testing.T) {
	t.Parallel()

	ctx := context.Background()

	t.Run("valid reply updates report", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
		fixAdminClock(handler)
		apiClient.adminMe = &api.AdminMe{
			Role:        "moderator",
			Permissions: []string{"reports.view", "reports.manage"},
		}
		apiClient.updatedAdminReport = reportDetailsFixture("investigating")
		apiClient.updatedAdminReport.AdminReply = stringPtr("We fixed it <soon>")
		handler.supportState.setState(123, supportFSMCreate, 0, time.Minute, handler.now())

		start := handler.HandleAdminReportsCallback(ctx, 123, "reply", "112")
		if start.Result != "success" ||
			!strings.Contains(start.Text, "Ответ игроку по краш-репорту #112") ||
			!strings.Contains(start.Text, "от 1 до 2000 символов") ||
			!hasCallbackButton(start.Keyboard, "Отмена", "adm:fsm:cancel") {
			t.Fatalf("reply prompt = %+v", start)
		}
		if _, ok := handler.supportState.getState(123, handler.now()); ok {
			t.Fatal("support FSM must be cleared when report reply FSM starts")
		}
		if state, ok := handler.adminFSM.Get(123, handler.now()); !ok ||
			state.Step != adminFSMReportReply || state.ReportID != 112 {
			t.Fatalf("reply FSM state = %+v ok=%v", state, ok)
		}
		if observer.fsmActive != 1 {
			t.Fatalf("gauge = %d, want 1", observer.fsmActive)
		}

		for _, update := range []*models.Update{
			updateWithText(""),
			updateWithText(strings.Repeat("x", 2001)),
			updateWithPhoto("reply-photo", 10),
			updateWithDocument("reply-doc", "reply.txt", 10),
		} {
			handler.Default(ctx, nil, update)
			if msg := latestSent(t, messenger); !strings.Contains(
				msg.text,
				"Отправьте ответ игроку текстом от 1 до 2000 символов.",
			) {
				t.Fatalf("reply validation error = %q", msg.text)
			}
			if state, ok := handler.adminFSM.Get(123, handler.now()); !ok ||
				state.Step != adminFSMReportReply {
				t.Fatalf("reply session after validation error = %+v ok=%v", state, ok)
			}
		}
		if apiClient.updateAdminReportCalls != 0 {
			t.Fatalf("validation errors must not call API: calls=%d", apiClient.updateAdminReportCalls)
		}

		handler.Default(ctx, nil, updateWithText("  We fixed it <soon>  "))
		if state, ok := handler.adminFSM.Get(123, handler.now()); ok || observer.fsmActive != 0 {
			t.Fatalf("reply session after success = %+v gauge=%d", state, observer.fsmActive)
		}
		if apiClient.updateAdminReportCalls != 1 ||
			apiClient.lastReportID != 112 ||
			apiClient.lastUpdateReportRequest.AdminReply == nil ||
			*apiClient.lastUpdateReportRequest.AdminReply != "We fixed it <soon>" ||
			apiClient.lastUpdateReportRequest.Status != nil ||
			apiClient.lastUpdateReportRequest.AdminNote != nil {
			t.Fatalf("reply update request = %+v", apiClient.lastUpdateReportRequest)
		}
		msg := latestSent(t, messenger)
		if !strings.Contains(msg.text, "Краш-репорт #112 [investigating]") ||
			!strings.Contains(msg.text, "Ответ игроку: We fixed it &lt;soon&gt;") ||
			strings.Contains(msg.text, "We fixed it <soon>") {
			t.Fatalf("reply result card = %q", msg.text)
		}
		requireAdminEvent(t, observer, "report_reply", "success")
	})

	t.Run("reply API failure clears session", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
		fixAdminClock(handler)
		apiClient.adminMe = &api.AdminMe{
			Role:        "moderator",
			Permissions: []string{"reports.view", "reports.manage"},
		}
		handler.HandleAdminReportsCallback(ctx, 123, "reply", "112")
		apiClient.updateAdminReportErr = apiError(403, "FORBIDDEN", "forbidden")

		handler.Default(ctx, nil, updateWithText("Ответ игроку"))

		if _, ok := handler.adminFSM.Get(123, handler.now()); ok || observer.fsmActive != 0 {
			t.Fatalf("session after failure = ok=%v gauge=%d", ok, observer.fsmActive)
		}
		if msg := latestSent(t, messenger); msg.text != adminDeniedText {
			t.Fatalf("reply error text = %q", msg.text)
		}
		requireAdminEvent(t, observer, "report_reply", "denied")
	})

	t.Run("reply requires reports.manage", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, observer, _ := newAdminTestHandler(t)
		fixAdminClock(handler)
		apiClient.adminMe = &api.AdminMe{
			Role:        "moderator",
			Permissions: []string{"reports.view"},
		}

		result := handler.HandleAdminReportsCallback(ctx, 123, "reply", "112")
		if result.Result != "user_error" || result.Text != adminDeniedText {
			t.Fatalf("reply denied = %+v", result)
		}
		if _, ok := handler.adminFSM.Get(123, handler.now()); ok || observer.fsmActive != 0 {
			t.Fatalf("denied reply started FSM: ok=%v gauge=%d", ok, observer.fsmActive)
		}
		requireAdminEvent(t, observer, "report_reply", "denied")
	})

	t.Run("reply rechecks permission and stale state", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, observer, _ := newAdminTestHandler(t)
		fixAdminClock(handler)
		apiClient.adminMe = &api.AdminMe{
			Role:        "moderator",
			Permissions: []string{"reports.view", "reports.manage"},
		}
		handler.HandleAdminReportsCallback(ctx, 123, "reply", "112")
		apiClient.adminMe = &api.AdminMe{
			Role:        "moderator",
			Permissions: []string{"reports.view"},
		}

		handler.Default(ctx, nil, updateWithText("Ответ игроку"))

		if apiClient.updateAdminReportCalls != 0 {
			t.Fatalf("denied reply called API: calls=%d", apiClient.updateAdminReportCalls)
		}
		if _, ok := handler.adminFSM.Get(123, handler.now()); ok || observer.fsmActive != 0 {
			t.Fatalf("denied reply kept session: ok=%v gauge=%d", ok, observer.fsmActive)
		}
		if msg := latestSent(t, messenger); msg.text != adminDeniedText {
			t.Fatalf("reply permission error = %q", msg.text)
		}

		apiClient.adminMe = &api.AdminMe{
			Role:        "moderator",
			Permissions: []string{"reports.view", "reports.manage"},
		}
		handler.handleAdminReportReplyMessage(
			ctx,
			updateWithText("Ответ игроку").Message,
			adminFSMState{Step: adminFSMReportReply, ReportID: 112},
		)
		if apiClient.updateAdminReportCalls != 0 {
			t.Fatalf("stale reply called API: calls=%d", apiClient.updateAdminReportCalls)
		}
		if msg := latestSent(t, messenger); !strings.Contains(msg.text, "Сессия истекла") {
			t.Fatalf("stale reply error = %q", msg.text)
		}
	})

	t.Run("cancel clears reply session", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, _, observer, _ := newAdminTestHandler(t)
		fixAdminClock(handler)
		apiClient.adminMe = &api.AdminMe{
			Role:        "moderator",
			Permissions: []string{"reports.view", "reports.manage"},
		}
		handler.HandleAdminReportsCallback(ctx, 123, "reply", "112")

		cancelled := handler.HandleAdminBanCallback(ctx, 123, "cancel", "")
		if cancelled.Result != "success" || cancelled.Text != supportCancelDone {
			t.Fatalf("cancel reply = %+v", cancelled)
		}
		if _, ok := handler.adminFSM.Get(123, handler.now()); ok || observer.fsmActive != 0 {
			t.Fatalf("cancel kept reply session: ok=%v gauge=%d", ok, observer.fsmActive)
		}
		handler.Default(ctx, nil, updateWithText("Поздний ответ"))
		if apiClient.updateAdminReportCalls != 0 {
			t.Fatalf("cancelled reply called API: calls=%d", apiClient.updateAdminReportCalls)
		}
	})
}
