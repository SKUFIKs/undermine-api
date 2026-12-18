package handlers

import (
	"context"
	"fmt"
	"html"
	"strconv"
	"strings"
	"time"
	"unicode/utf8"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

const (
	adminUserSearchHint = "Введите /user <логин или часть имени>"
	adminDeniedText     = "Недостаточно прав для выполнения команды."
)

// User handles /user <login or name> (hidden from the visible command menu).
func (h *Handler) User(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}

	command, payload := parseCommand(message.Text)
	if command != "/user" {
		h.Default(ctx, nil, update)
		return
	}
	if message.Chat.Type != models.ChatTypePrivate {
		return
	}

	if strings.TrimSpace(payload) == "" {
		if okPermission, failure := h.adminRequirePermission(ctx, message.From.ID, "users.ban"); !okPermission {
			h.sendWithKeyboard(ctx, message.Chat.ID, failure.Text, failure.Keyboard, commandUser, failure.Result)
			return
		}
		h.sendWithKeyboard(ctx, message.Chat.ID, adminUserSearchHint,
			adminBackKeyboard(), commandUser, "success")
		return
	}

	h.adminSearchUsers(ctx, message.Chat.ID, message.From.ID, payload, commandUser)
}

func (h *Handler) adminRequirePermission(
	ctx context.Context,
	userID int64,
	permission string,
) (bool, *CallbackResult) {
	me, err := h.api.GetAdminMe(ctx, userID)
	if err != nil {
		result := h.adminErrorResult(ctx, err)
		return false, &result
	}
	if !adminPermission(me, permission) {
		return false, &CallbackResult{Text: adminDeniedText, Result: "user_error"}
	}
	return true, nil
}

func (h *Handler) adminSearchUsers(
	ctx context.Context,
	chatID int64,
	actorID int64,
	query string,
	command string,
) {
	items, err := h.api.SearchAdminUsers(ctx, actorID, query)
	if err != nil {
		h.observeAdmin("user_search", adminFailureMetricResult(err))
		result := h.adminErrorResult(ctx, err)
		h.sendWithKeyboard(ctx, chatID, result.Text, result.Keyboard, command, result.Result)
		return
	}

	h.observeAdmin("user_search", "success")
	if len(items) == 0 {
		h.sendWithKeyboard(ctx, chatID, "Игроки по запросу не найдены.",
			adminBackKeyboard(), command, "success")
		return
	}

	if len(items) == 1 {
		card, err := h.api.GetAdminUser(ctx, actorID, items[0].UserID)
		if err != nil {
			result := h.adminErrorResult(ctx, err)
			h.sendWithKeyboard(ctx, chatID, result.Text, result.Keyboard, command, result.Result)
			return
		}
		if card == nil {
			h.send(ctx, chatID, temporaryMessage, command, "api_error")
			return
		}
		screen := renderAdminUserCard(card, h.location())
		h.sendWithKeyboard(ctx, chatID, screen.Text, screen.Keyboard, command, "success")
		return
	}

	rows := make([][]models.InlineKeyboardButton, 0, len(items)+1)
	for _, item := range items {
		label := fmt.Sprintf("%s (%s)", escapeAdminText(item.Username, 64), roleLabel(item.Role))
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton(label, fmt.Sprintf("adm:usr:view:%d", item.UserID)),
		})
	}
	rows = append(rows, adminMenuButton())
	h.sendWithKeyboard(ctx, chatID, "Найдено несколько игроков:",
		&models.InlineKeyboardMarkup{InlineKeyboard: rows}, command, "success")
}

func (h *Handler) HandleAdminUserCallback(
	ctx context.Context,
	userID int64,
	action string,
	arg string,
) CallbackResult {
	switch action {
	case "search":
		if okPermission, failure := h.adminRequirePermission(ctx, userID, "users.ban"); !okPermission {
			return *failure
		}
		return CallbackResult{
			Text:     adminUserSearchHint,
			Keyboard: adminBackKeyboard(),
			Result:   "success",
		}

	case "view":
		targetID, ok := parseAdminID(arg)
		if !ok {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		card, err := h.api.GetAdminUser(ctx, userID, targetID)
		if err != nil {
			return h.adminErrorResult(ctx, err)
		}
		if card == nil {
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
		return renderAdminUserCard(card, h.location())

	case "ban":
		targetID, ok := parseAdminID(arg)
		if !ok {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		card, err := h.api.GetAdminUser(ctx, userID, targetID)
		if err != nil {
			return h.adminErrorResult(ctx, err)
		}
		if card == nil {
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
		if !card.CanBan {
			return CallbackResult{Text: "Этого игрока нельзя забанить.", Result: "user_error"}
		}

		// Starting the admin FSM supersedes any active support FSM for this user so
		// the ban reason can never be sent into a support ticket.
		h.supportState.clearState(userID)
		h.clearApplicationFSMForUser(userID)
		h.adminFSM.Start(userID, adminFSMState{
			Step:           adminFSMBanDuration,
			TargetUserID:   card.UserID,
			TargetUsername: card.Username,
			TargetRole:     card.Role,
		}, h.now())
		return adminBanDurationScreen(card)

	case "unban":
		targetID, ok := parseAdminID(arg)
		if !ok {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		card, err := h.api.GetAdminUser(ctx, userID, targetID)
		if err != nil {
			return h.adminErrorResult(ctx, err)
		}
		if card == nil {
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
		if !card.CanUnban {
			return CallbackResult{Text: "Этого игрока нельзя разбанить.", Result: "user_error"}
		}
		name := escapedName(card.RealName, card.Username)
		return CallbackResult{
			Text: fmt.Sprintf("Снять активную блокировку с игрока <b>%s</b>?", name),
			Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{
				{callbackButton("Да, разбанить", fmt.Sprintf("adm:usr:unban_ok:%d", card.UserID))},
				{callbackButton(supportCancelLabel, fmt.Sprintf("adm:usr:view:%d", card.UserID))},
			}},
			Result: "success",
		}

	case "unban_ok":
		targetID, ok := parseAdminID(arg)
		if !ok {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		response, err := h.api.UnbanAdminUser(ctx, userID, targetID)
		if err != nil {
			h.observeAdmin("unban", adminFailureMetricResult(err))
			return h.adminErrorResult(ctx, err)
		}
		if response == nil {
			h.observeAdmin("unban", "api_error")
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
		h.observeAdmin("unban", "success")

		card, err := h.api.GetAdminUser(ctx, userID, targetID)
		if err != nil {
			return h.adminErrorResult(ctx, err)
		}
		if card == nil {
			return CallbackResult{Text: "Игрок разбанен.", Result: "success"}
		}
		screen := renderAdminUserCard(card, h.location())
		screen.AnswerText = fmt.Sprintf("Игрок %s разбанен.", response.Username)
		return screen
	}

	return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
}

func renderAdminUserCard(card *api.AdminUserCard, location *time.Location) CallbackResult {
	if card == nil {
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}

	name := escapedName(card.RealName, card.Username)
	status := "Активен"
	if card.IsBanned {
		reason := "не указана"
		if card.BanReason != nil && strings.TrimSpace(*card.BanReason) != "" {
			reason = escapeAdminText(*card.BanReason, 300)
		}
		expires := "навсегда"
		if card.BanExpiresAt != nil {
			expires = "до " + formatAdminUnix(*card.BanExpiresAt, location)
		}
		bannedBy := "неизвестно"
		if card.BannedBy != nil && strings.TrimSpace(*card.BannedBy) != "" {
			bannedBy = escapeAdminText(*card.BannedBy, 100)
		}
		status = fmt.Sprintf("Заблокирован\nПричина: %s\nБлокировка: %s\nКем выдан: %s",
			reason, expires, bannedBy)
	}

	lastLogin := "ещё не заходил"
	if card.LastLoginAt != nil && *card.LastLoginAt > 0 {
		lastLogin = formatAdminUnix(*card.LastLoginAt, location)
	}

	var b strings.Builder
	fmt.Fprintf(&b, "Карточка игрока <b>%s</b> (ID: %d)\n", name, card.UserID)
	fmt.Fprintf(&b, "Роль: %s\n", roleLabel(card.Role))
	fmt.Fprintf(&b, "Статус: %s\n", status)
	fmt.Fprintf(&b, "Банов за всё время: %d\n", card.TotalBansCount)
	b.WriteString("\nАктивность:\n")
	fmt.Fprintf(&b, "• Регистрация: %s\n", formatAdminUnix(card.RegisteredAt, location))
	fmt.Fprintf(&b, "• Последний вход: %s\n", lastLogin)
	fmt.Fprintf(&b, "• Время в игре: %s\n", formatPlayTime(card.PlayTime))
	fmt.Fprintf(&b, "• Убийства: %d · Смерти: %d", card.Murders, card.Deaths)

	rows := make([][]models.InlineKeyboardButton, 0, 4)
	if card.CanBan {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton("Забанить", fmt.Sprintf("adm:usr:ban:%d", card.UserID)),
		})
	}
	if card.CanUnban {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton("Разбанить", fmt.Sprintf("adm:usr:unban:%d", card.UserID)),
		})
	}
	rows = append(rows,
		[]models.InlineKeyboardButton{
			callbackButton("Обновить", fmt.Sprintf("adm:usr:view:%d", card.UserID)),
		},
		adminMenuButton(),
	)

	return CallbackResult{
		Text:     b.String(),
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func adminBackKeyboard() *models.InlineKeyboardMarkup {
	return &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{
		adminMenuButton(),
	}}
}

func parseAdminID(value string) (int64, bool) {
	trimmed := strings.TrimSpace(value)
	if trimmed == "" || len(trimmed) > 19 {
		return 0, false
	}
	for _, ch := range trimmed {
		if ch < '0' || ch > '9' {
			return 0, false
		}
	}
	parsed, err := strconv.ParseInt(trimmed, 10, 64)
	if err != nil || parsed <= 0 {
		return 0, false
	}
	return parsed, true
}

func escapeAdminText(value string, maxRunes int) string {
	trimmed := strings.TrimSpace(value)
	if utf8.RuneCountInString(trimmed) > maxRunes {
		runes := []rune(trimmed)
		trimmed = string(runes[:maxRunes])
	}
	return html.EscapeString(trimmed)
}

func formatAdminUnix(seconds int64, location *time.Location) string {
	if seconds <= 0 {
		return "неизвестно"
	}
	return formatUnixDate(&seconds, "неизвестно", location)
}

func adminFailureMetricResult(err error) string {
	switch {
	case isAPIErrorCode(err, "FORBIDDEN"),
		isAPIErrorCode(err, "INSUFFICIENT_ROLE"),
		isAPIErrorCode(err, "ACCOUNT_BANNED"):
		return "denied"
	default:
		return "api_error"
	}
}
