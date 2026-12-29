package handlers

import (
	"context"
	"errors"
	"fmt"
	"html"
	"strconv"
	"strings"
	"time"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/tz"
)

const (
	commandStart       = "start"
	commandProfile     = "profile"
	commandSettings    = "settings"
	commandServers     = "servers"
	commandUnlink      = "unlink"
	commandHelp        = "help"
	commandDownload    = "download"
	commandAdmin       = "admin"
	commandUser        = "user"
	commandReports     = "reports"
	commandChat        = "chat"
	commandMaintenance = "maintenance"
	commandApply       = "apply"
	commandSurvey      = "survey"
	commandUnknown     = "unknown"
)

func (h *Handler) commandAllowed(ctx context.Context, telegramID int64, command string) bool {
	disabled, _ := h.commandDisabledSet(ctx, telegramID)
	return commandAllowedWithDisabled(disabled, command)
}

func (h *Handler) commandDisabledSet(
	ctx context.Context,
	telegramID int64,
) (map[string]struct{}, bool) {
	if h == nil || h.api == nil || telegramID <= 0 {
		return nil, false
	}
	access, err := h.api.GetTelegramCommandAccess(ctx, telegramID)
	if err != nil {
		// CommandAccessGuard is fail-open when policy lookup fails; keep the button
		// discoverable in the same failure mode.
		return nil, false
	}
	if access == nil {
		return map[string]struct{}{}, true
	}
	disabled := make(map[string]struct{}, len(access.DisabledCommands))
	for _, raw := range access.DisabledCommands {
		key := strings.ToLower(strings.TrimSpace(raw))
		if key != "" {
			disabled[key] = struct{}{}
		}
	}
	return disabled, true
}

func commandAllowedWithDisabled(disabled map[string]struct{}, command string) bool {
	if disabled == nil {
		return true
	}
	key := strings.ToLower(strings.TrimSpace(command))
	if key == "" {
		return true
	}
	_, blocked := disabled[key]
	return !blocked
}

func userMessage(update *models.Update) (*models.Message, bool) {
	if update == nil || update.Message == nil || update.Message.From == nil {
		return nil, false
	}

	return update.Message, true
}

// parseCommand splits "/start@BotName payload" into "/start" and "payload".
func parseCommand(text string) (string, string) {
	text = strings.TrimSpace(text)
	if text == "" {
		return "", ""
	}

	command := text
	payload := ""

	if index := strings.IndexAny(text, " \t\r\n"); index >= 0 {
		command = text[:index]
		payload = strings.TrimSpace(text[index+1:])
	}

	command = strings.SplitN(command, "@", 2)[0]

	return command, payload
}

func (h *Handler) send(ctx context.Context, chatID int64, text, command, result string) {
	h.sendWithKeyboard(ctx, chatID, text, nil, command, result)
}

func (h *Handler) sendWithKeyboard(
	ctx context.Context,
	chatID int64,
	text string,
	keyboard *models.InlineKeyboardMarkup,
	command string,
	result string,
) {
	var err error
	if keyboard == nil {
		err = h.messenger.SendMessage(ctx, chatID, text)
	} else {
		err = h.messenger.SendMessageWithKeyboard(ctx, chatID, text, keyboard)
	}

	if err != nil {
		h.logger.ErrorContext(ctx, "failed to send telegram message",
			"command", command,
			"error", err,
		)
		h.observe(command, "api_error")
		return
	}

	h.observe(command, result)
}

func (h *Handler) observe(command, result string) {
	if h.observer != nil {
		h.observer.Command(command, result)
	}
}

func (h *Handler) observeDownloadsView(platform string) {
	if h.observer != nil {
		h.observer.DownloadsView(platform)
	}
}

func (h *Handler) logAPIError(ctx context.Context, command string, err error) {
	var apiErr *api.APIError
	if errors.As(err, &apiErr) {
		h.logger.WarnContext(ctx, "under mine api request failed",
			"command", command,
			"status", apiErr.StatusCode,
			"code", apiErr.Code,
			"request_id", apiErr.RequestID,
		)
		return
	}

	h.logger.ErrorContext(ctx, "under mine api request failed",
		"command", command,
		"error", err,
	)
}

func apiErrorCode(err error) string {
	var apiErr *api.APIError
	if errors.As(err, &apiErr) {
		return apiErr.Code
	}
	return ""
}

func isAPIErrorCode(err error, code string) bool {
	return apiErrorCode(err) == code
}

func isMaintenance(err error) bool {
	code := apiErrorCode(err)
	return code == "MAINTENANCE" || code == "TELEGRAM_BOT_DISABLED"
}

func displayName(realName, username string) string {
	if strings.TrimSpace(realName) != "" {
		return realName
	}
	if strings.TrimSpace(username) != "" {
		return username
	}
	return "игрок"
}

func escapedName(realName, username string) string {
	return html.EscapeString(displayName(realName, username))
}

func minutesUntilExpiry(seconds int) int {
	if seconds <= 0 {
		return 1
	}

	minutes := (seconds + 59) / 60
	if minutes < 1 {
		return 1
	}
	return minutes
}

func roleLabel(role string) string {
	switch strings.ToLower(strings.TrimSpace(role)) {
	case "admin":
		return "администратор"
	case "moderator":
		return "модератор"
	default:
		return "игрок"
	}
}

func formatPlayTime(seconds int64) string {
	if seconds < 0 {
		seconds = 0
	}

	hours := seconds / 3600
	minutes := (seconds % 3600) / 60

	switch {
	case hours > 0 && minutes > 0:
		return fmt.Sprintf("%d ч %d мин", hours, minutes)
	case hours > 0:
		return fmt.Sprintf("%d ч", hours)
	case minutes > 0:
		return fmt.Sprintf("%d мин", minutes)
	default:
		return fmt.Sprintf("%d сек", seconds)
	}
}

func formatCount(value int64) string {
	if value < 0 {
		value = 0
	}
	return groupThousands(strconv.FormatInt(value, 10))
}

func formatDistance(meters int64) string {
	if meters <= 0 {
		return "0 км"
	}

	kilometers := float64(meters) / 1000
	precision := 0
	switch {
	case kilometers < 10:
		precision = 2
	case kilometers < 1000:
		precision = 1
	}

	return formatDecimal(kilometers, precision) + " км"
}

// formatDamage converts vanilla damage counters (tenths of a health point) to HP.
func formatDamage(tenthsOfHealthPoint int64) string {
	if tenthsOfHealthPoint <= 0 {
		return "0 HP"
	}

	precision := 1
	if tenthsOfHealthPoint%10 == 0 {
		precision = 0
	}

	return formatDecimal(float64(tenthsOfHealthPoint)/10, precision) + " HP"
}

func formatDecimal(value float64, precision int) string {
	formatted := strconv.FormatFloat(value, 'f', precision, 64)
	parts := strings.SplitN(formatted, ".", 2)
	result := groupThousands(parts[0])
	if len(parts) == 2 {
		return result + "," + parts[1]
	}
	return result
}

func groupThousands(digits string) string {
	n := len(digits)
	if n <= 3 {
		return digits
	}

	first := n % 3
	if first == 0 {
		first = 3
	}

	var b strings.Builder
	b.Grow(n + (n-1)/3)
	b.WriteString(digits[:first])
	for i := first; i < n; i += 3 {
		b.WriteByte(' ')
		b.WriteString(digits[i : i+3])
	}
	return b.String()
}

func formatDate(value *time.Time, location *time.Location) string {
	if value == nil {
		return "неизвестно"
	}

	return tz.FormatDateTime(*value, location)
}
