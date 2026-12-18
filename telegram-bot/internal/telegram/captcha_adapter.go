package telegram

import (
	"context"
	"errors"
	"log/slog"
	"path"
	"strings"
	"time"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/captcha"
)

type captchaTelegramAdapter struct {
	bot      *bot.Bot
	provider captcha.Provider
	token    string
	logger   *slog.Logger
}

func newCaptchaTelegramAdapter(
	sdkBot *bot.Bot,
	provider captcha.Provider,
	token string,
	logger *slog.Logger,
) *captchaTelegramAdapter {
	if logger == nil {
		logger = slog.Default()
	}
	return &captchaTelegramAdapter{
		bot:      sdkBot,
		provider: provider,
		token:    token,
		logger:   logger,
	}
}

func (a *captchaTelegramAdapter) ApproveChatJoinRequest(
	ctx context.Context,
	chatID, userID int64,
) error {
	if a == nil || a.bot == nil {
		return errors.New("telegram bot is not initialized")
	}
	err := retryTelegram(ctx, func() error {
		_, err := a.bot.ApproveChatJoinRequest(ctx, &bot.ApproveChatJoinRequestParams{
			ChatID: chatID,
			UserID: userID,
		})
		return err
	})
	return wrapTelegramError("approve chat join request", err, a.token)
}

func (a *captchaTelegramAdapter) DeclineChatJoinRequest(
	ctx context.Context,
	chatID, userID int64,
) error {
	if a == nil || a.bot == nil {
		return errors.New("telegram bot is not initialized")
	}
	err := retryTelegram(ctx, func() error {
		_, err := a.bot.DeclineChatJoinRequest(ctx, &bot.DeclineChatJoinRequestParams{
			ChatID: chatID,
			UserID: userID,
		})
		return err
	})
	return wrapTelegramError("decline chat join request", err, a.token)
}

func (a *captchaTelegramAdapter) AnswerCallbackQuery(
	ctx context.Context,
	callbackID, text string,
	alert bool,
) error {
	if a == nil || a.bot == nil {
		return errors.New("telegram bot is not initialized")
	}
	err := retryTelegram(ctx, func() error {
		_, err := a.bot.AnswerCallbackQuery(ctx, &bot.AnswerCallbackQueryParams{
			CallbackQueryID: callbackID,
			Text:            text,
			ShowAlert:       alert,
		})
		return err
	})
	return wrapTelegramError("answer telegram callback query", err, a.token)
}

func (a *captchaTelegramAdapter) SendPhoto(
	ctx context.Context,
	chatID int64,
	relativePath, caption string,
	keyboard *models.InlineKeyboardMarkup,
) (int, error) {
	if a == nil || a.bot == nil || a.provider == nil {
		return 0, errors.New("telegram captcha adapter is not initialized")
	}

	if fileID, ok := a.provider.GetFileID(relativePath); ok {
		var message *models.Message
		err := retryTelegram(ctx, func() error {
			var sendErr error
			message, sendErr = a.bot.SendPhoto(ctx, &bot.SendPhotoParams{
				ChatID:      chatID,
				Photo:       &models.InputFileString{Data: fileID},
				Caption:     caption,
				ParseMode:   models.ParseModeHTML,
				ReplyMarkup: keyboard,
			})
			return sendErr
		})
		if err == nil {
			return telegramMessageID(message), nil
		}
		if !isInvalidFileIDError(err) {
			return 0, wrapTelegramError("send captcha photo", err, a.token)
		}
		a.provider.DeleteFileID(relativePath)
		a.logger.DebugContext(ctx, "cached captcha file_id rejected by Telegram; uploading image")
	}

	var message *models.Message
	err := retryTelegram(ctx, func() error {
		reader, err := a.provider.OpenPhoto(relativePath)
		if err != nil {
			return err
		}
		defer reader.Close()

		var sendErr error
		message, sendErr = a.bot.SendPhoto(ctx, &bot.SendPhotoParams{
			ChatID: chatID,
			Photo: &models.InputFileUpload{
				Filename: path.Base(relativePath),
				Data:     reader,
			},
			Caption:     caption,
			ParseMode:   models.ParseModeHTML,
			ReplyMarkup: keyboard,
		})
		return sendErr
	})
	if err != nil {
		return 0, wrapTelegramError("send captcha photo", err, a.token)
	}

	a.cachePhotoFileID(relativePath, message)
	return telegramMessageID(message), nil
}

func (a *captchaTelegramAdapter) EditPhoto(
	ctx context.Context,
	chatID int64,
	messageID int,
	relativePath, caption string,
	keyboard *models.InlineKeyboardMarkup,
) error {
	if a == nil || a.bot == nil || a.provider == nil {
		return errors.New("telegram captcha adapter is not initialized")
	}

	if fileID, ok := a.provider.GetFileID(relativePath); ok {
		var edited *models.Message
		err := retryTelegram(ctx, func() error {
			var editErr error
			edited, editErr = a.bot.EditMessageMedia(ctx, &bot.EditMessageMediaParams{
				ChatID:    chatID,
				MessageID: messageID,
				Media: &models.InputMediaPhoto{
					Media:     fileID,
					Caption:   caption,
					ParseMode: models.ParseModeHTML,
				},
				ReplyMarkup: keyboard,
			})
			return editErr
		})
		if err == nil {
			a.cachePhotoFileID(relativePath, edited)
			return nil
		}
		if !isInvalidFileIDError(err) {
			return wrapTelegramError("edit captcha photo", err, a.token)
		}
		a.provider.DeleteFileID(relativePath)
		a.logger.DebugContext(ctx, "cached captcha file_id rejected while editing; uploading image")
	}

	var edited *models.Message
	err := retryTelegram(ctx, func() error {
		reader, err := a.provider.OpenPhoto(relativePath)
		if err != nil {
			return err
		}
		defer reader.Close()

		fileName := path.Base(relativePath)
		var editErr error
		edited, editErr = a.bot.EditMessageMedia(ctx, &bot.EditMessageMediaParams{
			ChatID:    chatID,
			MessageID: messageID,
			Media: &models.InputMediaPhoto{
				Media:           "attach://" + fileName,
				MediaAttachment: reader,
				Caption:         caption,
				ParseMode:       models.ParseModeHTML,
			},
			ReplyMarkup: keyboard,
		})
		return editErr
	})
	if err != nil {
		return wrapTelegramError("edit captcha photo", err, a.token)
	}
	a.cachePhotoFileID(relativePath, edited)
	return nil
}

func (a *captchaTelegramAdapter) EditCaption(
	ctx context.Context,
	chatID int64,
	messageID int,
	caption string,
	keyboard *models.InlineKeyboardMarkup,
) error {
	if a == nil || a.bot == nil {
		return errors.New("telegram bot is not initialized")
	}
	err := retryTelegram(ctx, func() error {
		_, err := a.bot.EditMessageCaption(ctx, &bot.EditMessageCaptionParams{
			ChatID:      chatID,
			MessageID:   messageID,
			Caption:     caption,
			ParseMode:   models.ParseModeHTML,
			ReplyMarkup: keyboard,
		})
		return err
	})
	return wrapTelegramError("edit captcha caption", err, a.token)
}

func (a *captchaTelegramAdapter) DeleteMessage(
	ctx context.Context,
	chatID int64,
	messageID int,
) error {
	if a == nil || a.bot == nil {
		return errors.New("telegram bot is not initialized")
	}
	err := retryTelegram(ctx, func() error {
		_, err := a.bot.DeleteMessage(ctx, &bot.DeleteMessageParams{
			ChatID:    chatID,
			MessageID: messageID,
		})
		return err
	})
	return wrapTelegramError("delete captcha message", err, a.token)
}

func (a *captchaTelegramAdapter) cachePhotoFileID(relativePath string, message *models.Message) {
	if a == nil || a.provider == nil || message == nil || len(message.Photo) == 0 {
		return
	}
	fileID := message.Photo[len(message.Photo)-1].FileID
	if fileID != "" {
		a.provider.SetFileID(relativePath, fileID)
	}
}

func telegramMessageID(message *models.Message) int {
	if message == nil {
		return 0
	}
	return message.ID
}

func retryTelegram(ctx context.Context, call func() error) error {
	const maxAttempts = 3
	for attempt := 0; attempt < maxAttempts; attempt++ {
		err := call()
		if err == nil {
			return nil
		}
		var tooMany *bot.TooManyRequestsError
		if !errors.As(err, &tooMany) || attempt == maxAttempts-1 {
			return err
		}
		delay := time.Duration(tooMany.RetryAfter) * time.Second
		if delay <= 0 {
			delay = time.Second
		}
		if delay > 30*time.Second {
			delay = 30 * time.Second
		}
		timer := time.NewTimer(delay)
		select {
		case <-ctx.Done():
			timer.Stop()
			return ctx.Err()
		case <-timer.C:
		}
	}
	return nil
}

func isInvalidFileIDError(err error) bool {
	if err == nil {
		return false
	}
	text := strings.ToLower(err.Error())
	return strings.Contains(text, "wrong file identifier") ||
		strings.Contains(text, "file identifier") ||
		strings.Contains(text, "file_id") ||
		strings.Contains(text, "file id") ||
		strings.Contains(text, "file_reference")
}

var _ captcha.TelegramClient = (*captchaTelegramAdapter)(nil)
