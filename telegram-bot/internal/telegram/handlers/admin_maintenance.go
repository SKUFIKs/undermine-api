package handlers

import (
	"context"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

// Maintenance handles /maintenance (admin role only, hidden from the visible menu).
func (h *Handler) Maintenance(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}
	command, _ := parseCommand(message.Text)
	if command != "/maintenance" {
		h.Default(ctx, nil, update)
		return
	}
	if message.Chat.Type != models.ChatTypePrivate {
		return
	}

	result := h.adminMaintenanceScreen(ctx, message.From.ID)
	h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard,
		commandMaintenance, result.Result)
}

func (h *Handler) HandleAdminMaintenanceCallback(
	ctx context.Context,
	userID int64,
	action string,
	arg string,
) CallbackResult {
	switch action {
	case "view":
		return h.adminMaintenanceScreen(ctx, userID)

	case "ask":
		desired, ok := adminOnOff(arg)
		if !ok {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		response, err := h.api.GetAdminMaintenance(ctx, userID)
		if err != nil {
			return h.adminErrorResult(ctx, err)
		}
		if response == nil {
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
		if response.Enabled == desired {
			screen := adminMaintenanceScreenFromResponse(response)
			if desired {
				screen.AnswerText = "Техработы уже включены."
			} else {
				screen.AnswerText = "Техработы уже выключены."
			}
			return screen
		}
		return adminMaintenanceConfirmScreen(desired)

	case "set":
		enabled, ok := adminOnOff(arg)
		if !ok {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		response, err := h.api.SetAdminMaintenance(ctx, userID, enabled)
		if err != nil {
			h.observeAdmin("maintenance", adminFailureMetricResult(err))
			return h.adminErrorResult(ctx, err)
		}
		if response == nil {
			h.observeAdmin("maintenance", "api_error")
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
		h.observeAdmin("maintenance", "success")
		screen := adminMaintenanceScreenFromResponse(response)
		if response.Enabled {
			screen.AnswerText = "Техработы включены."
		} else {
			screen.AnswerText = "Техработы выключены."
		}
		return screen
	}

	return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
}

func (h *Handler) adminMaintenanceScreen(ctx context.Context, userID int64) CallbackResult {
	response, err := h.api.GetAdminMaintenance(ctx, userID)
	if err != nil {
		return h.adminErrorResult(ctx, err)
	}
	if response == nil {
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}
	return adminMaintenanceScreenFromResponse(response)
}

func adminMaintenanceScreenFromResponse(response *api.AdminMaintenanceResponse) CallbackResult {
	enabled := response != nil && response.Enabled
	state := "Выключен"
	description := "Публичный API доступен игрокам."
	actionLabel := "Включить техработы"
	actionData := "adm:mnt:ask:on"
	if enabled {
		state = "Включён"
		description = "Публичный API и вход игроков заблокированы."
		actionLabel = "Выключить техработы"
		actionData = "adm:mnt:ask:off"
	}

	return CallbackResult{
		Text: "Режим технических работ: " + state + "\n\n" + description,
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{
			{callbackButton(actionLabel, actionData)},
			{callbackButton("Обновить", "adm:mnt:view")},
			adminMenuButton(),
		}},
		Result: "success",
	}
}

func adminMaintenanceConfirmScreen(enable bool) CallbackResult {
	if enable {
		return CallbackResult{
			Text: "Включить режим технических работ?\n\n" +
				"Публичный API и вход игроков будут заблокированы.",
			Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{
				{callbackButton("Да, включить", "adm:mnt:set:on")},
				{callbackButton(supportCancelLabel, "adm:mnt:view")},
			}},
			Result: "success",
		}
	}
	return CallbackResult{
		Text: "Выключить режим технических работ?\n\n" +
			"Публичный API и вход игроков снова станут доступны.",
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{
			{callbackButton("Да, выключить", "adm:mnt:set:off")},
			{callbackButton(supportCancelLabel, "adm:mnt:view")},
		}},
		Result: "success",
	}
}

func adminOnOff(value string) (bool, bool) {
	switch value {
	case "on":
		return true, true
	case "off":
		return false, true
	default:
		return false, false
	}
}
