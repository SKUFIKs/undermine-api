package telegram

import (
	"bytes"
	"context"
	"errors"
	"log/slog"
	"net/http/httptest"
	"strings"
	"testing"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/metrics"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/telegram/handlers"
)

type answerRecord struct {
	callbackID string
	text       string
	alert      bool
}

type editRecord struct {
	chatID    int64
	messageID int
	text      string
	keyboard  *models.InlineKeyboardMarkup
}

type sendRecord struct {
	chatID   int64
	text     string
	keyboard *models.InlineKeyboardMarkup
}

type fakeCallbackMessenger struct {
	answers []answerRecord
	edits   []editRecord
	sends   []sendRecord

	answerErr error
	editErr   error
	sendErr   error
}

func (f *fakeCallbackMessenger) AnswerCallbackQuery(
	_ context.Context,
	callbackID string,
	text string,
	alert bool,
) error {
	f.answers = append(f.answers, answerRecord{callbackID: callbackID, text: text, alert: alert})
	return f.answerErr
}

func (f *fakeCallbackMessenger) EditMessage(
	_ context.Context,
	chatID int64,
	messageID int,
	text string,
	keyboard *models.InlineKeyboardMarkup,
) error {
	f.edits = append(f.edits, editRecord{chatID: chatID, messageID: messageID, text: text, keyboard: keyboard})
	return f.editErr
}

func (f *fakeCallbackMessenger) SendMessageWithKeyboard(
	_ context.Context,
	chatID int64,
	text string,
	keyboard *models.InlineKeyboardMarkup,
) error {
	f.sends = append(f.sends, sendRecord{chatID: chatID, text: text, keyboard: keyboard})
	return f.sendErr
}

func routerCallbackUpdate(data string) *models.Update {
	return &models.Update{
		ID: 7,
		CallbackQuery: &models.CallbackQuery{
			ID:   "callback-7",
			From: models.User{ID: 123, Username: "skuf"},
			Message: models.MaybeInaccessibleMessage{
				Type: models.MaybeInaccessibleMessageTypeMessage,
				Message: &models.Message{
					ID:   25,
					Chat: models.Chat{ID: 42, Type: models.ChatTypePrivate},
				},
			},
			Data: data,
		},
	}
}

func TestParseCallbackRoute(t *testing.T) {
	t.Parallel()

	valid := []struct {
		data   string
		module string
		action string
		arg    string
		labelA string
		labelB string
	}{
		{"dl:open", "dl", "open", "", "dl", "open"},
		{"dl:os:windows", "dl", "os", "windows", "dl", "windows"},
		{"dl:os:macos_arm64", "dl", "os", "macos_arm64", "dl", "macos_arm64"},
		{"dl:os:clean_build", "dl", "os", "clean_build", "dl", "clean_build"},
		{"dl:cb:0", "dl", "cb", "0", "dl", "cb"},
		{"adm:dl:view", "adm", "dl", "view", "adm", "view"},
		{"adm:dl:ask:on", "adm", "dl", "ask:on", "adm", "ask_on"},
		{"adm:dl:set:off", "adm", "dl", "set:off", "adm", "set_off"},
		{"profile:open", "profile", "open", "", "profile", "open"},
		{"servers:open", "servers", "open", "", "servers", "open"},
		{"servers:refresh", "servers", "refresh", "", "servers", "refresh"},
		{"notify:open", "notify", "open", "", "notify", "open"},
		{"notify:toggle:login_new_ip", "notify", "toggle", "login_new_ip", "notify", "toggle"},
		{"notify:toggle:password_changed", "notify", "toggle", "password_changed", "notify", "toggle"},
		{"notify:toggle:ban_events", "notify", "toggle", "ban_events", "notify", "toggle"},
		{"adm:menu", "adm", "menu", "", "adm", "menu"},
		{"adm:close", "adm", "close", "", "adm", "close"},
		{"adm:rep:list:new:1", "adm", "rep", "list:new:1", "adm", "rep"},
		{"adm:rep:st:42:inv", "adm", "rep", "st:42:inv", "adm", "rep"},
		{"adm:rep:reply:42", "adm", "rep", "reply:42", "adm", "rep"},
		{"adm:usr:search", "adm", "usr", "search", "adm", "usr"},
		{"adm:usr:view:42", "adm", "usr", "view:42", "adm", "usr"},
		{"adm:ban:dur:1h", "adm", "ban", "dur:1h", "adm", "ban"},
		{"adm:fsm:cancel", "adm", "fsm", "cancel", "adm", "fsm"},
		{"adm:chat:srv:7:2", "adm", "chat", "srv:7:2", "adm", "chat"},
		{"adm:mnt:ask:on", "adm", "mnt", "ask:on", "adm", "mnt"},
		{"unlink:ask", "unlink", "ask", "", "unlink", "ask"},
		{"unlink:confirm", "unlink", "confirm", "", "unlink", "confirm"},
		{"unlink:cancel", "unlink", "cancel", "", "unlink", "cancel"},
	}

	for _, test := range valid {
		route, ok := ParseCallbackRoute(test.data)
		if !ok {
			t.Fatalf("ParseCallbackRoute(%q) failed", test.data)
		}
		if route.Module != test.module || route.Action != test.action || route.Arg != test.arg {
			t.Fatalf("route(%q) = %+v", test.data, route)
		}
		module, action := route.MetricLabels()
		if module != test.labelA || action != test.labelB {
			t.Fatalf("labels(%q) = %q/%q, want %q/%q", test.data, module, action, test.labelA, test.labelB)
		}
	}

	invalid := []string{
		"",
		"no-colon",
		":open",
		"dl:",
		"dl::open",
		"a:b:c:d:e:f",
		"dl:os:windows\n",
		"dl:os:windows ",
		"dl:os:windows" + strings.Repeat("x", 60),
		"dl:os:окна",
	}
	for _, data := range invalid {
		if route, ok := ParseCallbackRoute(data); ok {
			t.Fatalf("ParseCallbackRoute(%q) = %+v, want invalid", data, route)
		}
	}

	module, action := CallbackRoute{Module: "notify", Action: "toggle", Arg: "raw-secret"}.MetricLabels()
	if module != "unknown" || action != "unknown" {
		t.Fatalf("invalid notify toggle labels = %q/%q, want unknown/unknown", module, action)
	}

	module, action = CallbackRoute{Module: "dl", Action: "raw-secret"}.MetricLabels()
	if module != "unknown" || action != "unknown" {
		t.Fatalf("unknown route labels = %q/%q", module, action)
	}
}

func TestAdminDynamicCallbackRoutes(t *testing.T) {
	t.Parallel()

	handler := handlers.New(nil, nil, discardLogger(), nil)
	router := newCallbackRouter(handler, &fakeCallbackMessenger{}, metrics.New(), discardLogger(), nil)

	for _, data := range []string{
		"adm:menu", "adm:close", "adm:usr:search", "adm:ban:done_files", "adm:ban:confirm",
		"adm:fsm:cancel", "adm:chat:pick", "adm:mnt:view",
	} {
		if _, ok := router.routes[data]; !ok {
			t.Fatalf("static admin route %q is not registered", data)
		}
	}

	valid := []struct {
		data   string
		action string
	}{
		{"adm:rep:list:new:1", "rep"},
		{"adm:rep:list:investigating:12", "rep"},
		{"adm:rep:list:all:1", "rep"},
		{"adm:rep:view:42", "rep"},
		{"adm:rep:st:42:inv", "rep"},
		{"adm:rep:st:42:res", "rep"},
		{"adm:rep:note:42", "rep"},
		{"adm:rep:reply:42", "rep"},
		{"adm:usr:view:42", "usr"},
		{"adm:usr:ban:42", "usr"},
		{"adm:usr:unban:42", "usr"},
		{"adm:usr:unban_ok:42", "usr"},
		{"adm:ban:dur:1h", "ban"},
		{"adm:ban:dur:perm", "ban"},
		{"adm:chat:srv:7:2", "chat"},
		{"adm:mnt:ask:on", "mnt"},
		{"adm:mnt:set:off", "mnt"},
	}
	for _, test := range valid {
		route, ok := ParseCallbackRoute(test.data)
		if !ok {
			t.Fatalf("ParseCallbackRoute(%q) failed", test.data)
		}
		entry, matched := router.matchAdminRoute(route, nil)
		if !matched || entry.module != "adm" || entry.action != test.action || entry.run == nil {
			t.Fatalf("matchAdminRoute(%q) = %+v matched=%v", test.data, entry, matched)
		}
	}

	for _, data := range []string{
		"adm:rep:list:bad:1",
		"adm:rep:list:new:0",
		"adm:rep:st:42:weird",
		"adm:rep:view:abc",
		"adm:rep:reply:abc",
		"adm:rep:reply:0",
		"adm:usr:view:abc",
		"adm:usr:unban_ok:-1",
		"adm:ban:dur:2h",
		"adm:chat:srv:abc:1",
		"adm:mnt:ask:maybe",
		"adm:mnt:set:on:extra",
	} {
		route, ok := ParseCallbackRoute(data)
		if !ok {
			continue
		}
		if entry, matched := router.matchAdminRoute(route, nil); matched {
			t.Fatalf("matchAdminRoute(%q) unexpectedly matched %+v", data, entry)
		}
	}
}

func TestApplicationCallbackRoutesAndMetricLabels(t *testing.T) {
	t.Parallel()

	valid := []struct {
		data   string
		action string
		arg    string
		label  string
	}{
		{"app:list", "list", "", "list"},
		{"app:list:survey", "list", "survey", "list"},
		{"app:list:recruitment", "list", "recruitment", "list"},
		{"app:open:7", "open", "7", "open"},
		{"app:start:7", "start", "7", "start"},
		{"app:ans:0:1", "ans", "0:1", "ans"},
		{"app:tog:12:34", "tog", "12:34", "tog"},
		{"app:rat:0:5", "rat", "0:5", "rat"},
		{"app:done:0", "done", "0", "done"},
		{"app:back", "back", "", "back"},
		{"app:skip", "skip", "", "skip"},
		{"app:cancel", "cancel", "", "cancel"},
		{"app:submit", "submit", "", "submit"},
		{"app:restart", "restart", "", "restart"},
		{"app:wd_ask:55", "wd_ask", "55", "wd_ask"},
		{"app:wd_ok:55", "wd_ok", "55", "wd_ok"},
	}
	for _, test := range valid {
		route, ok := ParseCallbackRoute(test.data)
		if !ok {
			t.Fatalf("ParseCallbackRoute(%q) failed", test.data)
		}
		if route.Action != test.action || route.Arg != test.arg {
			t.Fatalf("route(%q) = %+v", test.data, route)
		}
		module, action := route.MetricLabels()
		if module != "app" || action != test.label {
			t.Fatalf("labels(%q) = %q/%q", test.data, module, action)
		}
		if len(test.data) > maxCallbackDataBytes {
			t.Fatalf("callback %q exceeds 64 bytes", test.data)
		}
	}

	for _, data := range []string{
		"app:open:abc",
		"app:list:unknown",
		"app:start:0",
		"app:ans:0",
		"app:ans:a:1",
		"app:rat:0",
		"app:rat:a:5",
		"app:done:-1",
		"app:wd_ok:api",
	} {
		route, ok := ParseCallbackRoute(data)
		if !ok {
			continue
		}
		module, action := route.MetricLabels()
		if module != "unknown" || action != "unknown" {
			t.Fatalf("invalid application route %q labels = %q/%q", data, module, action)
		}
	}

	handler := handlers.New(nil, nil, discardLogger(), nil)
	router := newCallbackRouter(handler, &fakeCallbackMessenger{}, metrics.New(), discardLogger(), nil)
	for _, data := range []string{
		"app:list", "app:back", "app:skip", "app:cancel", "app:submit", "app:restart",
	} {
		if _, ok := router.routes[data]; !ok {
			t.Fatalf("static application route %q is not registered", data)
		}
	}
	for _, data := range []string{
		"app:list:survey", "app:list:recruitment",
		"app:open:7", "app:start:7", "app:ans:0:1", "app:tog:0:1", "app:rat:0:5",
		"app:done:0", "app:wd_ask:55", "app:wd_ok:55",
	} {
		route, ok := ParseCallbackRoute(data)
		if !ok {
			t.Fatalf("ParseCallbackRoute(%q) failed", data)
		}
		entry, matched := router.matchApplicationRoute(route)
		if !matched || entry.module != "app" || entry.run == nil {
			t.Fatalf("matchApplicationRoute(%q) = %+v matched=%v", data, entry, matched)
		}
	}
	for _, data := range []string{
		"app:open:abc", "app:ans:0", "app:done:-1", "app:wd_ask:0", "app:rat:0",
	} {
		route, ok := ParseCallbackRoute(data)
		if !ok {
			continue
		}
		if _, matched := router.matchApplicationRoute(route); matched {
			t.Fatalf("invalid route %q unexpectedly matched", data)
		}
	}
}

func TestCallbackRouterAdminBanConfirmShowsProgressBeforeWork(t *testing.T) {
	t.Parallel()

	messenger := &fakeCallbackMessenger{}
	handler := handlers.New(nil, nil, discardLogger(), nil)
	router := newCallbackRouter(handler, messenger, metrics.New(), discardLogger(), nil)
	router.routes["adm:ban:confirm"] = callbackRouteEntry{
		module: "adm",
		action: "ban",
		run: func(context.Context, int64) handlers.CallbackResult {
			return handlers.CallbackResult{
				Text:       "Итоговая карточка",
				AnswerText: "Игрок забанен.",
				Result:     "success",
			}
		},
	}

	router.Handle(context.Background(), nil, routerCallbackUpdate("adm:ban:confirm"))

	if len(messenger.edits) != 2 {
		t.Fatalf("edits = %+v, want progress + final", messenger.edits)
	}
	progress := messenger.edits[0]
	if progress.text != "Отправляю доказательства и применяю блокировку..." ||
		progress.keyboard == nil || len(progress.keyboard.InlineKeyboard) != 0 {
		t.Fatalf("progress edit = %+v", progress)
	}
	if messenger.edits[1].text != "Итоговая карточка" {
		t.Fatalf("final edit = %+v", messenger.edits[1])
	}
	if len(messenger.answers) != 1 || messenger.answers[0].text != "Игрок забанен." {
		t.Fatalf("answers = %+v", messenger.answers)
	}
}

func TestCallbackRouterRegistersSettingsRoutes(t *testing.T) {
	t.Parallel()

	handler := handlers.New(nil, nil, discardLogger(), nil)
	router := newCallbackRouter(handler, &fakeCallbackMessenger{}, metrics.New(), discardLogger(), nil)
	for _, data := range []string{
		"notify:open",
		"notify:toggle:login_new_ip",
		"notify:toggle:password_changed",
		"notify:toggle:ban_events",
	} {
		if _, ok := router.routes[data]; !ok {
			t.Fatalf("callback route %q is not registered", data)
		}
	}
	if _, ok := router.routes["notify:stub"]; ok {
		t.Fatal("notify:stub must not be registered anymore")
	}
}

func TestCleanBuildDownloadCallbackRouteIsRegistered(t *testing.T) {
	t.Parallel()

	handler := handlers.New(nil, nil, discardLogger(), nil)
	router := newCallbackRouter(handler, &fakeCallbackMessenger{}, metrics.New(), discardLogger(), nil)
	entry, ok := router.routes["dl:os:clean_build"]
	if !ok {
		t.Fatal("clean build download callback route is not registered")
	}
	if entry.module != "dl" || entry.action != "clean_build" {
		t.Fatalf("route labels = %q/%q", entry.module, entry.action)
	}
}

func TestCallbackRouterAlwaysAnswersAndEdits(t *testing.T) {
	t.Parallel()

	messenger := &fakeCallbackMessenger{}
	collector := metrics.New()
	router := newCallbackRouter(nil, messenger, collector, discardLogger(), nil)
	router.routes["dl:open"] = callbackRouteEntry{
		module: "dl",
		action: "open",
		run: func(context.Context, int64) handlers.CallbackResult {
			return handlers.CallbackResult{
				Text: "Download menu",
				Keyboard: &models.InlineKeyboardMarkup{
					InlineKeyboard: [][]models.InlineKeyboardButton{{
						{Text: "Windows", CallbackData: "dl:os:windows"},
					}},
				},
			}
		},
	}

	router.Handle(context.Background(), nil, routerCallbackUpdate("dl:open"))

	if len(messenger.answers) != 1 || messenger.answers[0].callbackID != "callback-7" {
		t.Fatalf("answers = %+v", messenger.answers)
	}
	if len(messenger.edits) != 1 ||
		messenger.edits[0].chatID != 42 ||
		messenger.edits[0].messageID != 25 ||
		messenger.edits[0].text != "Download menu" ||
		messenger.edits[0].keyboard == nil {
		t.Fatalf("edits = %+v", messenger.edits)
	}
	if len(messenger.sends) != 0 {
		t.Fatalf("sends = %+v, want none", messenger.sends)
	}

	recorder := httptest.NewRecorder()
	collector.Handler().ServeHTTP(recorder, httptest.NewRequest("GET", "/metrics", nil))
	body := recorder.Body.String()
	for _, want := range []string{
		`undermine_tg_bot_callbacks_total{action="open",module="dl",result="success"} 1`,
	} {
		if !strings.Contains(body, want) {
			t.Fatalf("metrics body missing %q:\n%s", want, body)
		}
	}
}

func TestCallbackRouterMessageNotModifiedAndFallback(t *testing.T) {
	t.Parallel()

	t.Run("message not modified is success", func(t *testing.T) {
		t.Parallel()
		messenger := &fakeCallbackMessenger{
			editErr: errors.New("Bad Request: message is not modified: specified new message content"),
		}
		router := newCallbackRouter(nil, messenger, metrics.New(), discardLogger(), nil)
		router.routes["dl:open"] = callbackRouteEntry{
			module: "dl", action: "open",
			run: func(context.Context, int64) handlers.CallbackResult {
				return handlers.CallbackResult{Text: "Same screen"}
			},
		}

		router.Handle(context.Background(), nil, routerCallbackUpdate("dl:open"))

		if len(messenger.answers) != 1 || len(messenger.edits) != 1 || len(messenger.sends) != 0 {
			t.Fatalf("answers=%d edits=%d sends=%d", len(messenger.answers), len(messenger.edits), len(messenger.sends))
		}
	})

	t.Run("edit error falls back to new message", func(t *testing.T) {
		t.Parallel()
		messenger := &fakeCallbackMessenger{
			editErr: errors.New("Bad Request: message to edit not found"),
		}
		router := newCallbackRouter(nil, messenger, metrics.New(), discardLogger(), nil)
		router.routes["dl:open"] = callbackRouteEntry{
			module: "dl", action: "open",
			run: func(context.Context, int64) handlers.CallbackResult {
				return handlers.CallbackResult{
					Text:       "Fallback screen",
					AnswerText: "ok",
				}
			},
		}

		router.Handle(context.Background(), nil, routerCallbackUpdate("dl:open"))

		if len(messenger.answers) != 1 || messenger.answers[0].text != "ok" {
			t.Fatalf("answers = %+v", messenger.answers)
		}
		if len(messenger.edits) != 1 {
			t.Fatalf("edits = %+v", messenger.edits)
		}
		if len(messenger.sends) != 1 || messenger.sends[0].chatID != 42 || messenger.sends[0].text != "Fallback screen" {
			t.Fatalf("sends = %+v", messenger.sends)
		}
	})

	t.Run("inaccessible message falls back without panic", func(t *testing.T) {
		t.Parallel()
		messenger := &fakeCallbackMessenger{
			editErr: errors.New("Bad Request: message can't be edited"),
		}
		router := newCallbackRouter(nil, messenger, metrics.New(), discardLogger(), nil)
		router.routes["dl:open"] = callbackRouteEntry{
			module: "dl", action: "open",
			run: func(context.Context, int64) handlers.CallbackResult {
				return handlers.CallbackResult{Text: "Inaccessible fallback"}
			},
		}

		update := routerCallbackUpdate("dl:open")
		update.CallbackQuery.Message = models.MaybeInaccessibleMessage{
			Type: models.MaybeInaccessibleMessageTypeInaccessibleMessage,
			InaccessibleMessage: &models.InaccessibleMessage{
				Chat:      models.Chat{ID: 42, Type: models.ChatTypePrivate},
				MessageID: 9,
			},
		}

		router.Handle(context.Background(), nil, update)

		if len(messenger.answers) != 1 {
			t.Fatalf("answers = %+v", messenger.answers)
		}
		if len(messenger.edits) != 1 || messenger.edits[0].messageID != 9 {
			t.Fatalf("edits = %+v", messenger.edits)
		}
		if len(messenger.sends) != 1 || messenger.sends[0].chatID != 42 {
			t.Fatalf("sends = %+v", messenger.sends)
		}
	})

	t.Run("missing message sends to user chat", func(t *testing.T) {
		t.Parallel()
		messenger := &fakeCallbackMessenger{}
		router := newCallbackRouter(nil, messenger, metrics.New(), discardLogger(), nil)
		router.routes["dl:open"] = callbackRouteEntry{
			module: "dl", action: "open",
			run: func(context.Context, int64) handlers.CallbackResult {
				return handlers.CallbackResult{Text: "Fresh message"}
			},
		}

		update := routerCallbackUpdate("dl:open")
		update.CallbackQuery.Message = models.MaybeInaccessibleMessage{}

		router.Handle(context.Background(), nil, update)

		if len(messenger.answers) != 1 || len(messenger.edits) != 0 {
			t.Fatalf("answers=%d edits=%d", len(messenger.answers), len(messenger.edits))
		}
		if len(messenger.sends) != 1 || messenger.sends[0].chatID != 123 {
			t.Fatalf("sends = %+v", messenger.sends)
		}
	})
}

func TestCallbackRouterUnknownAndBrokenDataNeverLeak(t *testing.T) {
	t.Parallel()

	messenger := &fakeCallbackMessenger{}
	collector := metrics.New()
	var logs bytes.Buffer
	logger := slog.New(slog.NewTextHandler(&logs, &slog.HandlerOptions{Level: slog.LevelDebug}))
	router := newCallbackRouter(nil, messenger, collector, logger, nil)

	router.Handle(context.Background(), nil, routerCallbackUpdate("secret:payload-that-should-not-leak"))
	if len(messenger.answers) != 1 || messenger.answers[0].text != "Кнопка устарела." {
		t.Fatalf("answers = %+v", messenger.answers)
	}
	if len(messenger.edits) != 0 || len(messenger.sends) != 0 {
		t.Fatalf("unknown route must not edit or send")
	}

	messenger.answers = nil
	router.Handle(context.Background(), nil, routerCallbackUpdate(strings.Repeat("x", 100)))
	if len(messenger.answers) != 1 || messenger.answers[0].text != "Некорректная кнопка." {
		t.Fatalf("broken callback answers = %+v", messenger.answers)
	}

	recorder := httptest.NewRecorder()
	collector.Handler().ServeHTTP(recorder, httptest.NewRequest("GET", "/metrics", nil))
	body := recorder.Body.String()
	if !strings.Contains(body, `undermine_tg_bot_callbacks_total{action="unknown",module="unknown",result="user_error"} 2`) {
		t.Fatalf("unknown callback metric missing:\n%s", body)
	}
	if strings.Contains(body, "payload-that-should-not-leak") {
		t.Fatalf("metrics leaked raw callback data")
	}
	if strings.Contains(logs.String(), "payload-that-should-not-leak") {
		t.Fatalf("logs leaked raw callback data: %s", logs.String())
	}
}

func TestCallbackRouterAnswersEvenOnPanic(t *testing.T) {
	t.Parallel()

	messenger := &fakeCallbackMessenger{}
	router := newCallbackRouter(nil, messenger, metrics.New(), discardLogger(), nil)
	router.routes["dl:open"] = callbackRouteEntry{
		module: "dl", action: "open",
		run: func(context.Context, int64) handlers.CallbackResult {
			panic("boom")
		},
	}

	func() {
		defer func() {
			if recovered := recover(); recovered == nil {
				t.Fatal("expected panic to propagate to Recovery middleware")
			}
		}()
		router.Handle(context.Background(), nil, routerCallbackUpdate("dl:open"))
	}()

	if len(messenger.answers) != 1 || messenger.answers[0].callbackID != "callback-7" {
		t.Fatalf("callback must be answered during panic unwinding: %+v", messenger.answers)
	}
}

func TestBotCommandsOrderAndConditionalSupport(t *testing.T) {
	t.Parallel()

	available := api.ApplicationAvailability{HasRecruitment: true, HasSurvey: true, HasAny: true}
	withoutSupport := botCommands(0, available)
	got := make([]string, 0, len(withoutSupport))
	for _, command := range withoutSupport {
		got = append(got, command.Command)
	}
	want := []string{"download", "apply", "survey", "servers", "profile", "settings", "unlink", "help"}
	if strings.Join(got, ",") != strings.Join(want, ",") {
		t.Fatalf("commands without support = %v, want %v", got, want)
	}

	withSupport := botCommands(-100500, available)
	got = got[:0]
	for _, command := range withSupport {
		got = append(got, command.Command)
	}
	want = []string{"download", "apply", "survey", "servers", "profile", "settings", "support", "unlink", "help"}
	if strings.Join(got, ",") != strings.Join(want, ",") {
		t.Fatalf("commands with support = %v, want %v", got, want)
	}

	commandKeys := func(availability api.ApplicationAvailability) []string {
		var values []string
		for _, command := range botCommands(0, availability) {
			values = append(values, command.Command)
		}
		return values
	}

	noActive := strings.Join(commandKeys(api.ApplicationAvailability{}), ",")
	if strings.Contains(noActive, "apply") || strings.Contains(noActive, "survey") {
		t.Fatalf("inactive commands must be hidden: %s", noActive)
	}
	recruitmentOnly := strings.Join(commandKeys(api.ApplicationAvailability{HasRecruitment: true}), ",")
	if !strings.Contains(recruitmentOnly, "apply") || strings.Contains(recruitmentOnly, "survey") {
		t.Fatalf("recruitment-only menu = %s", recruitmentOnly)
	}
	surveyOnly := strings.Join(commandKeys(api.ApplicationAvailability{HasSurvey: true}), ",")
	if strings.Contains(surveyOnly, "apply") || !strings.Contains(surveyOnly, "survey") {
		t.Fatalf("survey-only menu = %s", surveyOnly)
	}
}
