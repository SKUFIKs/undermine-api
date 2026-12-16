package telegram

import (
	"context"
	"log/slog"
	"strings"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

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
	if len(parts) < 2 || len(parts) > 4 {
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
			case "windows", "macos", "macos_arm64", "macos_x64", "linux", "manual":
				return "dl", r.Arg
			}
		}
	}

	if r.Module == "adm" && r.Action == "dl" {
		switch r.Arg {
		case "view":
			return "adm", "view"
		case "ask:on", "ask:off", "set:on", "set:off":
			return "adm", strings.ReplaceAll(r.Arg, ":", "_")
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
}

func newCallbackRouter(
	handler *handlers.Handler,
	messenger callbackMessenger,
	metric *metrics.Metrics,
	logger *slog.Logger,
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

	for _, platform := range []string{"windows", "macos", "macos_arm64", "macos_x64", "linux", "manual"} {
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

	return router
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

	result := entry.run(ctx, callback.From.ID)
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
