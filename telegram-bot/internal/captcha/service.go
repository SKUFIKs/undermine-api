package captcha

import (
	"context"
	"crypto/rand"
	"encoding/base64"
	"errors"
	"fmt"
	"log/slog"
	"math"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/go-telegram/bot/models"
)

const (
	CallbackPrefix = "cap:"

	challengePrompt = "Для вступления в чат подтвердите, что вы не бот. Что изображено на фото?"
	passedCaption   = "Проверка пройдена. Добро пожаловать в чат!"
	failedCaption   = "Проверка не пройдена. Заявка отклонена — вы можете подать её снова."
	expiredCaption  = "Время проверки истекло. Заявка отклонена — вы можете подать её снова."

	defaultWorkerInterval = 15 * time.Second
	defaultDueBatchSize   = 100
)

// TelegramClient is the Telegram Bot API surface required by the captcha service.
type TelegramClient interface {
	ApproveChatJoinRequest(ctx context.Context, chatID, userID int64) error
	DeclineChatJoinRequest(ctx context.Context, chatID, userID int64) error
	AnswerCallbackQuery(ctx context.Context, callbackID, text string, alert bool) error
	SendPhoto(
		ctx context.Context,
		chatID int64,
		relativePath string,
		caption string,
		keyboard *models.InlineKeyboardMarkup,
	) (int, error)
	EditPhoto(
		ctx context.Context,
		chatID int64,
		messageID int,
		relativePath string,
		caption string,
		keyboard *models.InlineKeyboardMarkup,
	) error
	EditCaption(
		ctx context.Context,
		chatID int64,
		messageID int,
		caption string,
		keyboard *models.InlineKeyboardMarkup,
	) error
	DeleteMessage(ctx context.Context, chatID int64, messageID int) error
}

// ServiceOptions configures protected chats, timing and option generation.
type ServiceOptions struct {
	ProtectedChatIDs []int64
	Timeout          time.Duration
	MaxAttempts      int
	OptionsCount     int
	WorkerInterval   time.Duration
}

// Service handles join requests, captcha callbacks and timeout cleanup.
type Service struct {
	configMu  sync.RWMutex
	enabled   bool
	options   ServiceOptions
	protected map[int64]struct{}
	provider  Provider
	repo      SessionRepository
	logger    *slog.Logger
	now       func() time.Time

	telegramMu sync.RWMutex
	telegram   TelegramClient

	locks [64]sync.Mutex
}

// NewService creates a captcha service. TelegramClient is attached after the SDK bot is built.
func NewService(
	options ServiceOptions,
	provider Provider,
	repo SessionRepository,
	logger *slog.Logger,
) (*Service, error) {
	if provider == nil {
		return nil, errors.New("captcha provider is required")
	}
	if repo == nil {
		return nil, errors.New("captcha session repository is required")
	}
	if logger == nil {
		logger = slog.Default()
	}
	if options.Timeout <= 0 {
		options.Timeout = 180 * time.Second
	}
	if options.MaxAttempts < 1 {
		options.MaxAttempts = 2
	}
	if options.OptionsCount < 2 {
		options.OptionsCount = 6
	}
	if options.WorkerInterval <= 0 {
		options.WorkerInterval = defaultWorkerInterval
	}
	protected := make(map[int64]struct{}, len(options.ProtectedChatIDs))
	for _, chatID := range options.ProtectedChatIDs {
		if chatID != 0 {
			protected[chatID] = struct{}{}
		}
	}
	return &Service{
		enabled:   true,
		options:   options,
		protected: protected,
		provider:  provider,
		repo:      repo,
		logger:    logger,
		now:       time.Now,
	}, nil
}

// AttachTelegram injects the Telegram adapter after the SDK bot has been constructed.
func (s *Service) AttachTelegram(client TelegramClient) {
	if s == nil {
		return
	}
	s.telegramMu.Lock()
	s.telegram = client
	s.telegramMu.Unlock()
}

// Provider returns the challenge provider used by the Telegram media adapter.
func (s *Service) Provider() Provider {
	if s == nil {
		return nil
	}
	return s.provider
}

// Close releases the session repository.
func (s *Service) Close() error {
	if s == nil || s.repo == nil {
		return nil
	}
	return s.repo.Close()
}

func (s *Service) telegramClient() TelegramClient {
	if s == nil {
		return nil
	}
	s.telegramMu.RLock()
	defer s.telegramMu.RUnlock()
	return s.telegram
}

// IsProtectedChat reports whether an incoming join request belongs to a protected chat.
func (s *Service) IsProtectedChat(chatID int64) bool {
	if s == nil {
		return false
	}
	s.configMu.RLock()
	defer s.configMu.RUnlock()
	_, ok := s.protected[chatID]
	return ok
}

// UpdateConfig applies admin-managed settings to a running captcha service. Existing
// sessions keep their expiry and challenge; new join requests use the updated policy.
func (s *Service) UpdateConfig(
	enabled bool,
	protectedChatIDs []int64,
	timeout time.Duration,
	maxAttempts int,
	optionsCount int,
) error {
	if s == nil {
		return errors.New("captcha service is not initialized")
	}
	if timeout <= 0 {
		timeout = 180 * time.Second
	}
	if maxAttempts < 1 {
		maxAttempts = 2
	}
	if optionsCount < 2 {
		optionsCount = 6
	}

	if setter, ok := s.provider.(interface{ SetOptionsCount(int) error }); ok {
		if err := setter.SetOptionsCount(optionsCount); err != nil {
			return err
		}
	}

	protected := make(map[int64]struct{}, len(protectedChatIDs))
	normalizedIDs := make([]int64, 0, len(protectedChatIDs))
	for _, chatID := range protectedChatIDs {
		if chatID == 0 {
			continue
		}
		if _, exists := protected[chatID]; exists {
			continue
		}
		protected[chatID] = struct{}{}
		normalizedIDs = append(normalizedIDs, chatID)
	}

	s.configMu.Lock()
	s.enabled = enabled
	s.protected = protected
	s.options.ProtectedChatIDs = normalizedIDs
	s.options.Timeout = timeout
	s.options.MaxAttempts = maxAttempts
	s.options.OptionsCount = optionsCount
	s.configMu.Unlock()
	return nil
}

func (s *Service) currentOptions() ServiceOptions {
	s.configMu.RLock()
	defer s.configMu.RUnlock()
	return s.options
}

// HandleJoinRequest processes one chat_join_request update.
func (s *Service) HandleJoinRequest(
	ctx context.Context,
	request *models.ChatJoinRequest,
) error {
	if s == nil || request == nil {
		return nil
	}
	s.configMu.RLock()
	enabled := s.enabled
	_, protected := s.protected[request.Chat.ID]
	timeout := s.options.Timeout
	s.configMu.RUnlock()
	if !enabled || !protected {
		return nil
	}
	tg := s.telegramClient()
	if tg == nil {
		return errors.New("captcha telegram client is not attached")
	}

	userChatID := request.UserChatID
	if userChatID <= 0 {
		userChatID = request.From.ID
	}

	challenge, err := s.provider.NewChallenge("")
	if err != nil {
		s.logger.ErrorContext(ctx, "failed to generate captcha challenge",
			"chat_id", request.Chat.ID,
			"user_id", request.From.ID,
			"error", err,
		)
		s.declineJoinRequest(ctx, request.Chat.ID, request.From.ID)
		return err
	}

	sessionID, err := newSessionID()
	if err != nil {
		s.declineJoinRequest(ctx, request.Chat.ID, request.From.ID)
		return fmt.Errorf("generate captcha session id: %w", err)
	}

	now := s.now()
	pending := Session{
		ID:         sessionID,
		ChatID:     request.Chat.ID,
		UserID:     request.From.ID,
		UserChatID: userChatID,
		CorrectIdx: challenge.CorrectIndex,
		Attempts:   0,
		Status:     SessionStatusPending,
		ExpiresAt:  now.Add(timeout),
		CreatedAt:  now,
		ClassID:    challenge.ClassID,
	}

	stored, reused, err := s.repo.CreatePending(ctx, pending, now)
	if err != nil {
		s.logger.ErrorContext(ctx, "failed to store captcha session",
			"chat_id", request.Chat.ID,
			"user_id", request.From.ID,
			"error", err,
		)
		s.declineJoinRequest(ctx, request.Chat.ID, request.From.ID)
		return err
	}
	if reused {
		s.logger.DebugContext(ctx, "captcha session already pending",
			"chat_id", request.Chat.ID,
			"user_id", request.From.ID,
			"session_id", stored.ID,
		)
		return nil
	}

	keyboard := buildKeyboard(stored.ID, challenge)
	caption := s.initialCaption()
	messageID, err := tg.SendPhoto(
		ctx, stored.UserChatID, challenge.ImagePath, caption, keyboard)
	if err != nil {
		s.logger.WarnContext(ctx, "failed to send captcha photo in private chat",
			"chat_id", stored.ChatID,
			"user_id", stored.UserID,
			"user_chat_id", stored.UserChatID,
			"session_id", stored.ID,
			"error", err,
		)
		if _, markErr := s.repo.MarkStatus(ctx, stored.ID, SessionStatusFailed); markErr != nil {
			s.logger.WarnContext(ctx, "failed to mark unsent captcha session failed",
				"session_id", stored.ID, "error", markErr)
		}
		s.declineJoinRequest(ctx, stored.ChatID, stored.UserID)
		return nil
	}

	if err := s.repo.UpdateMessageID(ctx, stored.ID, messageID); err != nil {
		s.logger.WarnContext(ctx, "failed to store captcha message id",
			"session_id", stored.ID, "message_id", messageID, "error", err)
	}
	s.logger.InfoContext(ctx, "captcha sent for chat join request",
		"chat_id", stored.ChatID,
		"user_id", stored.UserID,
		"session_id", stored.ID,
		"class_id", stored.ClassID,
	)
	return nil
}

// HandleCallback processes cap:<session_id>:<option_idx> callback queries.
func (s *Service) HandleCallback(ctx context.Context, callback *models.CallbackQuery) error {
	if s == nil || callback == nil {
		return nil
	}
	tg := s.telegramClient()
	answered := false
	answer := func(text string, alert bool) {
		if answered {
			return
		}
		answered = true
		if tg == nil {
			return
		}
		if err := tg.AnswerCallbackQuery(ctx, callback.ID, text, alert); err != nil {
			s.logger.WarnContext(ctx, "failed to answer captcha callback query",
				"telegram_id", callback.From.ID,
				"error", err,
			)
		}
	}
	defer answer("", false)

	sessionID, optionIdx, ok := ParseCallbackData(callback.Data)
	if !ok {
		answer("Кнопка устарела.", false)
		return nil
	}

	unlock := s.lockSession(sessionID)
	defer unlock()

	if tg == nil {
		return errors.New("captcha telegram client is not attached")
	}

	session, err := s.repo.Get(ctx, sessionID)
	if err != nil {
		if !errors.Is(err, ErrSessionNotFound) {
			s.logger.WarnContext(ctx, "failed to load captcha session",
				"session_id", sessionID, "error", err)
			answer("Не удалось проверить задание. Попробуйте позже.", true)
			return err
		}
		answer("Кнопка устарела.", false)
		return nil
	}

	if callback.From.ID != session.UserID {
		answer("Это задание предназначено другому пользователю.", true)
		return nil
	}
	if session.Status != SessionStatusPending {
		answer("Задание уже завершено.", false)
		return nil
	}
	serviceOptions := s.currentOptions()
	if optionIdx < 0 || optionIdx >= serviceOptions.OptionsCount {
		answer("Кнопка устарела.", false)
		return nil
	}

	now := s.now()
	if !now.Before(session.ExpiresAt) {
		s.expireSessionLocked(ctx, session)
		answer("Время проверки истекло.", false)
		return nil
	}

	if optionIdx == session.CorrectIdx {
		return s.handleCorrectAnswer(ctx, session, answer)
	}
	return s.handleWrongAnswer(ctx, session, answer)
}

func (s *Service) handleCorrectAnswer(
	ctx context.Context,
	session *Session,
	answer func(text string, alert bool),
) error {
	tg := s.telegramClient()
	if err := tg.ApproveChatJoinRequest(ctx, session.ChatID, session.UserID); err != nil {
		if !isBenignJoinRequestError(err) {
			s.logger.WarnContext(ctx, "failed to approve chat join request",
				"chat_id", session.ChatID,
				"user_id", session.UserID,
				"session_id", session.ID,
				"error", err,
			)
			answer("Не удалось подтвердить заявку. Попробуйте позже.", true)
			return err
		}
		s.logger.InfoContext(ctx, "chat join request already settled while approving",
			"chat_id", session.ChatID,
			"user_id", session.UserID,
			"session_id", session.ID,
			"error", err,
		)
	}

	marked, err := s.repo.MarkStatus(ctx, session.ID, SessionStatusPassed)
	if err != nil {
		s.logger.WarnContext(ctx, "failed to mark captcha session passed",
			"session_id", session.ID, "error", err)
		answer("Не удалось завершить проверку. Попробуйте позже.", true)
		return err
	}
	if !marked {
		answer("Задание уже завершено.", false)
		return nil
	}

	session.Status = SessionStatusPassed
	if err := tg.EditCaption(
		ctx, session.UserChatID, session.MessageID, passedCaption, emptyKeyboard()); err != nil {
		s.logger.DebugContext(ctx, "failed to update passed captcha message",
			"session_id", session.ID, "error", err)
	}
	answer("Проверка пройдена.", false)
	return nil
}

func (s *Service) handleWrongAnswer(
	ctx context.Context,
	session *Session,
	answer func(text string, alert bool),
) error {
	tg := s.telegramClient()
	nextAttempts := session.Attempts + 1
	maxAttempts := s.currentOptions().MaxAttempts

	if nextAttempts >= maxAttempts {
		s.logger.InfoContext(ctx, "captcha attempts exhausted",
			"chat_id", session.ChatID,
			"user_id", session.UserID,
			"session_id", session.ID,
		)
		s.persistAttemptsLocked(ctx, session, nextAttempts)
		s.declineJoinRequest(ctx, session.ChatID, session.UserID)
		marked, err := s.repo.MarkStatus(ctx, session.ID, SessionStatusFailed)
		if err != nil {
			s.logger.WarnContext(ctx, "failed to mark captcha session failed",
				"session_id", session.ID, "error", err)
		} else if marked {
			session.Status = SessionStatusFailed
			if err := tg.EditCaption(
				ctx, session.UserChatID, session.MessageID, failedCaption, emptyKeyboard()); err != nil {
				s.logger.DebugContext(ctx, "failed to update failed captcha message",
					"session_id", session.ID, "error", err)
			}
		}
		answer("Неверно. Попытки закончились, заявка отклонена.", false)
		return nil
	}

	challenge, err := s.provider.NewChallenge(session.ClassID)
	if err != nil {
		s.logger.ErrorContext(ctx, "failed to generate replacement captcha challenge",
			"session_id", session.ID, "error", err)
		s.persistAttemptsLocked(ctx, session, nextAttempts)
		s.abortSessionLocked(ctx, session, failedCaption)
		answer("Не удалось подготовить новое задание. Заявка отклонена.", true)
		return err
	}

	if err := s.repo.UpdateChallenge(
		ctx, session.ID, challenge.ClassID, challenge.CorrectIndex, nextAttempts); err != nil {
		if !errors.Is(err, ErrSessionNotFound) {
			s.logger.WarnContext(ctx, "failed to update captcha challenge in repository",
				"session_id", session.ID, "error", err)
		}
		answer("Задание уже завершено.", false)
		return nil
	}

	session.ClassID = challenge.ClassID
	session.CorrectIdx = challenge.CorrectIndex
	session.Attempts = nextAttempts

	remaining := maxAttempts - nextAttempts
	caption := fmt.Sprintf("Неверно. Что изображено на фото? Осталось попыток: %d.", remaining)
	keyboard := buildKeyboard(session.ID, challenge)
	if err := tg.EditPhoto(
		ctx, session.UserChatID, session.MessageID,
		challenge.ImagePath, caption, keyboard); err != nil {
		s.logger.WarnContext(ctx, "failed to edit captcha photo; sending a new message",
			"session_id", session.ID, "error", err)
		oldMessageID := session.MessageID
		newMessageID, sendErr := tg.SendPhoto(
			ctx, session.UserChatID, challenge.ImagePath, caption, keyboard)
		if sendErr != nil {
			s.logger.ErrorContext(ctx, "failed to send replacement captcha photo",
				"session_id", session.ID, "error", sendErr)
			s.abortSessionLocked(ctx, session, failedCaption)
			answer("Не удалось отправить новое задание. Заявка отклонена.", true)
			return sendErr
		}
		if err := s.repo.UpdateMessageID(ctx, session.ID, newMessageID); err != nil {
			s.logger.WarnContext(ctx, "failed to store replacement captcha message id",
				"session_id", session.ID, "message_id", newMessageID, "error", err)
		}
		session.MessageID = newMessageID
		if oldMessageID != 0 && oldMessageID != newMessageID {
			if err := tg.DeleteMessage(ctx, session.UserChatID, oldMessageID); err != nil {
				s.logger.DebugContext(ctx, "failed to delete old captcha message",
					"session_id", session.ID, "message_id", oldMessageID, "error", err)
			}
		}
	}

	answer(fmt.Sprintf("Неверно. Осталось попыток: %d.", remaining), false)
	return nil
}

func (s *Service) persistAttemptsLocked(ctx context.Context, session *Session, attempts int) {
	if err := s.repo.UpdateChallenge(
		ctx, session.ID, session.ClassID, session.CorrectIdx, attempts); err != nil &&
		!errors.Is(err, ErrSessionNotFound) {
		s.logger.WarnContext(ctx, "failed to persist captcha attempts",
			"session_id", session.ID, "attempts", attempts, "error", err)
	}
	session.Attempts = attempts
}

func (s *Service) abortSessionLocked(ctx context.Context, session *Session, caption string) {
	tg := s.telegramClient()
	s.declineJoinRequest(ctx, session.ChatID, session.UserID)
	marked, err := s.repo.MarkStatus(ctx, session.ID, SessionStatusFailed)
	if err != nil {
		s.logger.WarnContext(ctx, "failed to mark captcha session failed",
			"session_id", session.ID, "error", err)
		return
	}
	if !marked || tg == nil {
		return
	}
	session.Status = SessionStatusFailed
	if err := tg.EditCaption(
		ctx, session.UserChatID, session.MessageID, caption, emptyKeyboard()); err != nil {
		s.logger.DebugContext(ctx, "failed to update aborted captcha message",
			"session_id", session.ID, "error", err)
	}
}

// Run processes expired sessions immediately and then every WorkerInterval.
func (s *Service) Run(ctx context.Context) {
	if s == nil {
		return
	}
	s.ProcessExpired(ctx)
	ticker := time.NewTicker(s.currentOptions().WorkerInterval)
	defer ticker.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
			s.ProcessExpired(ctx)
		}
	}
}

// ProcessExpired declines pending join requests whose captcha timed out and closes them.
func (s *Service) ProcessExpired(ctx context.Context) {
	if s == nil {
		return
	}
	for {
		if err := ctx.Err(); err != nil {
			return
		}
		due, err := s.repo.DuePending(ctx, s.now(), defaultDueBatchSize)
		if err != nil {
			s.logger.WarnContext(ctx, "failed to query expired captcha sessions", "error", err)
			return
		}
		if len(due) == 0 {
			return
		}

		progressed := 0
		for i := range due {
			if err := ctx.Err(); err != nil {
				return
			}
			unlock := s.lockSession(due[i].ID)
			err := s.expireExpiredSession(ctx, due[i].ID)
			unlock()
			if err != nil {
				s.logger.WarnContext(ctx, "failed to expire captcha session",
					"session_id", due[i].ID, "error", err)
				continue
			}
			progressed++
		}
		if len(due) < defaultDueBatchSize || progressed == 0 {
			return
		}
	}
}

func (s *Service) expireExpiredSession(ctx context.Context, sessionID string) error {
	session, err := s.repo.Get(ctx, sessionID)
	if err != nil {
		if errors.Is(err, ErrSessionNotFound) {
			return nil
		}
		return err
	}
	if session.Status != SessionStatusPending || s.now().Before(session.ExpiresAt) {
		return nil
	}
	return s.expireSessionLocked(ctx, session)
}

func (s *Service) expireSessionLocked(ctx context.Context, session *Session) error {
	if session == nil || session.Status != SessionStatusPending {
		return nil
	}
	s.declineJoinRequest(ctx, session.ChatID, session.UserID)
	marked, err := s.repo.MarkStatus(ctx, session.ID, SessionStatusExpired)
	if err != nil {
		return err
	}
	if !marked {
		return nil
	}
	session.Status = SessionStatusExpired
	if tg := s.telegramClient(); tg != nil {
		if err := tg.EditCaption(
			ctx, session.UserChatID, session.MessageID, expiredCaption, emptyKeyboard()); err != nil {
			s.logger.DebugContext(ctx, "failed to update expired captcha message",
				"session_id", session.ID, "error", err)
		}
	}
	s.logger.InfoContext(ctx, "captcha session expired and join request declined",
		"chat_id", session.ChatID,
		"user_id", session.UserID,
		"session_id", session.ID,
	)
	return nil
}

func (s *Service) declineJoinRequest(ctx context.Context, chatID, userID int64) {
	tg := s.telegramClient()
	if tg == nil {
		return
	}
	if err := tg.DeclineChatJoinRequest(ctx, chatID, userID); err != nil {
		if isBenignJoinRequestError(err) {
			s.logger.InfoContext(ctx, "chat join request already settled while declining",
				"chat_id", chatID,
				"user_id", userID,
				"error", err,
			)
			return
		}
		s.logger.WarnContext(ctx, "failed to decline chat join request",
			"chat_id", chatID,
			"user_id", userID,
			"error", err,
		)
	}
}

func (s *Service) initialCaption() string {
	options := s.currentOptions()
	if options.MaxAttempts == 2 && options.Timeout == 3*time.Minute {
		return challengePrompt + " У вас есть 2 попытки и 3 минуты."
	}
	minutes := int(math.Ceil(options.Timeout.Minutes()))
	if minutes < 1 {
		minutes = 1
	}
	attemptWord := pluralRu(options.MaxAttempts, "попытка", "попытки", "попыток")
	minuteWord := pluralRu(minutes, "минута", "минуты", "минут")
	return fmt.Sprintf("%s У вас есть %d %s и %d %s.",
		challengePrompt, options.MaxAttempts, attemptWord, minutes, minuteWord)
}

func pluralRu(value int, one, few, many string) string {
	mod10 := value % 10
	mod100 := value % 100
	if mod10 == 1 && mod100 != 11 {
		return one
	}
	if mod10 >= 2 && mod10 <= 4 && (mod100 < 12 || mod100 > 14) {
		return few
	}
	return many
}

// ParseCallbackData parses cap:<session_id>:<option_idx> without trusting button input.
func ParseCallbackData(data string) (string, int, bool) {
	if len(data) == 0 || len(data) > 64 || !strings.HasPrefix(data, CallbackPrefix) {
		return "", 0, false
	}
	parts := strings.Split(data, ":")
	if len(parts) != 3 || parts[0] != "cap" || !isValidSessionID(parts[1]) {
		return "", 0, false
	}
	if len(parts[2]) == 0 || len(parts[2]) > 2 {
		return "", 0, false
	}
	for i := 0; i < len(parts[2]); i++ {
		if parts[2][i] < '0' || parts[2][i] > '9' {
			return "", 0, false
		}
	}
	index, err := strconv.Atoi(parts[2])
	if err != nil || index < 0 || index > 99 {
		return "", 0, false
	}
	return parts[1], index, true
}

func isValidSessionID(value string) bool {
	if len(value) < 8 || len(value) > 32 {
		return false
	}
	for i := 0; i < len(value); i++ {
		ch := value[i]
		if (ch < 'a' || ch > 'z') &&
			(ch < 'A' || ch > 'Z') &&
			(ch < '0' || ch > '9') &&
			ch != '-' && ch != '_' {
			return false
		}
	}
	return true
}

func newSessionID() (string, error) {
	raw := make([]byte, 12)
	if _, err := rand.Read(raw); err != nil {
		return "", err
	}
	return base64.RawURLEncoding.EncodeToString(raw), nil
}

func buildKeyboard(sessionID string, challenge Challenge) *models.InlineKeyboardMarkup {
	rows := make([][]models.InlineKeyboardButton, 0, (len(challenge.Options)+1)/2)
	for i, option := range challenge.Options {
		button := models.InlineKeyboardButton{
			Text:         option.Label,
			CallbackData: fmt.Sprintf("%s%s:%d", CallbackPrefix, sessionID, i),
		}
		if i%2 == 0 {
			rows = append(rows, []models.InlineKeyboardButton{button})
		} else {
			rows[len(rows)-1] = append(rows[len(rows)-1], button)
		}
	}
	return &models.InlineKeyboardMarkup{InlineKeyboard: rows}
}

func emptyKeyboard() *models.InlineKeyboardMarkup {
	return &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{}}
}

func isBenignJoinRequestError(err error) bool {
	if err == nil {
		return false
	}
	text := strings.ToUpper(err.Error())
	return strings.Contains(text, "HIDE_REQUESTER_MISSING") ||
		strings.Contains(text, "USER_ALREADY_PARTICIPANT")
}

func (s *Service) lockSession(id string) func() {
	var hash uint32 = 2166136261
	for i := 0; i < len(id); i++ {
		hash ^= uint32(id[i])
		hash *= 16777619
	}
	lock := &s.locks[int(hash)%len(s.locks)]
	lock.Lock()
	return lock.Unlock
}
