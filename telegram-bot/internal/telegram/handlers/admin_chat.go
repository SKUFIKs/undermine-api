package handlers

import (
	"context"
	"fmt"
	"sort"
	"strconv"
	"strings"
	"unicode/utf8"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/tz"
)

const adminChatPageSize = 15

// Chat handles /chat (hidden from the visible command menu).
func (h *Handler) Chat(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}
	command, _ := parseCommand(message.Text)
	if command != "/chat" {
		h.Default(ctx, nil, update)
		return
	}
	if message.Chat.Type != models.ChatTypePrivate {
		return
	}

	response, err := h.api.GetAdminChat(ctx, message.From.ID, nil, 1, adminChatPageSize)
	if err != nil {
		h.observeAdmin("chat_view", adminFailureMetricResult(err))
		result := h.adminErrorResult(ctx, err)
		h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard, commandChat, result.Result)
		return
	}
	if response == nil {
		h.observeAdmin("chat_view", "api_error")
		h.send(ctx, message.Chat.ID, temporaryMessage, commandChat, "api_error")
		return
	}
	if !response.Enabled || len(response.Servers) == 0 {
		h.observeAdmin("chat_view", "success")
		screen := adminChatEmptyScreen(nil)
		h.sendWithKeyboard(ctx, message.Chat.ID, screen.Text, screen.Keyboard, commandChat, "success")
		return
	}
	if len(response.Servers) == 1 {
		serverID := response.Servers[0].ServerID
		page, err := h.api.GetAdminChat(ctx, message.From.ID, &serverID, 1, adminChatPageSize)
		if err != nil {
			h.observeAdmin("chat_view", adminFailureMetricResult(err))
			result := h.adminErrorResult(ctx, err)
			h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard, commandChat, result.Result)
			return
		}
		if page == nil {
			h.observeAdmin("chat_view", "api_error")
			h.send(ctx, message.Chat.ID, temporaryMessage, commandChat, "api_error")
			return
		}
		h.observeAdmin("chat_view", "success")
		screen := h.adminChatScreen(page, response.Servers[0].ServerName)
		h.sendWithKeyboard(ctx, message.Chat.ID, screen.Text, screen.Keyboard, commandChat, "success")
		return
	}

	h.observeAdmin("chat_view", "success")
	screen := adminChatServerPicker(response.Servers)
	h.sendWithKeyboard(ctx, message.Chat.ID, screen.Text, screen.Keyboard, commandChat, "success")
}

func (h *Handler) HandleAdminChatCallback(
	ctx context.Context,
	userID int64,
	action string,
	arg string,
) CallbackResult {
	switch action {
	case "pick":
		response, err := h.api.GetAdminChat(ctx, userID, nil, 1, adminChatPageSize)
		if err != nil {
			h.observeAdmin("chat_view", adminFailureMetricResult(err))
			return h.adminErrorResult(ctx, err)
		}
		if response == nil {
			h.observeAdmin("chat_view", "api_error")
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
		if !response.Enabled || len(response.Servers) == 0 {
			h.observeAdmin("chat_view", "success")
			return adminChatEmptyScreen(response.Servers)
		}
		if len(response.Servers) == 1 {
			serverID := response.Servers[0].ServerID
			return h.adminChatPage(ctx, userID, serverID, 1)
		}
		h.observeAdmin("chat_view", "success")
		return adminChatServerPicker(response.Servers)

	case "srv":
		parts := strings.SplitN(arg, ":", 2)
		if len(parts) != 2 {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		serverID, ok := parseAdminID(parts[0])
		page, err := strconv.Atoi(parts[1])
		if !ok || err != nil || page < 1 {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		return h.adminChatPage(ctx, userID, serverID, page)
	}
	return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
}

func (h *Handler) adminChatPage(
	ctx context.Context,
	userID int64,
	serverID int64,
	page int,
) CallbackResult {
	response, err := h.api.GetAdminChat(ctx, userID, &serverID, page, adminChatPageSize)
	if err != nil {
		h.observeAdmin("chat_view", adminFailureMetricResult(err))
		return h.adminErrorResult(ctx, err)
	}
	if response == nil {
		h.observeAdmin("chat_view", "api_error")
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}
	if !response.Enabled {
		h.observeAdmin("chat_view", "success")
		return adminChatEmptyScreen(response.Servers)
	}
	h.observeAdmin("chat_view", "success")

	serverName := ""
	for _, server := range response.Servers {
		if server.ServerID == serverID {
			serverName = server.ServerName
			break
		}
	}
	if serverName == "" && len(response.Items) > 0 {
		serverName = response.Items[0].ServerName
	}
	return h.adminChatScreen(response, serverName)
}

func adminChatServerPicker(servers []api.AdminChatServer) CallbackResult {
	rows := make([][]models.InlineKeyboardButton, 0, len(servers)+1)
	for _, server := range servers {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton(escapeAdminText(server.ServerName, 64),
				fmt.Sprintf("adm:chat:srv:%d:1", server.ServerID)),
		})
	}
	rows = append(rows, adminMenuButton())
	return CallbackResult{
		Text:     "Игровой чат\n\nВыберите сервер:",
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func adminChatEmptyScreen(servers []api.AdminChatServer) CallbackResult {
	rows := make([][]models.InlineKeyboardButton, 0, 2)
	if len(servers) > 1 {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton("Другой сервер", "adm:chat:pick"),
		})
	}
	rows = append(rows, adminMenuButton())
	return CallbackResult{
		Text:     "Сообщений в чате пока нет.",
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func (h *Handler) adminChatScreen(response *api.AdminChatResponse, serverName string) CallbackResult {
	if response == nil || len(response.Items) == 0 {
		return adminChatEmptyScreen(responseServers(response))
	}
	if serverName == "" {
		serverName = "Игровой чат"
	}

	items := append([]api.AdminChatMessage(nil), response.Items...)
	sort.SliceStable(items, func(i, j int) bool {
		if items[i].SentAt == items[j].SentAt {
			return items[i].ID < items[j].ID
		}
		return items[i].SentAt < items[j].SentAt
	})

	page := response.Page
	if page < 1 {
		page = 1
	}
	header := fmt.Sprintf("Игровой чат — %s (стр. %d)", escapeAdminText(serverName, 64), page)
	var b strings.Builder
	b.WriteString(header)
	const maxMessageRunes = 4096
	truncated := false
	for _, item := range items {
		line := fmt.Sprintf("\n%s: %s",
			escapeAdminText(item.PlayerName, 64),
			escapeAdminText(item.Message, 500),
		)
		if utf8.RuneCountInString(b.String())+utf8.RuneCountInString(line)+60 > maxMessageRunes {
			truncated = true
			break
		}
		b.WriteString(line)
	}
	if truncated {
		b.WriteString("\n…")
	}
	b.WriteString("\n\nОбновлено: ")
	b.WriteString(tz.FormatClock(h.now(), h.location()))

	serverID := int64(0)
	if len(response.Servers) > 0 {
		for _, server := range response.Servers {
			if server.ServerName == serverName {
				serverID = server.ServerID
				break
			}
		}
		if serverID == 0 {
			serverID = response.Servers[0].ServerID
		}
	}
	if len(response.Servers) == 0 && len(items) > 0 {
		serverID = items[0].ServerID
	}

	rows := make([][]models.InlineKeyboardButton, 0, 4)
	refreshData := fmt.Sprintf("adm:chat:srv:%d:%d", serverID, page)
	rows = append(rows, []models.InlineKeyboardButton{
		callbackButton("Обновить", refreshData),
	})
	var pager []models.InlineKeyboardButton
	if page > 1 {
		pager = append(pager, callbackButton("← Новее", fmt.Sprintf("adm:chat:srv:%d:%d", serverID, page-1)))
	}
	if page < response.TotalPages {
		pager = append(pager, callbackButton("Старше →", fmt.Sprintf("adm:chat:srv:%d:%d", serverID, page+1)))
	}
	if len(pager) > 0 {
		rows = append(rows, pager)
	}
	rows = append(rows,
		[]models.InlineKeyboardButton{callbackButton("Другой сервер", "adm:chat:pick")},
		adminMenuButton(),
	)
	return CallbackResult{
		Text:     b.String(),
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func responseServers(response *api.AdminChatResponse) []api.AdminChatServer {
	if response == nil {
		return nil
	}
	return response.Servers
}
