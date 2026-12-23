package telegram

import (
	"context"
	"log/slog"
	"strings"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/captcha"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/metrics"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/telegram/handlers"
)

const maxCallbackDataBytes = 64

// CallbackRoute is the parsed <module>:<action>[:<arg>] callback route.
type CallbackRoute struct {
	Module string
	Action string
	Arg    string
}

// ParseCallbackRoute validates callback_data length/characters and splits it into route parts.
// Data longer than 64 bytes or containing control/non-ASCII characters is rejected.
func ParseCallbackRoute(data string) (CallbackRoute, bool) {
	if len(data) == 0 || len(data) > maxCallbackDataBytes {
		return CallbackRoute{}, false
	}
	for i := 0; i < len(data); i++ {
		if data[i] < 0x21 || data[i] > 0x7e {
			return CallbackRoute{}, false
		}
	}

	parts := strings.Split(data, ":")
	if len(parts) < 2 || len(parts) > 5 {
		return CallbackRoute{}, false
	}
	for _, part := range parts {
		if part == "" {
			return CallbackRoute{}, false
		}
	}

	route := CallbackRoute{
		Module: parts[0],
		Action: parts[1],
	}
	if len(parts) > 2 {
		route.Arg = strings.Join(parts[2:], ":")
	}
	return route, true
}

// MetricLabels returns bounded module/action labels for undermines_tg_bot_callbacks_total.
// Unknown or malformed routes map to "unknown" / "unknown".
func (r CallbackRoute) MetricLabels() (string, string) {
	if r.Module == "dl" {
		if r.Action == "open" && r.Arg == "" {
			return "dl", "open"
		}
		if r.Action == "os" {
			switch r.Arg {
			case "windows", "macos", "macos_arm64", "macos_x64", "linux", "manual", "clean_build":
				return "dl", r.Arg
			}
		}
		if r.Action == "cb" && isNonNegativeIntString(r.Arg) {
			return "dl", "cb"
		}
	}

	if r.Module == "adm" {
		switch r.Action {
		case "dl":
			switch r.Arg {
			case "view":
				return "adm", "view"
			case "ask:on", "ask:off", "set:on", "set:off":
				return "adm", strings.ReplaceAll(r.Arg, ":", "_")
			}
		case "menu":
			if r.Arg == "" {
				return "adm", "menu"
			}
		case "close":
			if r.Arg == "" {
				return "adm", "close"
			}
		case "rep", "usr", "ban", "chat", "mnt":
			return "adm", r.Action
		case "fsm":
			if r.Arg == "cancel" {
				return "adm", "fsm"
			}
		}
	}

	if r.Module == "sup" {
		switch {
		case r.Action == "start" && r.Arg == "":
			return "sup", "start"
		case r.Action == "cancel" && r.Arg == "":
			return "sup", "cancel"
		case r.Action == "append" && isPositiveIntString(r.Arg):
			return "sup", "append"
		case r.Action == "adm":
			sub, arg, ok := strings.Cut(r.Arg, ":")
			if ok && (sub == "reply" || sub == "close") && isPositiveIntString(arg) {
				return "sup", sub
			}
		}
	}

	if r.Module == "notify" {
		switch {
		case r.Action == "open" && r.Arg == "":
			return "notify", "open"
		case r.Action == "toggle" &&
			(r.Arg == "login_new_ip" || r.Arg == "password_changed" || r.Arg == "ban_events"):
			return "notify", "toggle"
		}
	}

	if r.Module == "app" {
		switch r.Action {
		case "list":
			if r.Arg == "" || r.Arg == "recruitment" || r.Arg == "survey" {
				return "app", "list"
			}
		case "back", "skip", "cancel", "submit", "restart":
			if r.Arg == "" {
				return "app", r.Action
			}
		case "open", "start", "wd_ask", "wd_ok":
			if isPositiveIntString(r.Arg) {
				return "app", r.Action
			}
		case "ans", "tog", "rat":
			if isIndexPairString(r.Arg) {
				return "app", r.Action
			}
		case "done":
			if isNonNegativeIntString(r.Arg) {
				return "app", "done"
			}
		}
	}

	if r.Arg == "" {
		switch r.Module {
		case "profile":
			if r.Action == "open" {
				return "profile", "open"
			}
		case "servers":
			if r.Action == "open" || r.Action == "refresh" {
				return "servers", r.Action
			}
		case "notify":
			if r.Action == "stub" {
				return "notify", "stub"
			}
		case "unlink":
			if r.Action == "ask" || r.Action == "confirm" || r.Action == "cancel" {
				return "unlink", r.Action
			}
		}
	}

	return "unknown", "unknown"
}

func isPositiveIntString(value string) bool {
	if value == "" || len(value) > 10 {
		return false
	}
	for i := 0; i < len(value); i++ {
		if value[i] < '0' || value[i] > '9' {
			return false
		}
	}
	return strings.TrimLeft(value, "0") != ""
}

func isNonNegativeIntString(value string) bool {
	if value == "" || len(value) > 6 {
		return false
	}
	for i := 0; i < len(value); i++ {
		if value[i] < '0' || value[i] > '9' {
			return false
		}
	}
	return true
}

func isIndexPairString(value string) bool {
	left, right, ok := strings.Cut(value, ":")
	return ok && isNonNegativeIntString(left) && isNonNegativeIntString(right)
}

type callbackMessenger interface {
	AnswerCallbackQuery(ctx context.Context, callbackID, text string, alert bool) error
	EditMessage(ctx context.Context, chatID int64, messageID int, text string, keyboard *models.InlineKeyboardMarkup) error
	SendMessageWithKeyboard(ctx context.Context, chatID int64, text string, keyboard *models.InlineKeyboardMarkup) error
}

type callbackRouteEntry struct {
	module string
	action string
	run    func(ctx context.Context, userID int64) handlers.CallbackResult
}

// CallbackRouter parses callback_data, dispatches known routes and owns the callback
// lifecycle: AnswerCallbackQuery is always sent, EditMessageText is guarded and falls
// back to a fresh message when editing fails.
type CallbackRouter struct {
	routes    map[string]callbackRouteEntry
	messenger callbackMessenger
	metric    *metrics.Metrics
	logger    *slog.Logger
	handler   *handlers.Handler
	captcha   *captcha.Service
}

func newCallbackRouter(
	handler *handlers.Handler,
	messenger callbackMessenger,
	metric *metrics.Metrics,
	logger *slog.Logger,
	captchaService *captcha.Service,
) *CallbackRouter {
	if logger == nil {
		logger = slog.Default()
	}

	router := &CallbackRouter{
		routes:    make(map[string]callbackRouteEntry),
		messenger: messenger,
		metric:    metric,
		logger:    logger,
		handler:   handler,
		captcha:   captchaService,
	}

	if handler == nil {
		return router
	}

	router.register("sup:start", "sup", "start", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleSupportCallback(ctx, userID, "start", "")
	})
	router.register("sup:cancel", "sup", "cancel", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleSupportCallback(ctx, userID, "cancel", "")
	})
	router.register("profile:open", "profile", "open", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleProfileCallback(ctx, userID)
	})
	router.register("servers:open", "servers", "open", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleServersCallback(ctx, userID, "open")
	})
	router.register("servers:refresh", "servers", "refresh", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleServersCallback(ctx, userID, "refresh")
	})
	router.register("notify:open", "notify", "open", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleNotifyCallback(ctx, userID, "open", "")
	})
	for _, field := range []string{"login_new_ip", "password_changed", "ban_events"} {
		field := field
		router.register("notify:toggle:"+field, "notify", "toggle", func(ctx context.Context, userID int64) handlers.CallbackResult {
			return handler.HandleNotifyCallback(ctx, userID, "toggle", field)
		})
	}
	router.register("unlink:ask", "unlink", "ask", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleUnlinkCallback(ctx, userID, "ask")
	})
	router.register("unlink:confirm", "unlink", "confirm", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleUnlinkCallback(ctx, userID, "confirm")
	})
	router.register("unlink:cancel", "unlink", "cancel", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleUnlinkCallback(ctx, userID, "cancel")
	})

	router.register("dl:open", "dl", "open", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleDownloadCallback(ctx, userID, "open", "")
	})

	for _, platform := range []string{"windows", "macos", "macos_arm64", "macos_x64", "linux", "manual", "clean_build"} {
		platform := platform
		router.register(
			"dl:os:"+platform,
			"dl",
			platform,
			func(ctx context.Context, userID int64) handlers.CallbackResult {
				return handler.HandleDownloadCallback(ctx, userID, "os", platform)
			},
		)
	}

	router.register("adm:dl:view", "adm", "view", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleAdminCallback(ctx, userID, "view", "")
	})

	for _, value := range []string{"on", "off"} {
		value := value
		router.register(
			"adm:dl:ask:"+value,
			"adm",
			"ask_"+value,
			func(ctx context.Context, userID int64) handlers.CallbackResult {
				return handler.HandleAdminCallback(ctx, userID, "ask", value)
			},
		)
		router.register(
			"adm:dl:set:"+value,
			"adm",
			"set_"+value,
			func(ctx context.Context, userID int64) handlers.CallbackResult {
				return handler.HandleAdminCallback(ctx, userID, "set", value)
			},
		)
	}

	router.register("adm:menu", "adm", "menu", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleAdminMenuCallback(ctx, userID, "menu", "")
	})
	router.register("adm:close", "adm", "close", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleAdminMenuCallback(ctx, userID, "close", "")
	})
	router.register("adm:usr:search", "adm", "usr", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleAdminUserCallback(ctx, userID, "search", "")
	})
	router.register("adm:ban:done_files", "adm", "ban", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleAdminBanCallback(ctx, userID, "done_files", "")
	})
	router.register("adm:ban:confirm", "adm", "ban", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleAdminBanCallback(ctx, userID, "confirm", "")
	})
	router.register("adm:fsm:cancel", "adm", "fsm", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleAdminBanCallback(ctx, userID, "cancel", "")
	})
	router.register("adm:chat:pick", "adm", "chat", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleAdminChatCallback(ctx, userID, "pick", "")
	})
	router.register("adm:mnt:view", "adm", "mnt", func(ctx context.Context, userID int64) handlers.CallbackResult {
		return handler.HandleAdminMaintenanceCallback(ctx, userID, "view", "")
	})

	for _, route := range []struct {
		data   string
		action string
	}{
		{"app:list", "list"},
		{"app:back", "back"},
		{"app:skip", "skip"},
		{"app:cancel", "cancel"},
		{"app:submit", "submit"},
		{"app:restart", "restart"},
	} {
		route := route
		router.register(route.data, "app", route.action, func(ctx context.Context, userID int64) handlers.CallbackResult {
			return handler.HandleApplicationCallback(ctx, userID, route.action, "")
		})
	}

	return router
}

func (r *CallbackRouter) matchApplicationRoute(
	route CallbackRoute,
) (callbackRouteEntry, bool) {
	if r.handler == nil || route.Module != "app" {
		return callbackRouteEntry{}, false
	}
	action := route.Action
	switch action {
	case "list":
		if route.Arg != "" && route.Arg != "recruitment" && route.Arg != "survey" {
			return callbackRouteEntry{}, false
		}
	case "open", "start", "wd_ask", "wd_ok":
		if !isPositiveIntString(route.Arg) {
			return callbackRouteEntry{}, false
		}
	case "ans", "tog", "rat":
		if !isIndexPairString(route.Arg) {
			return callbackRouteEntry{}, false
		}
	case "done":
		if !isNonNegativeIntString(route.Arg) {
			return callbackRouteEntry{}, false
		}
	default:
		return callbackRouteEntry{}, false
	}
	arg := route.Arg
	return callbackRouteEntry{
		module: "app",
		action: action,
		run: func(ctx context.Context, userID int64) handlers.CallbackResult {
			return r.handler.HandleApplicationCallback(ctx, userID, action, arg)
		},
	}, true
}

func (r *CallbackRouter) matchAdminRoute(
	route CallbackRoute,
	callback *models.CallbackQuery,
) (callbackRouteEntry, bool) {
	if r.handler == nil {
		return callbackRouteEntry{}, false
	}
	_ = callback
	parts := strings.Split(route.Arg, ":")

	switch route.Action {
	case "rep":
		if len(parts) >= 2 {
			switch parts[0] {
			case "list":
				if len(parts) != 3 || !isAdminReportFilter(parts[1]) || !isPositiveIntString(parts[2]) {
					return callbackRouteEntry{}, false
				}
				arg := parts[1] + ":" + parts[2]
				return callbackRouteEntry{
					module: "adm",
					action: "rep",
					run: func(ctx context.Context, userID int64) handlers.CallbackResult {
						return r.handler.HandleAdminReportsCallback(ctx, userID, "list", arg)
					},
				}, true
			case "view", "note", "reply":
				if len(parts) != 2 || !isPositiveIntString(parts[1]) {
					return callbackRouteEntry{}, false
				}
				action, arg := parts[0], parts[1]
				return callbackRouteEntry{
					module: "adm",
					action: "rep",
					run: func(ctx context.Context, userID int64) handlers.CallbackResult {
						return r.handler.HandleAdminReportsCallback(ctx, userID, action, arg)
					},
				}, true
			case "st":
				if len(parts) != 3 || !isPositiveIntString(parts[1]) ||
					(parts[2] != "inv" && parts[2] != "res") {
					return callbackRouteEntry{}, false
				}
				arg := parts[1] + ":" + parts[2]
				return callbackRouteEntry{
					module: "adm",
					action: "rep",
					run: func(ctx context.Context, userID int64) handlers.CallbackResult {
						return r.handler.HandleAdminReportsCallback(ctx, userID, "st", arg)
					},
				}, true
			}
		}

	case "usr":
		if len(parts) == 2 && isPositiveIntString(parts[1]) {
			switch parts[0] {
			case "view", "ban", "unban", "unban_ok":
				action, arg := parts[0], parts[1]
				return callbackRouteEntry{
					module: "adm",
					action: "usr",
					run: func(ctx context.Context, userID int64) handlers.CallbackResult {
						return r.handler.HandleAdminUserCallback(ctx, userID, action, arg)
					},
				}, true
			}
		}

	case "ban":
		if len(parts) == 2 && parts[0] == "dur" {
			switch parts[1] {
			case "1h", "24h", "7d", "30d", "perm":
				arg := parts[1]
				return callbackRouteEntry{
					module: "adm",
					action: "ban",
					run: func(ctx context.Context, userID int64) handlers.CallbackResult {
						return r.handler.HandleAdminBanCallback(ctx, userID, "dur", arg)
					},
				}, true
			}
		}

	case "chat":
		if len(parts) == 3 && parts[0] == "srv" &&
			isPositiveIntString(parts[1]) && isPositiveIntString(parts[2]) {
			arg := parts[1] + ":" + parts[2]
			return callbackRouteEntry{
				module: "adm",
				action: "chat",
				run: func(ctx context.Context, userID int64) handlers.CallbackResult {
					return r.handler.HandleAdminChatCallback(ctx, userID, "srv", arg)
				},
			}, true
		}

	case "mnt":
		if len(parts) == 2 && (parts[0] == "ask" || parts[0] == "set") &&
			(parts[1] == "on" || parts[1] == "off") {
			action, arg := parts[0], parts[1]
			return callbackRouteEntry{
				module: "adm",
				action: "mnt",
				run: func(ctx context.Context, userID int64) handlers.CallbackResult {
					return r.handler.HandleAdminMaintenanceCallback(ctx, userID, action, arg)
				},
			}, true
		}
	}

	return callbackRouteEntry{}, false
}

func isAdminReportFilter(value string) bool {
	return value == "new" || value == "investigating" || value == "all"
}

func (r *CallbackRouter) register(
	data string,
	module string,
	action string,
	run func(ctx context.Context, userID int64) handlers.CallbackResult,
) {
	r.routes[data] = callbackRouteEntry{
		module: module,
		action: action,
		run:    run,
	}
}

// Handle is the SDK callback_query handler. It never panics on inaccessible or missing
// callback messages and always answers the callback query exactly once.
func (r *CallbackRouter) Handle(ctx context.Context, _ *bot.Bot, update *models.Update) {
	if update == nil || update.CallbackQuery == nil {
		return
	}

	callback := update.CallbackQuery
	if strings.HasPrefix(callback.Data, captcha.CallbackPrefix) {
		if r.captcha != nil {
			if err := r.captcha.HandleCallback(ctx, callback); err != nil {
				r.logger.WarnContext(ctx, "failed to process captcha callback query",
					"update_id", update.ID,
					"telegram_id", callback.From.ID,
					"error", err,
				)
			}
			return
		}
	}

	answered := false
	answer := func(text string, alert bool) {
		if answered {
			return
		}
		answered = true
		if r.messenger == nil {
			return
		}
		if err := r.messenger.AnswerCallbackQuery(ctx, callback.ID, text, alert); err != nil {
			r.logger.WarnContext(ctx, "failed to answer telegram callback query",
				"update_id", update.ID,
				"error", err,
			)
		}
	}

	// Covers every early return and ensures the client spinner never hangs.
	defer answer("", false)

	route, ok := ParseCallbackRoute(callback.Data)
	if !ok {
		r.metric.Callback("unknown", "unknown", "user_error")
		r.logger.WarnContext(ctx, "ignored malformed telegram callback route",
			"update_id", update.ID,
			"telegram_id", callback.From.ID,
		)
		answer("Некорректная кнопка.", false)
		return
	}

	entry, found := r.routes[callback.Data]
	if !found && r.handler != nil && route.Module == "dl" && route.Action == "cb" &&
		isNonNegativeIntString(route.Arg) {
		indexArg := route.Arg
		entry = callbackRouteEntry{
			module: "dl",
			action: "cb",
			run: func(ctx context.Context, userID int64) handlers.CallbackResult {
				return r.handler.HandleDownloadCallback(ctx, userID, "cb", indexArg)
			},
		}
		found = true
	}
	if !found && r.handler != nil && route.Module == "adm" {
		entry, found = r.matchAdminRoute(route, callback)
	}
	if !found && r.handler != nil && route.Module == "sup" {
		switch route.Action {
		case "append":
			if isPositiveIntString(route.Arg) {
				ticketArg := route.Arg
				entry = callbackRouteEntry{
					module: "sup",
					action: "append",
					run: func(ctx context.Context, userID int64) handlers.CallbackResult {
						return r.handler.HandleSupportCallback(ctx, userID, "append", ticketArg)
					},
				}
				found = true
			}
		case "adm":
			sub, ticketArg, ok := strings.Cut(route.Arg, ":")
			if ok && (sub == "reply" || sub == "close") && isPositiveIntString(ticketArg) {
				chatID, cardMessageID, _ := callbackMessageTarget(callback)
				entry = callbackRouteEntry{
					module: "sup",
					action: sub,
					run: func(ctx context.Context, userID int64) handlers.CallbackResult {
						return r.handler.HandleSupportAdminCallback(
							ctx, chatID, cardMessageID, userID, sub, ticketArg)
					},
				}
				found = true
			}
		}
	}
	if !found && r.handler != nil && route.Module == "app" {
		entry, found = r.matchApplicationRoute(route)
	}
	if !found {
		r.metric.Callback("unknown", "unknown", "user_error")
		r.logger.WarnContext(ctx, "ignored unknown telegram callback route",
			"update_id", update.ID,
			"telegram_id", callback.From.ID,
			"module", route.MetricLabelsModule(),
			"action", route.MetricLabelsAction(),
		)
		answer("Кнопка устарела.", false)
		return
	}

	// Show that the ban submission is in progress and strip the inline buttons before the
	// handler performs the potentially slow download + multipart upload.
	if route.Module == "adm" && route.Action == "ban" && route.Arg == "confirm" && r.messenger != nil {
		if chatID, messageID, canEdit := callbackMessageTarget(callback); canEdit {
			progressKeyboard := &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{}}
			if err := r.messenger.EditMessage(ctx, chatID, messageID,
				"Отправляю доказательства и применяю блокировку...", progressKeyboard); err != nil {
				r.logger.DebugContext(ctx, "failed to show telegram ban progress screen",
					"update_id", update.ID,
					"error", err,
				)
			}
		}
	}

	chatType, _, chatAvailable := updateChat(update)
	privateChat := chatAvailable && chatType == models.ChatTypePrivate
	var result handlers.CallbackResult
	if entry.module == "servers" && !privateChat && r.handler != nil {
		result = r.handler.HandleServersGroupCallback(ctx, callback.From.ID, route.Action)
	} else {
		result = entry.run(ctx, callback.From.ID)
	}
	if result.Result == "" {
		result.Result = "success"
	}
	r.metric.Callback(entry.module, entry.action, result.Result)

	answer(result.AnswerText, result.Alert)

	if result.SkipEdit || result.Text == "" {
		return
	}

	chatID, messageID, canEdit := callbackMessageTarget(callback)
	if canEdit && r.messenger != nil {
		err := r.messenger.EditMessage(ctx, chatID, messageID, result.Text, result.Keyboard)
		if err == nil || isMessageNotModified(err) {
			return
		}
		r.logger.WarnContext(ctx, "failed to edit telegram message, sending a new one",
			"update_id", update.ID,
			"error", err,
		)
	}

	if chatID == 0 {
		chatID = callback.From.ID
	}
	if r.messenger != nil {
		if err := r.messenger.SendMessageWithKeyboard(ctx, chatID, result.Text, result.Keyboard); err != nil {
			r.logger.WarnContext(ctx, "failed to send telegram message for callback",
				"update_id", update.ID,
				"error", err,
			)
		}
	}
}

// MetricLabelsModule / MetricLabelsAction keep router logging safe: only bounded labels are
// ever passed to logs/metrics, never raw callback_data.
func (r CallbackRoute) MetricLabelsModule() string {
	module, _ := r.MetricLabels()
	return module
}

func (r CallbackRoute) MetricLabelsAction() string {
	_, action := r.MetricLabels()
	return action
}

func callbackMessageTarget(callback *models.CallbackQuery) (int64, int, bool) {
	if callback == nil {
		return 0, 0, false
	}

	switch callback.Message.Type {
	case models.MaybeInaccessibleMessageTypeMessage:
		if callback.Message.Message != nil {
			return callback.Message.Message.Chat.ID, callback.Message.Message.ID, true
		}
	case models.MaybeInaccessibleMessageTypeInaccessibleMessage:
		if callback.Message.InaccessibleMessage != nil {
			return callback.Message.InaccessibleMessage.Chat.ID,
				callback.Message.InaccessibleMessage.MessageID,
				true
		}
	}

	return 0, 0, false
}

func isMessageNotModified(err error) bool {
	return err != nil && strings.Contains(strings.ToLower(err.Error()), "message is not modified")
}
