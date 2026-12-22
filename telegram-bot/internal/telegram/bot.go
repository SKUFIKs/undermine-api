// Package telegram wires the Telegram SDK, middleware and command handlers together.
package telegram

import (
	"context"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"net/http"
	"strings"
	"sync"
	"time"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	botapi "github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/captcha"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/metrics"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/telegram/handlers"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/tz"
)

// Service owns the long-polling Telegram bot.
type Service struct {
	bot             *bot.Bot
	logger          *slog.Logger
	token           string
	botUsername     string
	supportGroupID  int64
	handler         *handlers.Handler
	commandsMu      sync.Mutex
	availabilitySig string
}

type chatSyncClient interface {
	SyncChat(
		ctx context.Context,
		request botapi.TelegramKnownChatSyncRequest,
	) (*botapi.TelegramKnownChat, error)
}

// SetTimeZoneProvider injects the shared runtime time zone provider used to format dates.
func (s *Service) SetTimeZoneProvider(provider *tz.Provider) {
	if s != nil && s.handler != nil {
		s.handler.SetTimeZoneProvider(provider)
	}
}

type botMessenger struct {
	bot        *bot.Bot
	token      string
	fileClient *http.Client
}

type boundedTelegramFileReader struct {
	reader io.Reader
	closer io.Closer
	max    int64
	total  int64
}

func (r *boundedTelegramFileReader) Read(p []byte) (int, error) {
	n, err := r.reader.Read(p)
	r.total += int64(n)
	if r.total > r.max {
		return n, fmt.Errorf("telegram file exceeds %d bytes limit", r.max)
	}
	return n, err
}

func (r *boundedTelegramFileReader) Close() error {
	if r.closer == nil {
		return nil
	}
	return r.closer.Close()
}

func (m *botMessenger) DownloadFile(
	ctx context.Context,
	fileID string,
	maxBytes int64,
) (io.ReadCloser, error) {
	if m == nil || m.bot == nil {
		return nil, errors.New("telegram bot is not initialized")
	}
	if maxBytes <= 0 {
		maxBytes = 10 * 1024 * 1024
	}

	file, err := m.bot.GetFile(ctx, &bot.GetFileParams{FileID: fileID})
	if err != nil {
		return nil, fmt.Errorf("get telegram file: %s", redactToken(err.Error(), m.token))
	}
	if file == nil {
		return nil, errors.New("get telegram file: empty response")
	}
	downloadLink := m.bot.FileDownloadLink(file)
	request, err := http.NewRequestWithContext(ctx, http.MethodGet, downloadLink, nil)
	if err != nil {
		return nil, fmt.Errorf("build telegram file request: %s", redactToken(err.Error(), m.token))
	}

	client := m.fileClient
	if client == nil {
		client = http.DefaultClient
	}
	response, err := client.Do(request)
	if err != nil {
		return nil, fmt.Errorf("download telegram file: %s", redactToken(err.Error(), m.token))
	}
	if response.StatusCode < http.StatusOK || response.StatusCode >= http.StatusMultipleChoices {
		_, _ = io.Copy(io.Discard, io.LimitReader(response.Body, 512))
		_ = response.Body.Close()
		return nil, fmt.Errorf("download telegram file: status %d", response.StatusCode)
	}

	return &boundedTelegramFileReader{
		reader: io.LimitReader(response.Body, maxBytes+1),
		closer: response.Body,
		max:    maxBytes,
	}, nil
}

// telemetryError keeps errors.Is/As working (e.g. 403 Forbidden detection) while the
// error text remains token-redacted.
type telemetryError struct {
	err     error
	message string
}

func (e *telemetryError) Error() string { return e.message }
func (e *telemetryError) Unwrap() error { return e.err }

func wrapTelegramError(prefix string, err error, token string) error {
	if err == nil {
		return nil
	}
	return &telemetryError{
		err:     err,
		message: fmt.Sprintf("%s: %s", prefix, redactToken(err.Error(), token)),
	}
}

func (m *botMessenger) optionsParams(chatID int64, options handlers.SupportMessageOptions) *bot.SendMessageParams {
	params := &bot.SendMessageParams{
		ChatID:    chatID,
		ParseMode: models.ParseModeHTML,
	}
	if options.ThreadID != 0 {
		params.MessageThreadID = options.ThreadID
	}
	if options.Keyboard != nil {
		params.ReplyMarkup = options.Keyboard
	}
	if options.ReplyToMessageID != 0 {
		params.ReplyParameters = &models.ReplyParameters{
			MessageID: options.ReplyToMessageID,
		}
	}
	if options.ForceReply {
		// In a group, selective ForceReply only targets @mentioned users or the author of
		// a replied-to user message. Our support prompt replies to the bot's own ticket card,
		// so Selective must be false; otherwise Telegram does not force anyone to reply.
		params.ReplyMarkup = &models.ForceReply{ForceReply: true, Selective: false}
	}
	return params
}

func (m *botMessenger) SendMessage(ctx context.Context, chatID int64, text string) error {
	return m.SendMessageWithKeyboard(ctx, chatID, text, nil)
}

func (m *botMessenger) SendMessageWithKeyboard(
	ctx context.Context,
	chatID int64,
	text string,
	keyboard *models.InlineKeyboardMarkup,
) error {
	_, err := m.SendMessageWithOptions(ctx, chatID, text, handlers.SupportMessageOptions{Keyboard: keyboard})
	return err
}

func (m *botMessenger) SendMessageWithOptions(
	ctx context.Context,
	chatID int64,
	text string,
	options handlers.SupportMessageOptions,
) (int, error) {
	if m.bot == nil {
		return 0, errors.New("telegram bot is not initialized")
	}

	params := m.optionsParams(chatID, options)
	params.Text = text

	message, err := m.bot.SendMessage(ctx, params)
	if err != nil {
		return 0, wrapTelegramError("send telegram message", err, m.token)
	}
	if message == nil {
		return 0, nil
	}
	return message.ID, nil
}

func (m *botMessenger) SendPhoto(
	ctx context.Context,
	chatID int64,
	fileID string,
	caption string,
	options handlers.SupportMessageOptions,
) (int, error) {
	return m.sendMedia(ctx, chatID, true, fileID, caption, options)
}

func (m *botMessenger) SendDocument(
	ctx context.Context,
	chatID int64,
	fileID string,
	caption string,
	options handlers.SupportMessageOptions,
) (int, error) {
	return m.sendMedia(ctx, chatID, false, fileID, caption, options)
}

func (m *botMessenger) sendMedia(
	ctx context.Context,
	chatID int64,
	photo bool,
	fileID string,
	caption string,
	options handlers.SupportMessageOptions,
) (int, error) {
	if m.bot == nil {
		return 0, errors.New("telegram bot is not initialized")
	}

	var message *models.Message
	var err error
	if photo {
		params := &bot.SendPhotoParams{
			ChatID:    chatID,
			Photo:     &models.InputFileString{Data: fileID},
			Caption:   caption,
			ParseMode: models.ParseModeHTML,
		}
		if options.ThreadID != 0 {
			params.MessageThreadID = options.ThreadID
		}
		if options.ReplyToMessageID != 0 {
			params.ReplyParameters = &models.ReplyParameters{MessageID: options.ReplyToMessageID}
		}
		if options.Keyboard != nil {
			params.ReplyMarkup = options.Keyboard
		}
		message, err = m.bot.SendPhoto(ctx, params)
	} else {
		params := &bot.SendDocumentParams{
			ChatID:    chatID,
			Document:  &models.InputFileString{Data: fileID},
			Caption:   caption,
			ParseMode: models.ParseModeHTML,
		}
		if options.ThreadID != 0 {
			params.MessageThreadID = options.ThreadID
		}
		if options.ReplyToMessageID != 0 {
			params.ReplyParameters = &models.ReplyParameters{MessageID: options.ReplyToMessageID}
		}
		if options.Keyboard != nil {
			params.ReplyMarkup = options.Keyboard
		}
		message, err = m.bot.SendDocument(ctx, params)
	}
	if err != nil {
		return 0, wrapTelegramError("send telegram media", err, m.token)
	}
	if message == nil {
		return 0, nil
	}
	return message.ID, nil
}

func (m *botMessenger) EditMessage(
	ctx context.Context,
	chatID int64,
	messageID int,
	text string,
	keyboard *models.InlineKeyboardMarkup,
) error {
	if m.bot == nil {
		return errors.New("telegram bot is not initialized")
	}

	params := &bot.EditMessageTextParams{
		ChatID:    chatID,
		MessageID: messageID,
		Text:      text,
		ParseMode: models.ParseModeHTML,
	}
	if keyboard != nil {
		params.ReplyMarkup = keyboard
	}

	_, err := m.bot.EditMessageText(ctx, params)
	if err != nil {
		return wrapTelegramError("edit telegram message", err, m.token)
	}
	return nil
}

func (m *botMessenger) DeleteMessage(ctx context.Context, chatID int64, messageID int) error {
	if m.bot == nil {
		return errors.New("telegram bot is not initialized")
	}
	_, err := m.bot.DeleteMessage(ctx, &bot.DeleteMessageParams{
		ChatID:    chatID,
		MessageID: messageID,
	})
	if err != nil {
		return wrapTelegramError("delete telegram message", err, m.token)
	}
	return nil
}

func (m *botMessenger) SetMyCommands(
	ctx context.Context,
	chatID int64,
	commands []models.BotCommand,
) error {
	if m.bot == nil {
		return errors.New("telegram bot is not initialized")
	}
	if len(commands) == 0 {
		_, err := m.bot.DeleteMyCommands(ctx, &bot.DeleteMyCommandsParams{
			Scope: &models.BotCommandScopeChat{ChatID: chatID},
		})
		if err != nil {
			return wrapTelegramError("delete telegram commands", err, m.token)
		}
		return nil
	}
	_, err := m.bot.SetMyCommands(ctx, &bot.SetMyCommandsParams{
		Commands: commands,
		Scope:    &models.BotCommandScopeChat{ChatID: chatID},
	})
	if err != nil {
		return wrapTelegramError("set telegram commands", err, m.token)
	}
	return nil
}

func (m *botMessenger) AnswerCallbackQuery(
	ctx context.Context,
	callbackID string,
	text string,
	alert bool,
) error {
	if m.bot == nil {
		return errors.New("telegram bot is not initialized")
	}

	_, err := m.bot.AnswerCallbackQuery(ctx, &bot.AnswerCallbackQueryParams{
		CallbackQueryID: callbackID,
		Text:            text,
		ShowAlert:       alert,
	})
	if err != nil {
		return fmt.Errorf("answer telegram callback query: %s", redactToken(err.Error(), m.token))
	}
	return nil
}

// New constructs the SDK bot, registers handlers and installs the middleware chain.
func New(
	token string,
	api handlers.VerificationAPI,
	logger *slog.Logger,
	metric *metrics.Metrics,
	rateLimitPerMinute int,
	supportGroupID int64,
	supportThreadID int64,
	supportFSMTTL time.Duration,
	serversRefreshCooldown time.Duration,
	adminFSMTTL time.Duration,
	applicationFSMTTL time.Duration,
	captchaService *captcha.Service,
) (*Service, error) {
	if logger == nil {
		logger = slog.Default()
	}

	selfBotID := parseBotID(token)
	messenger := &botMessenger{
		token:      token,
		fileClient: &http.Client{Timeout: 60 * time.Second},
	}
	handler := handlers.New(api, messenger, logger, metric)
	handler.ConfigureSupport(supportGroupID, supportThreadID, supportFSMTTL, selfBotID)
	handler.ConfigureServers(serversRefreshCooldown)
	handler.ConfigureAdmin(adminFSMTTL, messenger)
	handler.ConfigureApplications(applicationFSMTTL)
	limiter := NewRateLimiter(rateLimitPerMinute, time.Minute)
	callbackRouter := newCallbackRouter(handler, messenger, metric, logger, captchaService)
	var syncClient chatSyncClient
	if client, ok := api.(chatSyncClient); ok {
		syncClient = client
	}

	defaultHandler := func(ctx context.Context, b *bot.Bot, update *models.Update) {
		if update != nil && update.MyChatMember != nil {
			syncMyChatMember(ctx, syncClient, update.MyChatMember, logger, supportGroupID)
			return
		}
		if update != nil && update.ChatJoinRequest != nil {
			if captchaService != nil {
				if err := captchaService.HandleJoinRequest(ctx, update.ChatJoinRequest); err != nil {
					logger.WarnContext(ctx, "failed to process captcha chat join request",
						"update_id", update.ID,
						"error", err,
					)
				}
			}
			return
		}
		handler.Default(ctx, b, update)
	}

	sdkBot, err := bot.New(
		token,
		bot.WithSkipGetMe(),
		bot.WithDefaultHandler(defaultHandler),
		bot.WithMiddlewares(
			Recovery(logger, metric),
			Logging(logger),
			ChatScopeGuard(logger, supportGroupID, selfBotID),
			UserRateLimit(limiter, logger, metric),
			CommandAccessGuard(api, handler, logger, 30*time.Second),
		),
		bot.WithAllowedUpdates(bot.AllowedUpdates{
			models.AllowedUpdateMessage,
			models.AllowedUpdateCallbackQuery,
			models.AllowedUpdateChatJoinRequest,
			models.AllowedUpdateMyChatMember,
		}),
		bot.WithErrorsHandler(func(err error) {
			if err == nil {
				return
			}
			logger.Error("telegram polling error", "error", redactToken(err.Error(), token))
		}),
	)
	if err != nil {
		return nil, fmt.Errorf("create telegram bot: %s", redactToken(err.Error(), token))
	}
	getMeCtx, cancelGetMe := context.WithTimeout(context.Background(), 10*time.Second)
	me, err := sdkBot.GetMe(getMeCtx)
	cancelGetMe()
	if err != nil {
		return nil, fmt.Errorf("create telegram bot: %s", redactToken(err.Error(), token))
	}
	botUsername := ""
	if me != nil {
		botUsername = strings.TrimPrefix(strings.TrimSpace(me.Username), "@")
	}

	messenger.bot = sdkBot
	if id := sdkBot.ID(); id != 0 {
		handler.ConfigureSupport(supportGroupID, supportThreadID, supportFSMTTL, id)
	}
	if captchaService != nil {
		captchaService.AttachTelegram(
			newCaptchaTelegramAdapter(sdkBot, captchaService.Provider(), token, logger))
	}

	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/start", bot.MatchTypePrefix, handler.Start)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/download", bot.MatchTypePrefix, handler.Download)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/apply", bot.MatchTypePrefix, handler.Apply)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/survey", bot.MatchTypePrefix, handler.Survey)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/servers", bot.MatchTypePrefix, handler.Servers)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/support", bot.MatchTypePrefix, handler.Support)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/profile", bot.MatchTypePrefix, handler.Profile)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/settings", bot.MatchTypePrefix, handler.Settings)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/unlink", bot.MatchTypePrefix, handler.Unlink)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/admin", bot.MatchTypePrefix, handler.Admin)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/user", bot.MatchTypePrefix, handler.User)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/reports", bot.MatchTypePrefix, handler.Reports)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/chat", bot.MatchTypePrefix, handler.Chat)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/maintenance", bot.MatchTypePrefix, handler.Maintenance)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/cancel", bot.MatchTypePrefix, handler.Cancel)
	sdkBot.RegisterHandler(bot.HandlerTypeMessageText, "/help", bot.MatchTypePrefix, handler.Help)
	sdkBot.RegisterHandler(bot.HandlerTypeCallbackQueryData, "", bot.MatchTypePrefix, callbackRouter.Handle)

	return &Service{
		bot:            sdkBot,
		logger:         logger,
		token:          token,
		botUsername:    botUsername,
		supportGroupID: supportGroupID,
		handler:        handler,
	}, nil
}

// BotUsername returns the username fetched from Telegram GetMe at startup.
func (s *Service) BotUsername() string {
	if s == nil {
		return ""
	}
	return s.botUsername
}

func syncRequestFromChatMember(
	update *models.ChatMemberUpdated,
	supportGroupIDs ...int64,
) (botapi.TelegramKnownChatSyncRequest, bool) {
	if update == nil {
		return botapi.TelegramKnownChatSyncRequest{}, false
	}
	switch update.Chat.Type {
	case models.ChatTypeGroup, models.ChatTypeSupergroup, models.ChatTypeChannel:
	default:
		return botapi.TelegramKnownChatSyncRequest{}, false
	}
	status := mapTelegramBotStatus(update.NewChatMember.Type)
	if status == "" {
		return botapi.TelegramKnownChatSyncRequest{}, false
	}
	var username *string
	if cleaned := strings.TrimPrefix(strings.TrimSpace(update.Chat.Username), "@"); cleaned != "" {
		username = &cleaned
	}
	var supportGroupID int64
	if len(supportGroupIDs) > 0 {
		supportGroupID = supportGroupIDs[0]
	}
	return botapi.TelegramKnownChatSyncRequest{
		ChatID:         update.Chat.ID,
		ChatType:       string(update.Chat.Type),
		Title:          strings.TrimSpace(update.Chat.Title),
		Username:       username,
		BotStatus:      status,
		IsSupportGroup: supportGroupID != 0 && update.Chat.ID == supportGroupID,
	}, true
}

func mapTelegramBotStatus(status models.ChatMemberType) string {
	switch status {
	case models.ChatMemberTypeOwner, models.ChatMemberTypeAdministrator:
		return "administrator"
	case models.ChatMemberTypeMember, models.ChatMemberTypeRestricted:
		return "member"
	case models.ChatMemberTypeLeft:
		return "left"
	case models.ChatMemberTypeBanned:
		return "kicked"
	default:
		return ""
	}
}

func syncMyChatMember(
	ctx context.Context,
	client chatSyncClient,
	update *models.ChatMemberUpdated,
	logger *slog.Logger,
	supportGroupIDs ...int64,
) {
	if client == nil || update == nil {
		return
	}
	request, ok := syncRequestFromChatMember(update, supportGroupIDs...)
	if !ok {
		return
	}
	syncCtx, cancel := context.WithTimeout(ctx, 5*time.Second)
	defer cancel()
	if _, err := client.SyncChat(syncCtx, request); err != nil {
		if logger != nil {
			logger.WarnContext(ctx, "failed to sync telegram chat membership",
				"chat_id", request.ChatID,
				"error", err,
			)
		}
	}
}

// Start runs long polling until ctx is canceled.
func (s *Service) Start(ctx context.Context) {
	defer func() {
		if s.handler != nil {
			s.handler.Close()
		}
	}()
	s.bot.Start(ctx)
}

// SetMyCommands registers the visible command menu. /admin is intentionally omitted so the
// admin screen is not advertised to regular players. Failures are logged as warnings because
// a menu problem must not prevent the bot from serving requests.
func (s *Service) SetMyCommands(ctx context.Context) {
	s.applyMyCommands(ctx, false)
}

// RefreshMyCommands updates the visible menu when campaign/survey availability changes.
// Telegram is contacted only when the resulting command set actually changed.
func (s *Service) RefreshMyCommands(ctx context.Context) {
	s.applyMyCommands(ctx, true)
}

func (s *Service) applyMyCommands(ctx context.Context, onlyIfChanged bool) {
	availability := botapi.ApplicationAvailability{}
	if s.handler != nil {
		availability = s.handler.ApplicationAvailability(ctx)
	}
	availabilitySig := fmt.Sprintf(
		"%t|%t|%t",
		availability.HasRecruitment,
		availability.HasSurvey,
		availability.HasAny,
	)
	s.commandsMu.Lock()
	previousAvailabilitySig := s.availabilitySig
	s.availabilitySig = availabilitySig
	s.commandsMu.Unlock()

	if onlyIfChanged {
		if s.handler != nil &&
			previousAvailabilitySig != "" &&
			previousAvailabilitySig != availabilitySig {
			s.handler.RefreshKnownCommandMenus(ctx)
		}
		return
	}

	// The default scope has no user-specific role or permission context. Private chats
	// receive a personal menu through BotCommandScopeChat, so clear the fallback to
	// avoid exposing commands a user cannot execute.
	_, err := s.bot.DeleteMyCommands(ctx, &bot.DeleteMyCommandsParams{
		Scope: &models.BotCommandScopeDefault{},
	})
	if err != nil {
		s.logger.WarnContext(ctx, "failed to clear default telegram commands",
			"error", redactToken(err.Error(), s.token))
	}

	_, err = s.bot.SetMyCommands(ctx, &bot.SetMyCommandsParams{
		Commands: groupBotCommands(),
		Scope:    &models.BotCommandScopeAllGroupChats{},
	})
	if err != nil {
		s.logger.WarnContext(ctx, "failed to register group telegram commands",
			"error", redactToken(err.Error(), s.token))
	}
	if s.handler != nil {
		s.handler.RefreshKnownCommandMenus(ctx)
	}
}

func botCommands(
	supportGroupID int64,
	availabilities ...botapi.ApplicationAvailability,
) []models.BotCommand {
	availability := botapi.ApplicationAvailability{}
	if len(availabilities) > 0 {
		availability = availabilities[0]
	}
	commands := []models.BotCommand{
		{Command: "download", Description: "Скачать клиент"},
	}
	if availability.HasRecruitment {
		commands = append(commands, models.BotCommand{Command: "apply", Description: "Подать заявку на участие"})
	}
	if availability.HasSurvey {
		commands = append(commands, models.BotCommand{Command: "survey", Description: "Пройти опрос"})
	}
	commands = append(commands,
		models.BotCommand{Command: "servers", Description: "Статус серверов"},
		models.BotCommand{Command: "profile", Description: "Профиль игрока"},
		models.BotCommand{Command: "settings", Description: "Настройка уведомлений"},
	)
	if supportGroupID != 0 {
		commands = append(commands, models.BotCommand{Command: "support", Description: "Техподдержка"})
	}
	commands = append(commands,
		models.BotCommand{Command: "unlink", Description: "Отвязать Telegram"},
		models.BotCommand{Command: "help", Description: "Справка по командам"},
	)
	return commands
}

func groupBotCommands() []models.BotCommand {
	return []models.BotCommand{
		{Command: "servers", Description: "Статус серверов"},
	}
}

func parseBotID(token string) int64 {
	prefix, _, found := strings.Cut(strings.TrimSpace(token), ":")
	if !found {
		return 0
	}
	var id int64
	for _, ch := range prefix {
		if ch < '0' || ch > '9' {
			return 0
		}
		id = id*10 + int64(ch-'0')
		if id > 9_000_000_000_000_000_000 {
			return 0
		}
	}
	return id
}

func redactToken(value, token string) string {
	if token == "" {
		return value
	}
	return strings.ReplaceAll(value, token, "[redacted]")
}
