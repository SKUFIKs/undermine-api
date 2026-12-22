package handlers

import (
	"context"
	"fmt"
	"html"
	"strings"
	"time"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/tz"
)

const (
	unlinkUnavailableText = "Отвязка Telegram недоступна во время блокировки аккаунта."
	unlinkUnlinkedText    = "Ваш Telegram не привязан ни к одному аккаунту."
	unlinkAlreadyText     = "Telegram уже отвязан."
	unlinkCancelledText   = "Отвязка отменена."
	unlinkConfirmLabel    = "Да, отвязать"
	unlinkAskLabel        = "Отвязать Telegram"
)

func (h *Handler) HandleProfileCallback(ctx context.Context, userID int64) CallbackResult {
	profile, err := h.api.GetUserByTelegramID(ctx, userID)
	if err != nil {
		h.logAPIError(ctx, commandProfile, err)
		switch {
		case isAPIErrorCode(err, "USER_NOT_FOUND"):
			return unlinkedProfileScreen()
		case isMaintenance(err):
			return CallbackResult{Text: maintenanceMessage, Result: "api_error"}
		default:
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
	}
	if profile == nil {
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}
	return CallbackResult{
		Text:     renderProfileText(profile, h.location()),
		Keyboard: h.profileKeyboard(profile),
		Result:   "success",
	}
}

func unlinkedProfileScreen() CallbackResult {
	return CallbackResult{
		Text:     startUnlinkedMessage,
		Keyboard: hUnlinkedKeyboard(),
		Result:   "user_error",
	}
}

func hUnlinkedKeyboard() *models.InlineKeyboardMarkup {
	return &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{{
		callbackButton(downloadButtonLabel, "dl:open"),
		callbackButton("Серверы", "servers:open"),
	}}}
}

func (h *Handler) startKeyboard(
	linked bool,
	showRecruitment bool,
	showSurvey bool,
) *models.InlineKeyboardMarkup {
	rows := [][]models.InlineKeyboardButton{{
		callbackButton(downloadButtonLabel, "dl:open"),
		callbackButton("Серверы", "servers:open"),
	}}
	var applicationButtons []models.InlineKeyboardButton
	if showRecruitment {
		applicationButtons = append(
			applicationButtons,
			callbackButton("Подать заявку", "app:list:recruitment"),
		)
	}
	if showSurvey {
		applicationButtons = append(
			applicationButtons,
			callbackButton("Пройти опрос", "app:list:survey"),
		)
	}
	if len(applicationButtons) > 0 {
		rows = append(rows, applicationButtons)
	}
	if linked {
		var row []models.InlineKeyboardButton
		row = append(row, callbackButton("Профиль", "profile:open"))
		if h.supportEnabled() {
			row = append(row, callbackButton(supportButtonLabel, "sup:start"))
		}
		rows = append(rows, row)
	} else if h.supportEnabled() {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton(supportButtonLabel, "sup:start"),
		})
	}
	return &models.InlineKeyboardMarkup{InlineKeyboard: rows}
}

func (h *Handler) profileKeyboard(profile *api.UserProfile) *models.InlineKeyboardMarkup {
	rows := [][]models.InlineKeyboardButton{{
		callbackButton("Серверы", "servers:open"),
		callbackButton("Уведомления", "notify:open"),
	}}
	second := []models.InlineKeyboardButton{callbackButton("Обновить", "profile:open")}
	if profile != nil && !profile.IsBanned {
		second = append(second, callbackButton(unlinkAskLabel, "unlink:ask"))
	}
	rows = append(rows, second)
	if h.supportEnabled() {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton(supportButtonLabel, "sup:start"),
		})
	}
	return &models.InlineKeyboardMarkup{InlineKeyboard: rows}
}

func renderProfileText(profile *api.UserProfile, location *time.Location) string {
	status := "Активен"
	if profile.IsBanned {
		reason := "не указана"
		if profile.BanReason != nil && strings.TrimSpace(*profile.BanReason) != "" {
			reason = html.EscapeString(strings.TrimSpace(*profile.BanReason))
		}
		expires := "навсегда"
		if profile.BanExpiresAt != nil {
			expires = "до " + formatDate(profile.BanExpiresAt, location)
		}
		status = fmt.Sprintf("Заблокирован\nПричина: %s\nБлокировка: %s", reason, expires)
	}

	var b strings.Builder
	fmt.Fprintf(&b, "Профиль игрока <b>%s</b>\n", escapedName(profile.RealName, profile.Username))
	fmt.Fprintf(&b, "Роль: %s\n", roleLabel(profile.Role))
	fmt.Fprintf(&b, "Статус: %s\n", status)
	if profile.TotalBansCount > 0 {
		fmt.Fprintf(&b, "Банов за всё время: %d\n", profile.TotalBansCount)
	}

	b.WriteString("\nАктивность:\n")
	fmt.Fprintf(&b, "• Регистрация: %s\n", formatUnixDate(profile.RegisteredAt, "неизвестно", location))
	fmt.Fprintf(&b, "• Последний вход: %s\n", formatUnixDate(profile.LastLoginAt, "ещё не заходил", location))
	fmt.Fprintf(&b, "• Telegram привязан: %s\n", formatDate(profile.TelegramLinkedAt, location))

	b.WriteString("\nСтатистика:\n")
	fmt.Fprintf(&b, "• Время в игре: %s\n", formatPlayTime(profile.Statistics.PlayTime))
	fmt.Fprintf(&b, "• Убийства: %d · Смерти: %d", profile.Statistics.Murders, profile.Statistics.Deaths)
	return b.String()
}

func formatUnixDate(seconds *int64, missing string, location *time.Location) string {
	if seconds == nil || *seconds <= 0 {
		return missing
	}
	return tz.FormatDateTime(time.Unix(*seconds, 0), location)
}

// Unlink handles /unlink.
func (h *Handler) Unlink(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}
	command, _ := parseCommand(message.Text)
	if command != "/unlink" {
		h.Default(ctx, nil, update)
		return
	}
	if message.Chat.Type != models.ChatTypePrivate {
		return
	}
	result := h.unlinkAskScreen(ctx, message.From.ID, false)
	h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard, commandUnlink, result.Result)
}

func (h *Handler) unlinkAskScreen(ctx context.Context, userID int64, fromProfile bool) CallbackResult {
	profile, err := h.api.GetUserByTelegramID(ctx, userID)
	if err != nil {
		h.logAPIError(ctx, commandUnlink, err)
		switch {
		case isAPIErrorCode(err, "USER_NOT_FOUND"):
			return CallbackResult{Text: unlinkUnlinkedText, Keyboard: emptyInlineKeyboard(), Result: "user_error"}
		case isMaintenance(err):
			return CallbackResult{Text: maintenanceMessage, Result: "api_error"}
		default:
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
	}
	if profile == nil {
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}
	if profile.IsBanned {
		return CallbackResult{Text: unlinkUnavailableText, Keyboard: emptyInlineKeyboard(), Result: "user_error"}
	}

	name := escapedName(profile.RealName, profile.Username)
	var text string
	if profile.VerificationRequired {
		text = fmt.Sprintf(
			"Вы уверены, что хотите отвязать Telegram от аккаунта <b>%s</b>? На платформе включена обязательная верификация: при следующем входе в лаунчер потребуется заново привязать Telegram.",
			name)
	} else {
		text = fmt.Sprintf(
			"Вы уверены, что хотите отвязать Telegram от аккаунта <b>%s</b>? Вы сможете снова привязать аккаунт позже через лаунчер.",
			name)
	}

	h.uxState.setUnlinkSource(userID, fromProfile, h.now())
	return CallbackResult{
		Text: text,
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{{
			callbackButton(unlinkConfirmLabel, "unlink:confirm"),
			callbackButton(supportCancelLabel, "unlink:cancel"),
		}}},
		Result: "success",
	}
}

func (h *Handler) HandleUnlinkCallback(ctx context.Context, userID int64, action string) CallbackResult {
	switch action {
	case "ask":
		return h.unlinkAskScreen(ctx, userID, true)
	case "cancel":
		fromProfile, found := h.uxState.getUnlinkSource(userID, h.now())
		h.uxState.clearUnlinkSource(userID)
		if found && fromProfile {
			return h.HandleProfileCallback(ctx, userID)
		}
		return CallbackResult{
			Text:     unlinkCancelledText,
			Keyboard: emptyInlineKeyboard(),
			Result:   "success",
		}
	case "confirm":
		h.uxState.clearUnlinkSource(userID)
		response, err := h.api.UnlinkUser(ctx, userID)
		if err != nil {
			h.logAPIError(ctx, commandUnlink, err)
			switch {
			case isAPIErrorCode(err, "USER_NOT_FOUND"):
				return CallbackResult{Text: unlinkAlreadyText, Keyboard: emptyInlineKeyboard(), Result: "user_error"}
			case isAPIErrorCode(err, "ACCOUNT_BANNED"):
				return CallbackResult{Text: unlinkUnavailableText, Keyboard: emptyInlineKeyboard(), Result: "user_error"}
			case isMaintenance(err):
				return CallbackResult{Text: maintenanceMessage, Keyboard: emptyInlineKeyboard(), Result: "api_error"}
			default:
				return CallbackResult{Text: temporaryMessage, Keyboard: emptyInlineKeyboard(), Result: "api_error"}
			}
		}
		if response == nil {
			return CallbackResult{Text: temporaryMessage, Keyboard: emptyInlineKeyboard(), Result: "api_error"}
		}
		name := escapedName(response.RealName, response.Username)
		return CallbackResult{
			Text:     fmt.Sprintf("Telegram успешно отвязан от аккаунта <b>%s</b>.", name),
			Keyboard: emptyInlineKeyboard(),
			Result:   "success",
		}
	}
	return CallbackResult{Text: temporaryMessage, Result: "user_error"}
}

func emptyInlineKeyboard() *models.InlineKeyboardMarkup {
	return &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{}}
}
