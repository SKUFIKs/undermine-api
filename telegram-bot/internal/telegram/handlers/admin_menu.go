package handlers

import (
	"context"
	"fmt"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

const adminMenuTitle = "Панель управления UnderMine"

func adminPermission(me *api.AdminMe, permission string) bool {
	if me == nil {
		return false
	}
	if me.Role == "admin" {
		return true
	}
	for _, granted := range me.Permissions {
		if granted == permission {
			return true
		}
	}
	return false
}

func adminMenuResult(me *api.AdminMe) CallbackResult {
	if me == nil {
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}
	if !adminPermission(me, "reports.view") &&
		!adminPermission(me, "servers.view") &&
		!adminPermission(me, "users.ban") {
		return CallbackResult{Text: adminDeniedText, Result: "user_error"}
	}

	maintenance := "Выключен"
	if me.MaintenanceEnabled {
		maintenance = "Включён"
	}
	text := fmt.Sprintf(
		"%s\nВы вошли как: %s (%s)\nРежим техработ: %s\n\nВыберите раздел:",
		adminMenuTitle,
		escapedName(me.RealName, me.Username),
		roleLabel(me.Role),
		maintenance,
	)

	rows := make([][]models.InlineKeyboardButton, 0, 6)
	if adminPermission(me, "reports.view") {
		label := "Краш-репорты"
		if me.NewReportsCount != nil && *me.NewReportsCount > 0 {
			label = fmt.Sprintf("Краш-репорты (%d новых)", *me.NewReportsCount)
		}
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton(label, "adm:rep:list:new:1"),
		})
	}
	if adminPermission(me, "servers.view") {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton("Игровой чат", "adm:chat:pick"),
		})
	}
	if adminPermission(me, "users.ban") {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton("Поиск игрока", "adm:usr:search"),
		})
	}
	if me.Role == "admin" {
		downloadsState := "Выкл"
		if me.ClientDownloadsEnabled {
			downloadsState = "Вкл"
		}
		maintenanceState := "Выкл"
		if me.MaintenanceEnabled {
			maintenanceState = "Вкл"
		}
		rows = append(rows,
			[]models.InlineKeyboardButton{
				callbackButton("Выдача клиента: "+downloadsState, "adm:dl:view"),
			},
			[]models.InlineKeyboardButton{
				callbackButton("Техработы: "+maintenanceState, "adm:mnt:view"),
			},
		)
	}
	rows = append(rows, []models.InlineKeyboardButton{
		callbackButton("Закрыть", "adm:close"),
	})

	return CallbackResult{
		Text:     text,
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func (h *Handler) HandleAdminMenuCallback(
	ctx context.Context,
	userID int64,
	action string,
	_ string,
) CallbackResult {
	switch action {
	case "menu":
		me, err := h.api.GetAdminMe(ctx, userID)
		if err != nil {
			return h.adminErrorResult(ctx, err)
		}
		if me == nil {
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
		return adminMenuResult(me)

	case "close":
		return CallbackResult{
			Text:     "Админ-меню закрыто.",
			Keyboard: emptyInlineKeyboard(),
			Result:   "success",
		}
	}
	return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
}

func adminMenuButton() []models.InlineKeyboardButton {
	return []models.InlineKeyboardButton{callbackButton("В админ-меню", "adm:menu")}
}

func (h *Handler) adminHasPermission(ctx context.Context, userID int64, permission string) bool {
	me, err := h.api.GetAdminMe(ctx, userID)
	if err != nil || me == nil {
		return false
	}
	return adminPermission(me, permission)
}
