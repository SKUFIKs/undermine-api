package handlers

import (
	"context"
	"fmt"
	"html"
	"strings"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

const adminStatusHeader = "Администрирование — выдача клиента"

// Admin handles /admin (hidden from the visible command menu).
func (h *Handler) Admin(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}

	command, _ := parseCommand(message.Text)
	if command != "/admin" {
		h.Default(ctx, nil, update)
		return
	}
	if message.Chat.Type != models.ChatTypePrivate {
		return
	}

	me, err := h.api.GetAdminMe(ctx, message.From.ID)
	if err != nil {
		result := h.adminErrorResult(ctx, err)
		h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard, commandAdmin, result.Result)
		return
	}
	if me == nil {
		h.send(ctx, message.Chat.ID, temporaryMessage, commandAdmin, "api_error")
		return
	}

	result := adminMenuResult(me)
	h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard, commandAdmin, result.Result)
}

// HandleAdminCallback serves adm:dl:view, adm:dl:ask:<on|off> and adm:dl:set:<on|off>.
func (h *Handler) HandleAdminCallback(
	ctx context.Context,
	userID int64,
	action string,
	arg string,
) CallbackResult {
	switch action {
	case "view":
		status, err := h.api.GetAdminDownloads(ctx, userID)
		if err != nil {
			return h.adminErrorResult(ctx, err)
		}
		return adminStatusScreen(status, "")

	case "ask":
		desired := arg == "on"
		status, err := h.api.GetAdminDownloads(ctx, userID)
		if err != nil {
			return h.adminErrorResult(ctx, err)
		}
		if status == nil {
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
		if status.Enabled == desired {
			result := adminStatusScreen(status, "")
			if desired {
				result.AnswerText = "Выдача клиента уже включена."
			} else {
				result.AnswerText = "Выдача клиента уже выключена."
			}
			return result
		}
		return adminConfirmScreen(desired)

	case "set":
		enabled := arg == "on"
		response, err := h.api.ToggleDownloads(ctx, userID, enabled, "")
		if err != nil {
			return h.adminErrorResult(ctx, err)
		}

		status := &api.AdminDownloadsStatus{}
		if response != nil {
			status.Enabled = response.Enabled
			status.DisabledMessage = response.DisabledMessage
		} else {
			status.Enabled = enabled
		}
		if refreshed, refreshErr := h.api.GetAdminDownloads(ctx, userID); refreshErr == nil && refreshed != nil {
			status = refreshed
		}

		answerText := "Выдача клиента выключена."
		if enabled {
			answerText = "Выдача клиента включена."
		}
		return adminStatusScreen(status, answerText)
	}

	return CallbackResult{Text: temporaryMessage, Result: "user_error"}
}

func adminStatusScreen(status *api.AdminDownloadsStatus, answerText string) CallbackResult {
	if status == nil {
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}

	state := "Выключена"
	if status.Enabled {
		state = "Включена"
	}

	message := strings.TrimSpace(status.DisabledMessage)
	if message == "" {
		message = downloadDefaultMessage
	}

	text := fmt.Sprintf(
		"%s\n\nСтатус: %s\nАктивных платформ: %d\n\nСообщение при выключенной выдаче:\n%s",
		adminStatusHeader,
		state,
		status.ActivePlatformsCount,
		html.EscapeString(message),
	)

	toggleLabel := "Включить выдачу"
	toggleData := "adm:dl:ask:on"
	if status.Enabled {
		toggleLabel = "Выключить выдачу"
		toggleData = "adm:dl:ask:off"
	}

	return CallbackResult{
		Text:       text,
		AnswerText: answerText,
		Result:     "success",
		Keyboard: &models.InlineKeyboardMarkup{
			InlineKeyboard: [][]models.InlineKeyboardButton{
				{callbackButton(toggleLabel, toggleData)},
				{callbackButton("Обновить", "adm:dl:view")},
				adminMenuButton(),
			},
		},
	}
}

func adminConfirmScreen(enable bool) CallbackResult {
	if enable {
		return CallbackResult{
			Text: "Включить выдачу клиента?\n\n" +
				"Игроки снова увидят меню скачивания, если включён хотя бы один артефакт.",
			Result: "success",
			Keyboard: &models.InlineKeyboardMarkup{
				InlineKeyboard: [][]models.InlineKeyboardButton{
					{callbackButton("Подтвердить включение", "adm:dl:set:on")},
					{callbackButton("Отмена", "adm:dl:view")},
				},
			},
		}
	}

	return CallbackResult{
		Text: "Выключить выдачу клиента?\n\n" +
			"Пока выдача выключена, бот не отдаёт ссылки на скачивание и показывает игрокам сообщение-заглушку.",
		Result: "success",
		Keyboard: &models.InlineKeyboardMarkup{
			InlineKeyboard: [][]models.InlineKeyboardButton{
				{callbackButton("Подтвердить выключение", "adm:dl:set:off")},
				{callbackButton("Отмена", "adm:dl:view")},
			},
		},
	}
}

func (h *Handler) adminErrorResult(ctx context.Context, err error) CallbackResult {
	h.logAPIError(ctx, commandAdmin, err)

	switch {
	case isAPIErrorCode(err, "FORBIDDEN"), isAPIErrorCode(err, "INSUFFICIENT_ROLE"):
		return CallbackResult{
			Text:   adminDeniedText,
			Result: "user_error",
		}
	case isAPIErrorCode(err, "ACCOUNT_BANNED"):
		return CallbackResult{
			Text:   "Аккаунт заблокирован. Действие недоступно.",
			Result: "user_error",
		}
	case isAPIErrorCode(err, "CANNOT_MODERATE_SELF"):
		return CallbackResult{
			Text:   "Нельзя модерировать собственный аккаунт.",
			Result: "user_error",
		}
	case isAPIErrorCode(err, "USER_NOT_FOUND"):
		return CallbackResult{Text: startUnlinkedMessage, Result: "user_error"}
	case isMaintenance(err):
		return CallbackResult{Text: maintenanceMessage, Result: "api_error"}
	default:
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}
}
