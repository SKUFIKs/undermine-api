package notifications

import (
	"encoding/json"
	"errors"
	"fmt"
	"html"
	"strconv"
	"strings"
	"time"
	"unicode/utf8"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/tz"
)

// ErrUnknownEventType marks an event type the renderer does not know.
var ErrUnknownEventType = errors.New("unknown notification event type")

// RenderedMessage is one Telegram HTML message with an optional inline keyboard.
type RenderedMessage struct {
	Text        string
	ReplyMarkup *models.InlineKeyboardMarkup
	ThreadID    int
}

// Renderer turns an outbox event and JSON payload into an HTML Telegram message.
type Renderer interface {
	Render(eventType string, payload json.RawMessage) (RenderedMessage, error)
}

// HTMLRenderer safely escapes every interpolated field and truncates long text.
type HTMLRenderer struct {
	timeZone    *tz.Provider
	botUsername string
}

// NewHTMLRenderer builds a renderer that formats dates in the configured runtime time zone.
func NewHTMLRenderer(provider *tz.Provider, botUsername ...string) HTMLRenderer {
	renderer := HTMLRenderer{timeZone: provider}
	if len(botUsername) > 0 {
		renderer.botUsername = strings.TrimPrefix(strings.TrimSpace(botUsername[0]), "@")
	}
	return renderer
}

func (r HTMLRenderer) location() *time.Location {
	if r.timeZone == nil {
		return time.UTC
	}
	return r.timeZone.Location()
}

type notificationPayload struct {
	Username        string   `json:"username"`
	RealName        string   `json:"realName"`
	IP              string   `json:"ip"`
	OccurredAt      int64    `json:"occurredAt"`
	InitiatedBy     string   `json:"initiatedBy"`
	Reason          string   `json:"reason"`
	ExpiresAt       *int64   `json:"expiresAt"`
	ServerID        int64    `json:"serverId"`
	ServerName      string   `json:"serverName"`
	Address         string   `json:"address"`
	LastSuccessAt   *int64   `json:"lastSuccessAt"`
	DowntimeSeconds int64    `json:"downtimeSeconds"`
	LatencyMs       *int     `json:"latencyMs"`
	TPS             *float64 `json:"tps"`
	MSPT            *float64 `json:"mspt"`
	PlayersOnline   *int     `json:"playersOnline"`
	BuildID         int64    `json:"buildId"`
	Name            string   `json:"name"`
	McVersion       string   `json:"mcVersion"`
	LoaderType      string   `json:"loaderType"`
	LoaderVersion   *string  `json:"loaderVersion"`
	TotalFiles      int      `json:"totalFiles"`
	DurationSeconds float64  `json:"durationSeconds"`
	Attempts        int      `json:"attempts"`
	Error           string   `json:"error"`
	ReportID        int64    `json:"reportId"`
	Kind            string   `json:"kind"`
	Title           string   `json:"title"`
	DeviceID        string   `json:"deviceId"`
	MinecraftVer    *string  `json:"minecraftVersion"`
	Loader          *string  `json:"loader"`
	OS              *string  `json:"os"`
	PreviousStatus  string   `json:"previousStatus"`
	Status          string   `json:"status"`
	Reply           string   `json:"reply"`
	AnnouncementID  int64    `json:"announcementId"`
	ApplicationID   int64    `json:"applicationId"`
	CampaignID      int64    `json:"campaignId"`
	CampaignTitle   string   `json:"campaignTitle"`
	CampaignSlug    string   `json:"campaignSlug"`
	CampaignKind    string   `json:"campaignKind"`
	MessageText     string   `json:"messageText"`
	ThreadID        *int     `json:"threadId"`
	TelegramID      int64    `json:"telegramId"`
	TelegramUser    string   `json:"telegramUsername"`
	GrantsAccess    bool     `json:"grantsAccess"`
	ApprovedMessage string   `json:"approvedMessage"`
	RejectedMessage string   `json:"rejectedMessage"`
	DecisionComment string   `json:"decisionComment"`
	AllowResubmit   bool     `json:"allowResubmit"`
	ResubmitHours   int      `json:"resubmitCooldownHours"`
}

const maxTelegramMessageRunes = 4096

func (r HTMLRenderer) Render(eventType string, payload json.RawMessage) (RenderedMessage, error) {
	switch eventType {
	case "auth.login_new_ip", "auth.password_changed", "account.banned", "account.unbanned",
		"server.down", "server.up", "server.low_tps",
		"build.completed", "build.failed", "report.created",
		"report.status_changed", "report.reply",
		"application.submitted", "application.approved", "application.rejected",
		"application.campaign_announced",
		"announcement.group", "announcement.direct":
	default:
		return RenderedMessage{}, ErrUnknownEventType
	}

	var data notificationPayload
	if len(payload) > 0 {
		if err := json.Unmarshal(payload, &data); err != nil {
			return RenderedMessage{}, fmt.Errorf("decode notification payload: %w", err)
		}
	}

	render := func(text string) (RenderedMessage, error) {
		return RenderedMessage{Text: safeMessage(text)}, nil
	}
	date := r.formatDate(data.OccurredAt)
	switch eventType {
	case "auth.login_new_ip":
		return render(fmt.Sprintf(
			"Вход с нового IP-адреса\n\nВ аккаунт <b>%s</b> выполнен вход с нового адреса: %s\nВремя: %s\n\nЕсли это были не вы — срочно смените пароль в лаунчере.",
			displayName(data.RealName, data.Username),
			escapeValue(data.IP, 64),
			date,
		))

	case "auth.password_changed":
		who := "самостоятельно"
		switch data.InitiatedBy {
		case "admin":
			who = "администратором"
		case "self":
			who = "самостоятельно"
		}
		return render(fmt.Sprintf(
			"Пароль изменён\n\nПароль аккаунта <b>%s</b> изменён (%s).\nВремя: %s\n\nЕсли вы не меняли пароль — срочно обратитесь в поддержку.",
			displayName(data.RealName, data.Username),
			who,
			date,
		))

	case "account.banned":
		expires := "навсегда"
		if data.ExpiresAt != nil && *data.ExpiresAt > 0 {
			expires = "до " + r.formatDate(*data.ExpiresAt)
		}
		return render(fmt.Sprintf(
			"Ваш аккаунт заблокирован\n\nАккаунт: <b>%s</b>\nПричина: %s\nСрок: %s",
			displayName(data.RealName, data.Username),
			escapeValue(data.Reason, 300),
			expires,
		))

	case "account.unbanned":
		return render(fmt.Sprintf(
			"Блокировка снята\n\nАккаунт: <b>%s</b>\nВремя: %s",
			displayName(data.RealName, data.Username),
			date,
		))

	case "server.down":
		lastSuccess := "не было"
		if data.LastSuccessAt != nil && *data.LastSuccessAt > 0 {
			lastSuccess = r.formatDate(*data.LastSuccessAt)
		}
		return render(fmt.Sprintf(
			"[Алерт] Сервер <b>%s</b> недоступен\n\nСтатус: Оффлайн\nАдрес: %s\nПоследний ответ: %s\nВремя: %s",
			escapeValue(data.ServerName, 100),
			escapeValue(optionalText(data.Address, "неизвестно"), 100),
			lastSuccess,
			date,
		))

	case "server.up":
		latency := "неизвестно"
		if data.LatencyMs != nil {
			latency = fmt.Sprintf("%d мс", *data.LatencyMs)
		}
		return render(fmt.Sprintf(
			"[Алерт] Сервер <b>%s</b> восстановлен\n\nПростой: %s\nЗадержка: %s\nВремя: %s",
			escapeValue(data.ServerName, 100),
			formatUptime(maxInt64(0, data.DowntimeSeconds)),
			latency,
			date,
		))

	case "server.low_tps":
		tps := "неизвестно"
		if data.TPS != nil {
			tps = formatFloat(*data.TPS)
		}
		mspt := "неизвестно"
		if data.MSPT != nil {
			mspt = formatFloat(*data.MSPT)
		}
		players := "неизвестно"
		if data.PlayersOnline != nil {
			players = strconv.Itoa(*data.PlayersOnline)
		}
		return render(fmt.Sprintf(
			"[Алерт] Низкий TPS на сервере <b>%s</b>\n\nTPS: %s\nMSPT: %s\nИгроков онлайн: %s\nВремя: %s",
			escapeValue(data.ServerName, 100),
			tps,
			mspt,
			players,
			date,
		))

	case "build.completed":
		version := formatVersion(data.McVersion, data.LoaderType, data.LoaderVersion)
		return render(fmt.Sprintf(
			"[Сборка] Сборка #%d завершена (%s)\n\nВерсия: %s\nФайлов: %d\nДлительность: %s\nВремя: %s",
			data.BuildID,
			escapeValue(data.Name, 100),
			version,
			data.TotalFiles,
			formatUptime(maxInt64(0, int64(data.DurationSeconds))),
			date,
		))

	case "build.failed":
		version := formatVersion(data.McVersion, data.LoaderType, data.LoaderVersion)
		return render(fmt.Sprintf(
			"[Сборка] Ошибка сборки #%d (%s)\n\nВерсия: %s\nПопыток: %d\nПричина: %s\nВремя: %s",
			data.BuildID,
			escapeValue(data.Name, 100),
			version,
			data.Attempts,
			escapeValue(optionalText(data.Error, "неизвестна"), 300),
			date,
		))

	case "report.created":
		player := "анонимно"
		if strings.TrimSpace(data.Username) != "" {
			player = escapeValue(data.Username, 100)
		}
		version := formatVersion(optionalText(ptrString(data.MinecraftVer), ""), optionalText(ptrString(data.Loader), ""), nil)
		osName := escapeValue(optionalText(ptrString(data.OS), "неизвестно"), 200)
		return render(fmt.Sprintf(
			"[Краш-репорт #%d] %s\n\nТип: %s\nИгрок: %s · Устройство: %s\nВерсия: %s · ОС: %s\nВремя: %s",
			data.ReportID,
			escapeValue(optionalText(data.Title, "без заголовка"), 200),
			escapeValue(optionalText(data.Kind, "unknown"), 20),
			player,
			escapeValue(optionalText(data.DeviceID, "неизвестно"), 128),
			version,
			osName,
			date,
		))

	case "report.status_changed":
		return render(fmt.Sprintf(
			"Статус обращения по краш-репорту #%d изменён\n\nТема: %s\nСтатус: %s\nВремя: %s",
			data.ReportID,
			escapeValue(optionalText(data.Title, "без заголовка"), 200),
			reportStatusLabel(data.Status),
			date,
		))

	case "report.reply":
		return render(fmt.Sprintf(
			"Ответ по краш-репорту #%d\n\nТема: %s\nСтатус обращения: %s\n\n%s\n\nВремя: %s",
			data.ReportID,
			escapeValue(optionalText(data.Title, "без заголовка"), 200),
			reportStatusLabel(data.Status),
			escapeValue(optionalText(data.Reply, "—"), 2000),
			date,
		))

	case "announcement.group", "announcement.direct":
		message := renderAnnouncement(data)
		if eventType == "announcement.group" && data.ThreadID != nil && *data.ThreadID > 0 {
			message.ThreadID = *data.ThreadID
		}
		return message, nil

	case "application.submitted":
		player := "не указан"
		if strings.TrimSpace(data.Username) != "" {
			player = escapeValue(data.Username, 100)
			if strings.TrimSpace(data.TelegramUser) != "" {
				player += " (@" + escapeValue(data.TelegramUser, 64) + ")"
			}
		} else if strings.TrimSpace(data.TelegramUser) != "" {
			player = "@" + escapeValue(data.TelegramUser, 64)
		}
		return render(fmt.Sprintf(
			"Новая заявка #%d\n\nНабор: <b>%s</b> (#%d)\nИгрок: %s\nTelegram ID: %d",
			data.ApplicationID,
			escapeValue(optionalText(data.CampaignTitle, "без названия"), 120),
			data.CampaignID,
			player,
			data.TelegramID,
		))

	case "application.approved":
		body := "Заявка одобрена — добро пожаловать!"
		if strings.TrimSpace(data.ApprovedMessage) != "" {
			body = escapeValue(data.ApprovedMessage, 800)
		}
		accessLine := ""
		if data.GrantsAccess {
			accessLine = "\n\nДоступ к проекту открыт."
		}
		text := safeMessage(fmt.Sprintf(
			"Заявка одобрена\n\nНабор: <b>%s</b>\n\n%s%s",
			escapeValue(optionalText(data.CampaignTitle, "без названия"), 120),
			body,
			accessLine,
		))
		message := RenderedMessage{Text: text}
		if data.GrantsAccess {
			message.ReplyMarkup = &models.InlineKeyboardMarkup{
				InlineKeyboard: [][]models.InlineKeyboardButton{{
					{Text: "Скачать клиент", CallbackData: "dl:open"},
				}},
			}
		}
		return message, nil

	case "application.rejected":
		body := "Заявка отклонена."
		if strings.TrimSpace(data.RejectedMessage) != "" {
			body = escapeValue(data.RejectedMessage, 500)
		}
		comment := ""
		if strings.TrimSpace(data.DecisionComment) != "" {
			comment = "\n\nКомментарий:\n" + escapeValue(data.DecisionComment, 300)
		}
		resubmit := "Повторная подача недоступна."
		if data.AllowResubmit {
			if data.ResubmitHours > 0 {
				resubmit = fmt.Sprintf("Повторная подача будет доступна через %d ч.", data.ResubmitHours)
			} else {
				resubmit = "Повторная подача доступна."
			}
		}
		return render(fmt.Sprintf(
			"Заявка отклонена\n\nНабор: <b>%s</b>\n\n%s%s\n\n%s",
			escapeValue(optionalText(data.CampaignTitle, "без названия"), 120),
			body,
			comment,
			resubmit,
		))
	case "application.campaign_announced":
		title := escapeValue(optionalText(data.CampaignTitle, "Набор"), 200)
		isSurvey := strings.EqualFold(strings.TrimSpace(data.CampaignKind), "survey")
		kindLabel := "Набор"
		buttonLabel := "Подать заявку"
		if isSurvey {
			kindLabel = "Опрос"
			buttonLabel = "Пройти опрос"
		}
		bodyText := strings.TrimSpace(data.MessageText)
		if bodyText == "" {
			if isSurvey {
				bodyText = fmt.Sprintf("Открыт опрос «%s». Пройди опрос!", optionalText(data.CampaignTitle, "UnderMine"))
			} else {
				bodyText = fmt.Sprintf("Открыт набор «%s». Подавай заявку!", optionalText(data.CampaignTitle, "UnderMine"))
			}
		}
		text := fmt.Sprintf("<b>%s «%s»</b>\n\n%s", kindLabel, title, escapeValue(bodyText, 3800))
		message := RenderedMessage{Text: safeMessage(text)}
		if data.ThreadID != nil && *data.ThreadID > 0 {
			message.ThreadID = *data.ThreadID
		}
		if startPayload := campaignStartPayload(data.CampaignID, data.CampaignSlug); startPayload != "" && r.botUsername != "" {
			message.ReplyMarkup = &models.InlineKeyboardMarkup{
				InlineKeyboard: [][]models.InlineKeyboardButton{{
					{
						Text: buttonLabel,
						URL:  fmt.Sprintf("https://t.me/%s?start=%s", r.botUsername, startPayload),
					},
				}},
			}
		}
		return message, nil
	}

	return RenderedMessage{}, ErrUnknownEventType
}

// maxTelegramStartPayloadLen is the Telegram deep-link start parameter limit.
const maxTelegramStartPayloadLen = 64

// campaignStartPayload builds a short, Telegram-safe deep-link payload. Campaign IDs keep
// the payload compact even for long slugs; legacy slug payloads are kept only when they fit.
func campaignStartPayload(campaignID int64, slug string) string {
	if campaignID > 0 {
		return "apply_" + strconv.FormatInt(campaignID, 10)
	}
	slug = strings.TrimSpace(slug)
	if slug == "" || len("apply_")+len(slug) > maxTelegramStartPayloadLen {
		return ""
	}
	for _, r := range slug {
		if (r >= 'a' && r <= 'z') || (r >= 'A' && r <= 'Z') ||
			(r >= '0' && r <= '9') || r == '_' || r == '-' {
			continue
		}
		return ""
	}
	return "apply_" + slug
}

func safeMessage(text string) string {
	if utf8.RuneCountInString(text) <= maxTelegramMessageRunes {
		return text
	}
	return string([]rune(text)[:maxTelegramMessageRunes])
}

func displayName(realName, username string) string {
	name := strings.TrimSpace(realName)
	if name == "" {
		name = strings.TrimSpace(username)
	}
	if name == "" {
		name = "игрок"
	}
	return escapeValue(name, 64)
}

func escapeValue(value string, maxRunes int) string {
	return html.EscapeString(truncateRunes(strings.TrimSpace(value), maxRunes))
}

// escapeValueWithin returns HTML-escaped text bounded to maxRunes runes. Truncation
// happens before escaping so entities such as &lt; are never cut in half.
func escapeValueWithin(value string, maxRunes int) string {
	value = strings.TrimSpace(value)
	if value == "" || maxRunes <= 0 {
		return ""
	}
	full := html.EscapeString(value)
	if utf8.RuneCountInString(full) <= maxRunes {
		return full
	}
	if maxRunes == 1 {
		return "…"
	}

	runes := []rune(value)
	budget := maxRunes - 1
	low, high := 0, len(runes)
	for low < high {
		mid := (low + high + 1) / 2
		candidate := html.EscapeString(string(runes[:mid]))
		if utf8.RuneCountInString(candidate) <= budget {
			low = mid
		} else {
			high = mid - 1
		}
	}
	if low == 0 {
		return "…"
	}
	return html.EscapeString(string(runes[:low])) + "…"
}

func renderAnnouncement(data notificationPayload) RenderedMessage {
	title := strings.TrimSpace(data.Title)
	body := strings.TrimSpace(data.MessageText)

	var text string
	switch {
	case title == "":
		text = escapeValueWithin(body, maxTelegramMessageRunes)
	case body == "":
		text = "<b>" + escapeValueWithin(title, maxTelegramMessageRunes-7) + "</b>"
	default:
		// Reserve at least one rune for the body so both requested parts are shown.
		titleHTML := escapeValueWithin(title, maxTelegramMessageRunes-10)
		bodyBudget := maxTelegramMessageRunes - 9 - utf8.RuneCountInString(titleHTML)
		bodyHTML := escapeValueWithin(body, bodyBudget)
		text = "<b>" + titleHTML + "</b>\n\n" + bodyHTML
	}

	return RenderedMessage{Text: safeMessage(text)}
}

func optionalText(value, fallback string) string {
	if strings.TrimSpace(value) == "" {
		return fallback
	}
	return strings.TrimSpace(value)
}

func ptrString(value *string) string {
	if value == nil {
		return ""
	}
	return strings.TrimSpace(*value)
}

func truncateRunes(value string, maxRunes int) string {
	if maxRunes <= 0 {
		return ""
	}
	runes := []rune(value)
	if len(runes) <= maxRunes {
		return value
	}
	if maxRunes == 1 {
		return "…"
	}
	return string(runes[:maxRunes-1]) + "…"
}

func reportStatusLabel(status string) string {
	switch strings.ToLower(strings.TrimSpace(status)) {
	case "new":
		return "Новый"
	case "investigating":
		return "В работе"
	case "resolved":
		return "Решён"
	default:
		return escapeValue(optionalText(status, "неизвестно"), 40)
	}
}

func (r HTMLRenderer) formatDate(unixSeconds int64) string {
	if unixSeconds <= 0 {
		return "неизвестно"
	}
	return tz.FormatDateTime(time.Unix(unixSeconds, 0), r.location())
}

func formatVersion(mcVersion, loaderType string, loaderVersion *string) string {
	mc := strings.TrimSpace(mcVersion)
	loader := strings.TrimSpace(loaderType)
	version := strings.TrimSpace(ptrString(loaderVersion))
	loaderPart := ""
	if loader != "" && version != "" {
		loaderPart = fmt.Sprintf("%s %s", escapeValue(loader, 64), escapeValue(version, 64))
	} else if loader != "" {
		loaderPart = escapeValue(loader, 64)
	}
	switch {
	case mc != "" && loaderPart != "":
		return fmt.Sprintf("%s (%s)", escapeValue(mc, 64), loaderPart)
	case mc != "":
		return escapeValue(mc, 64)
	case loaderPart != "":
		return loaderPart
	default:
		return "неизвестно"
	}
}

func formatFloat(value float64) string {
	return strconv.FormatFloat(value, 'f', 1, 64)
}

func formatUptime(seconds int64) string {
	if seconds < 0 {
		seconds = 0
	}
	days := seconds / 86400
	hours := (seconds % 86400) / 3600
	minutes := (seconds % 3600) / 60
	switch {
	case days > 0:
		return fmt.Sprintf("%d д %d ч", days, hours)
	case hours > 0:
		return fmt.Sprintf("%d ч %d мин", hours, minutes)
	case minutes > 0:
		return fmt.Sprintf("%d мин", minutes)
	default:
		return fmt.Sprintf("%d сек", seconds)
	}
}

func maxInt64(a, b int64) int64 {
	if a > b {
		return a
	}
	return b
}
