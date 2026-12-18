package notifications

import (
	"context"
	"errors"
	"fmt"
	"strings"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"
)

// SendOutcome is the bounded delivery result reported back to the API.
type SendOutcome struct {
	Outcome           string
	RetryAfterSeconds int
	ErrorCode         string
}

// Sender delivers one HTML message to a Telegram chat.
type Sender interface {
	Send(
		ctx context.Context,
		chatID int64,
		threadID int,
		text string,
		replyMarkup *models.InlineKeyboardMarkup,
	) SendOutcome
}

// TelegramSender wraps the Telegram Bot API client without starting long polling.
type TelegramSender struct {
	bot   *bot.Bot
	token string
}

// NewTelegramSender creates a sender; extra bot options are useful in tests.
func NewTelegramSender(token string, options ...bot.Option) (*TelegramSender, error) {
	opts := append([]bot.Option{bot.WithSkipGetMe()}, options...)
	client, err := bot.New(token, opts...)
	if err != nil {
		return nil, fmt.Errorf("create telegram sender: %s", redactBotToken(err.Error(), token))
	}
	return &TelegramSender{bot: client, token: token}, nil
}

func (s *TelegramSender) Send(
	ctx context.Context,
	chatID int64,
	threadID int,
	text string,
	replyMarkup *models.InlineKeyboardMarkup,
) SendOutcome {
	if s == nil || s.bot == nil {
		return SendOutcome{Outcome: "retry", ErrorCode: "telegram_network"}
	}

	params := &bot.SendMessageParams{
		ChatID:    chatID,
		Text:      text,
		ParseMode: models.ParseModeHTML,
	}
	if replyMarkup != nil {
		params.ReplyMarkup = replyMarkup
	}
	if threadID > 0 {
		params.MessageThreadID = threadID
	}
	_, err := s.bot.SendMessage(ctx, params)
	if err == nil {
		return SendOutcome{Outcome: "sent"}
	}

	var tooMany *bot.TooManyRequestsError
	if errors.As(err, &tooMany) {
		retryAfter := tooMany.RetryAfter
		if retryAfter < 1 {
			retryAfter = 1
		}
		return SendOutcome{
			Outcome:           "retry",
			RetryAfterSeconds: retryAfter,
			ErrorCode:         "telegram_429",
		}
	}
	if errors.Is(err, bot.ErrorForbidden) {
		return SendOutcome{Outcome: "blocked", ErrorCode: "bot_blocked_by_user"}
	}
	if errors.Is(err, bot.ErrorBadRequest) {
		return SendOutcome{Outcome: "failed", ErrorCode: "telegram_400"}
	}
	if errors.Is(err, bot.ErrorUnauthorized) ||
		errors.Is(err, bot.ErrorNotFound) ||
		errors.Is(err, bot.ErrorConflict) {
		return SendOutcome{Outcome: "failed", ErrorCode: "telegram_4xx"}
	}

	return SendOutcome{Outcome: "retry", ErrorCode: "telegram_network"}
}

func redactBotToken(value, token string) string {
	if token == "" {
		return value
	}
	return strings.ReplaceAll(value, token, "[redacted]")
}
