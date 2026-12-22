package handlers

import (
	"context"
	"fmt"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

const (
	settingsTitle       = "Настройки уведомлений"
	settingsBackLabel   = "Назад в профиль"
	notifyLoginLabel    = "Вход с нового IP"
	notifyPasswordLabel = "Смена пароля"
	notifyBansLabel     = "Блокировки аккаунта"
	notifyLoginField    = "login_new_ip"
	notifyPasswordField = "password_changed"
	notifyBansField     = "ban_events"
)

// Settings handles /settings.
func (h *Handler) Settings(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}

	command, _ := parseCommand(message.Text)
	if command != "/settings" {
		h.Default(ctx, nil, update)
		return
	}
	if message.Chat.Type != models.ChatTypePrivate {
		return
	}

	result := h.settingsScreen(ctx, message.From.ID)
	h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard, commandSettings, result.Result)
}

// HandleNotifyCallback serves notify:open and notify:toggle:<field>.
func (h *Handler) HandleNotifyCallback(
	ctx context.Context,
	userID int64,
	action string,
	field string,
) CallbackResult {
	switch action {
	case "open":
		return h.settingsScreen(ctx, userID)

	case "toggle":
		if field != notifyLoginField && field != notifyPasswordField && field != notifyBansField {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}

		prefs, err := h.api.GetNotificationPrefs(ctx, userID)
		if err != nil {
			return h.notificationPrefsError(ctx, userID, err)
		}
		if prefs == nil {
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}

		request := api.UpdateNotificationPrefsRequest{}
		switch field {
		case notifyLoginField:
			next := !prefs.LoginNewIP
			request.LoginNewIP = &next
		case notifyPasswordField:
			next := !prefs.PasswordChanged
			request.PasswordChanged = &next
		case notifyBansField:
			next := !prefs.BanEvents
			request.BanEvents = &next
		}

		updated, err := h.api.UpdateNotificationPrefs(ctx, userID, request)
		if err != nil {
			return h.notificationPrefsError(ctx, userID, err)
		}
		if updated == nil {
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}

		return renderSettingsScreen(updated, h.commandAllowed(ctx, userID, commandProfile))
	}

	return CallbackResult{Text: temporaryMessage, Result: "user_error"}
}

func (h *Handler) settingsScreen(ctx context.Context, userID int64) CallbackResult {
	prefs, err := h.api.GetNotificationPrefs(ctx, userID)
	if err != nil {
		return h.notificationPrefsError(ctx, userID, err)
	}
	if prefs == nil {
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}
	return renderSettingsScreen(prefs, h.commandAllowed(ctx, userID, commandProfile))
}

func (h *Handler) notificationPrefsError(ctx context.Context, userID int64, err error) CallbackResult {
	h.logAPIError(ctx, commandSettings, err)
	switch {
	case isAPIErrorCode(err, "USER_NOT_FOUND"):
		return CallbackResult{
			Text:     startUnlinkedMessage,
			Keyboard: h.unlinkedKeyboard(ctx, userID),
			Result:   "user_error",
		}
	case isMaintenance(err):
		return CallbackResult{Text: maintenanceMessage, Result: "api_error"}
	default:
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}
}

func renderSettingsScreen(prefs *api.NotificationPrefs, showProfileBack bool) CallbackResult {
	text := fmt.Sprintf(
		"%s (%s)\n\n"+
			"Управляйте тем, какие оповещения приходят от платформы:\n\n"+
			"• %s: %s\n"+
			"• %s: %s\n"+
			"• %s: %s",
		settingsTitle,
		escapedName(prefs.RealName, prefs.Username),
		notifyLoginLabel,
		onOffLabel(prefs.LoginNewIP),
		notifyPasswordLabel,
		onOffLabel(prefs.PasswordChanged),
		notifyBansLabel,
		onOffLabel(prefs.BanEvents),
	)

	rows := [][]models.InlineKeyboardButton{
		{callbackButton(notifyLoginLabel+": "+onOffLabel(prefs.LoginNewIP), "notify:toggle:"+notifyLoginField)},
		{callbackButton(notifyPasswordLabel+": "+onOffLabel(prefs.PasswordChanged), "notify:toggle:"+notifyPasswordField)},
		{callbackButton(notifyBansLabel+": "+onOffLabel(prefs.BanEvents), "notify:toggle:"+notifyBansField)},
	}
	if showProfileBack {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton(settingsBackLabel, "profile:open"),
		})
	}
	keyboard := &models.InlineKeyboardMarkup{InlineKeyboard: rows}

	return CallbackResult{
		Text:     text,
		Keyboard: keyboard,
		Result:   "success",
	}
}

func onOffLabel(enabled bool) string {
	if enabled {
		return "Вкл"
	}
	return "Выкл"
}
