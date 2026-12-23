package captcha

import (
	"context"
	"errors"
	"fmt"
	"io"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/go-telegram/bot/models"
)

const testProtectedChatID int64 = -1001234567890

type testChallengeProvider struct {
	mu           sync.Mutex
	optionsCount int
	ordinal      int
	calls        int
	failAtCall   int
	last         Challenge
}

func (p *testChallengeProvider) NewChallenge(excludeClassID string) (Challenge, error) {
	p.mu.Lock()
	defer p.mu.Unlock()

	p.calls++
	if p.failAtCall > 0 && p.calls == p.failAtCall {
		return Challenge{}, errors.New("test provider failure")
	}

	classIndex := p.ordinal % len(KnownClasses)
	p.ordinal++
	if KnownClasses[classIndex].ID == excludeClassID {
		classIndex = (classIndex + 1) % len(KnownClasses)
	}
	class := KnownClasses[classIndex]
	options := make([]Option, p.optionsCount)
	correctIndex := classIndex % p.optionsCount
	nextDistractor := (classIndex + 1) % len(KnownClasses)
	for optionIndex := 0; optionIndex < p.optionsCount; optionIndex++ {
		if optionIndex == correctIndex {
			options[optionIndex] = Option{Label: class.Label}
			continue
		}
		for KnownClasses[nextDistractor].ID == class.ID {
			nextDistractor = (nextDistractor + 1) % len(KnownClasses)
		}
		options[optionIndex] = Option{Label: KnownClasses[nextDistractor].Label}
		nextDistractor = (nextDistractor + 1) % len(KnownClasses)
	}

	challenge := Challenge{
		ClassID:      class.ID,
		Label:        class.Label,
		ImagePath:    class.ID + "/photo.JPEG",
		Options:      options,
		CorrectIndex: correctIndex,
	}
	p.last = challenge
	return challenge, nil
}

func (p *testChallengeProvider) OpenPhoto(string) (io.ReadCloser, error) {
	return io.NopCloser(strings.NewReader("jpeg")), nil
}

func (p *testChallengeProvider) GetFileID(string) (string, bool) { return "", false }
func (p *testChallengeProvider) SetFileID(string, string)        {}
func (p *testChallengeProvider) DeleteFileID(string)             {}

func (p *testChallengeProvider) LastChallenge() Challenge {
	p.mu.Lock()
	defer p.mu.Unlock()
	return p.last
}

type joinRequestCall struct {
	ChatID int64
	UserID int64
}

type sentPhotoCall struct {
	ChatID       int64
	RelativePath string
	Caption      string
	Keyboard     *models.InlineKeyboardMarkup
	MessageID    int
}

type editPhotoCall struct {
	ChatID       int64
	MessageID    int
	RelativePath string
	Caption      string
	Keyboard     *models.InlineKeyboardMarkup
}

type editCaptionCall struct {
	ChatID    int64
	MessageID int
	Caption   string
	Keyboard  *models.InlineKeyboardMarkup
}

type answerCallbackCall struct {
	CallbackID string
	Text       string
	Alert      bool
}

type deleteMessageCall struct {
	ChatID    int64
	MessageID int
}

type fakeTelegramClient struct {
	mu sync.Mutex

	approvals []joinRequestCall
	declines  []joinRequestCall
	answers   []answerCallbackCall
	sent      []sentPhotoCall
	edits     []editPhotoCall
	captions  []editCaptionCall
	deletes   []deleteMessageCall

	nextMessageID int

	approveErr     error
	declineErr     error
	sendPhotoErr   error
	editPhotoErr   error
	editCaptionErr error
}

type fakeTelegramSnapshot struct {
	approvals []joinRequestCall
	declines  []joinRequestCall
	answers   []answerCallbackCall
	sent      []sentPhotoCall
	edits     []editPhotoCall
	captions  []editCaptionCall
	deletes   []deleteMessageCall
}

func (f *fakeTelegramClient) ApproveChatJoinRequest(
	_ context.Context,
	chatID, userID int64,
) error {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.approvals = append(f.approvals, joinRequestCall{ChatID: chatID, UserID: userID})
	return f.approveErr
}

func (f *fakeTelegramClient) DeclineChatJoinRequest(
	_ context.Context,
	chatID, userID int64,
) error {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.declines = append(f.declines, joinRequestCall{ChatID: chatID, UserID: userID})
	return f.declineErr
}

func (f *fakeTelegramClient) AnswerCallbackQuery(
	_ context.Context,
	callbackID, text string,
	alert bool,
) error {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.answers = append(f.answers, answerCallbackCall{
		CallbackID: callbackID,
		Text:       text,
		Alert:      alert,
	})
	return nil
}

func (f *fakeTelegramClient) SendPhoto(
	_ context.Context,
	chatID int64,
	relativePath, caption string,
	keyboard *models.InlineKeyboardMarkup,
) (int, error) {
	f.mu.Lock()
	defer f.mu.Unlock()

	call := sentPhotoCall{
		ChatID:       chatID,
		RelativePath: relativePath,
		Caption:      caption,
		Keyboard:     keyboard,
	}
	if f.sendPhotoErr != nil {
		f.sent = append(f.sent, call)
		return 0, f.sendPhotoErr
	}
	if f.nextMessageID == 0 {
		f.nextMessageID = 100
	} else {
		f.nextMessageID++
	}
	call.MessageID = f.nextMessageID
	f.sent = append(f.sent, call)
	return f.nextMessageID, nil
}

func (f *fakeTelegramClient) EditPhoto(
	_ context.Context,
	chatID int64,
	messageID int,
	relativePath, caption string,
	keyboard *models.InlineKeyboardMarkup,
) error {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.edits = append(f.edits, editPhotoCall{
		ChatID:       chatID,
		MessageID:    messageID,
		RelativePath: relativePath,
		Caption:      caption,
		Keyboard:     keyboard,
	})
	return f.editPhotoErr
}

func (f *fakeTelegramClient) EditCaption(
	_ context.Context,
	chatID int64,
	messageID int,
	caption string,
	keyboard *models.InlineKeyboardMarkup,
) error {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.captions = append(f.captions, editCaptionCall{
		ChatID:    chatID,
		MessageID: messageID,
		Caption:   caption,
		Keyboard:  keyboard,
	})
	return f.editCaptionErr
}

func (f *fakeTelegramClient) DeleteMessage(
	_ context.Context,
	chatID int64,
	messageID int,
) error {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.deletes = append(f.deletes, deleteMessageCall{ChatID: chatID, MessageID: messageID})
	return nil
}

func (f *fakeTelegramClient) snapshot() fakeTelegramSnapshot {
	f.mu.Lock()
	defer f.mu.Unlock()
	return fakeTelegramSnapshot{
		approvals: append([]joinRequestCall(nil), f.approvals...),
		declines:  append([]joinRequestCall(nil), f.declines...),
		answers:   append([]answerCallbackCall(nil), f.answers...),
		sent:      append([]sentPhotoCall(nil), f.sent...),
		edits:     append([]editPhotoCall(nil), f.edits...),
		captions:  append([]editCaptionCall(nil), f.captions...),
		deletes:   append([]deleteMessageCall(nil), f.deletes...),
	}
}

func newCaptchaTestService(
	t *testing.T,
	maxAttempts int,
	timeout time.Duration,
) (*Service, *SQLiteSessionRepository, *testChallengeProvider, *fakeTelegramClient, *testClock) {
	t.Helper()

	repository := newTestRepository(t)
	provider := &testChallengeProvider{optionsCount: 4}
	service, err := NewService(ServiceOptions{
		ProtectedChatIDs: []int64{testProtectedChatID},
		Timeout:          timeout,
		MaxAttempts:      maxAttempts,
		OptionsCount:     4,
		WorkerInterval:   15 * time.Millisecond,
	}, provider, repository, discardTestLogger())
	if err != nil {
		t.Fatalf("NewService: %v", err)
	}
	clock := &testClock{now: time.Date(2026, 12, 17, 10, 0, 0, 0, time.UTC)}
	service.now = clock.Now
	telegram := &fakeTelegramClient{}
	service.AttachTelegram(telegram)
	return service, repository, provider, telegram, clock
}

func testJoinRequest(chatID, userID, userChatID int64) *models.ChatJoinRequest {
	return &models.ChatJoinRequest{
		Chat: models.Chat{
			ID:    chatID,
			Type:  models.ChatTypeSupergroup,
			Title: "Discussion",
		},
		From:       models.User{ID: userID, Username: "player"},
		UserChatID: userChatID,
	}
}

func testCallback(userID int64, data string) *models.CallbackQuery {
	return &models.CallbackQuery{
		ID:   "callback-id",
		From: models.User{ID: userID, Username: "player"},
		Data: data,
	}
}

func keyboardSessionAndData(
	t *testing.T,
	keyboard *models.InlineKeyboardMarkup,
	wantOptions int,
) (string, []string) {
	t.Helper()

	if keyboard == nil {
		t.Fatal("keyboard is nil")
	}
	var sessionID string
	datas := make([]string, 0, wantOptions)
	optionIndex := 0
	for rowIndex, row := range keyboard.InlineKeyboard {
		if len(row) == 0 || len(row) > 2 {
			t.Fatalf("keyboard row %d has %d buttons", rowIndex, len(row))
		}
		for _, button := range row {
			id, index, ok := ParseCallbackData(button.CallbackData)
			if !ok {
				t.Fatalf("invalid callback data %q", button.CallbackData)
			}
			if sessionID == "" {
				sessionID = id
			} else if id != sessionID {
				t.Fatalf("callback session id %q != %q", id, sessionID)
			}
			if index != optionIndex {
				t.Fatalf("callback option index %d, want %d", index, optionIndex)
			}
			if button.Text == "" {
				t.Fatalf("button %d has empty label", optionIndex)
			}
			datas = append(datas, button.CallbackData)
			optionIndex++
		}
	}
	if optionIndex != wantOptions {
		t.Fatalf("keyboard options = %d, want %d", optionIndex, wantOptions)
	}
	return sessionID, datas
}

func assertEmptyKeyboard(t *testing.T, keyboard *models.InlineKeyboardMarkup) {
	t.Helper()
	if keyboard == nil || len(keyboard.InlineKeyboard) != 0 {
		t.Fatalf("keyboard = %+v, want empty inline keyboard", keyboard)
	}
}

func TestServiceHandleJoinRequestProtectedChatCaptchaAndDuplicate(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	service, repository, provider, telegram, clock := newCaptchaTestService(t, 2, 3*time.Minute)

	if err := service.HandleJoinRequest(
		ctx,
		testJoinRequest(-1009999999999, 123, 555),
	); err != nil {
		t.Fatalf("unprotected HandleJoinRequest: %v", err)
	}
	if snapshot := telegram.snapshot(); len(snapshot.sent) != 0 {
		t.Fatalf("unprotected chat received %d captcha messages", len(snapshot.sent))
	}

	request := testJoinRequest(testProtectedChatID, 123, 555)
	if err := service.HandleJoinRequest(ctx, request); err != nil {
		t.Fatalf("HandleJoinRequest: %v", err)
	}

	snapshot := telegram.snapshot()
	if len(snapshot.sent) != 1 {
		t.Fatalf("sent photos = %d, want 1", len(snapshot.sent))
	}
	sent := snapshot.sent[0]
	if sent.ChatID != 555 {
		t.Fatalf("captcha chat id = %d, want user_chat_id 555", sent.ChatID)
	}
	if sent.Caption != challengePrompt+" У вас есть 2 попытки и 3 минуты." {
		t.Fatalf("captcha caption = %q", sent.Caption)
	}
	if sent.RelativePath != provider.LastChallenge().ImagePath {
		t.Fatalf("captcha image = %q, want %q", sent.RelativePath, provider.LastChallenge().ImagePath)
	}
	if len(sent.Keyboard.InlineKeyboard) != 2 {
		t.Fatalf("keyboard rows = %d, want 2 rows of 2 buttons", len(sent.Keyboard.InlineKeyboard))
	}

	sessionID, _ := keyboardSessionAndData(t, sent.Keyboard, 4)
	stored, err := repository.Get(ctx, sessionID)
	if err != nil {
		t.Fatalf("Get created session: %v", err)
	}
	if stored.ChatID != testProtectedChatID || stored.UserID != 123 ||
		stored.UserChatID != 555 || stored.MessageID != sent.MessageID ||
		stored.Status != SessionStatusPending || stored.Attempts != 0 ||
		stored.ClassID != provider.LastChallenge().ClassID ||
		stored.CorrectIdx != provider.LastChallenge().CorrectIndex ||
		!stored.ExpiresAt.Equal(clock.Now().Add(3*time.Minute)) {
		t.Fatalf("stored session = %+v", stored)
	}

	if err := service.HandleJoinRequest(ctx, request); err != nil {
		t.Fatalf("duplicate HandleJoinRequest: %v", err)
	}
	if snapshot := telegram.snapshot(); len(snapshot.sent) != 1 {
		t.Fatalf("duplicate join request sent %d photos, want 1 total", len(snapshot.sent))
	}
}

func TestServiceUpdateConfig_ControlsEnabledChatsAndLimits(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	service, _, _, telegram, _ := newCaptchaTestService(t, 2, 3*time.Minute)

	if err := service.UpdateConfig(
		false,
		[]int64{testProtectedChatID},
		2*time.Minute,
		3,
		4,
	); err != nil {
		t.Fatalf("UpdateConfig(disabled): %v", err)
	}
	if err := service.HandleJoinRequest(ctx, testJoinRequest(testProtectedChatID, 1, 101)); err != nil {
		t.Fatalf("disabled HandleJoinRequest: %v", err)
	}
	if sent := telegram.snapshot().sent; len(sent) != 0 {
		t.Fatalf("disabled captcha sent %d messages", len(sent))
	}

	const newProtectedChatID int64 = -1009999999999
	if err := service.UpdateConfig(
		true,
		[]int64{newProtectedChatID, newProtectedChatID},
		2*time.Minute,
		3,
		4,
	); err != nil {
		t.Fatalf("UpdateConfig(enabled): %v", err)
	}
	if err := service.HandleJoinRequest(ctx, testJoinRequest(testProtectedChatID, 2, 102)); err != nil {
		t.Fatalf("old protected chat HandleJoinRequest: %v", err)
	}
	if sent := telegram.snapshot().sent; len(sent) != 0 {
		t.Fatalf("removed chat sent %d messages", len(sent))
	}
	if service.IsProtectedChat(testProtectedChatID) {
		t.Fatal("old protected chat is still marked protected")
	}
	if !service.IsProtectedChat(newProtectedChatID) {
		t.Fatal("new protected chat is not marked protected")
	}

	if err := service.HandleJoinRequest(ctx, testJoinRequest(newProtectedChatID, 3, 103)); err != nil {
		t.Fatalf("new protected chat HandleJoinRequest: %v", err)
	}
	sent := telegram.snapshot().sent
	if len(sent) != 1 {
		t.Fatalf("captcha sent %d messages, want 1", len(sent))
	}
	if sent[0].ChatID != 103 {
		t.Fatalf("captcha chat id = %d, want user chat 103", sent[0].ChatID)
	}
	if !strings.Contains(sent[0].Caption, "3 попытки") ||
		!strings.Contains(sent[0].Caption, "2 минуты") {
		t.Fatalf("updated caption = %q, want attempts and timeout from UpdateConfig", sent[0].Caption)
	}
}

func TestServiceHandleJoinRequestDeclinesWhenPrivateMessageFails(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	service, repository, _, telegram, _ := newCaptchaTestService(t, 2, 3*time.Minute)
	telegram.sendPhotoErr = errors.New("Forbidden: bot was blocked by the user")

	if err := service.HandleJoinRequest(
		ctx,
		testJoinRequest(testProtectedChatID, 124, 556),
	); err != nil {
		t.Fatalf("HandleJoinRequest: %v", err)
	}
	snapshot := telegram.snapshot()
	if len(snapshot.sent) != 1 || len(snapshot.declines) != 1 {
		t.Fatalf("sent=%d declines=%d, want 1 and 1", len(snapshot.sent), len(snapshot.declines))
	}
	if snapshot.declines[0] != (joinRequestCall{ChatID: testProtectedChatID, UserID: 124}) {
		t.Fatalf("decline call = %+v", snapshot.declines[0])
	}
	sessionID, _ := keyboardSessionAndData(t, snapshot.sent[0].Keyboard, 4)
	stored, err := repository.Get(ctx, sessionID)
	if err != nil {
		t.Fatalf("Get failed session: %v", err)
	}
	if stored.Status != SessionStatusFailed {
		t.Fatalf("session status = %q, want failed", stored.Status)
	}
}

func TestServiceCorrectAnswerApprovesOnceAndRemovesKeyboard(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	service, repository, _, telegram, _ := newCaptchaTestService(t, 2, 3*time.Minute)
	if err := service.HandleJoinRequest(
		ctx,
		testJoinRequest(testProtectedChatID, 123, 555),
	); err != nil {
		t.Fatalf("HandleJoinRequest: %v", err)
	}
	snapshot := telegram.snapshot()
	sessionID, _ := keyboardSessionAndData(t, snapshot.sent[0].Keyboard, 4)
	stored, err := repository.Get(ctx, sessionID)
	if err != nil {
		t.Fatalf("Get session: %v", err)
	}
	correctData := fmt.Sprintf("%s%s:%d", CallbackPrefix, sessionID, stored.CorrectIdx)

	if err := service.HandleCallback(ctx, testCallback(999, correctData)); err != nil {
		t.Fatalf("foreign HandleCallback: %v", err)
	}
	snapshot = telegram.snapshot()
	if len(snapshot.approvals) != 0 || len(snapshot.declines) != 0 {
		t.Fatalf("foreign callback changed join request: approvals=%d declines=%d",
			len(snapshot.approvals), len(snapshot.declines))
	}
	if len(snapshot.answers) != 1 || !snapshot.answers[0].Alert {
		t.Fatalf("foreign callback answers = %+v, want one alert", snapshot.answers)
	}
	stillPending, err := repository.Get(ctx, sessionID)
	if err != nil || stillPending.Status != SessionStatusPending {
		t.Fatalf("session after foreign callback = %+v, err=%v", stillPending, err)
	}

	if err := service.HandleCallback(ctx, testCallback(123, correctData)); err != nil {
		t.Fatalf("correct HandleCallback: %v", err)
	}
	snapshot = telegram.snapshot()
	if len(snapshot.approvals) != 1 ||
		snapshot.approvals[0] != (joinRequestCall{ChatID: testProtectedChatID, UserID: 123}) {
		t.Fatalf("approvals = %+v", snapshot.approvals)
	}
	if len(snapshot.declines) != 0 {
		t.Fatalf("declines = %+v, want none", snapshot.declines)
	}
	if len(snapshot.captions) != 0 {
		t.Fatalf("passed captcha must be deleted, not edited; captions = %+v", snapshot.captions)
	}
	if len(snapshot.deletes) != 1 ||
		snapshot.deletes[0] != (deleteMessageCall{ChatID: 555, MessageID: stored.MessageID}) {
		t.Fatalf("passed captcha delete calls = %+v", snapshot.deletes)
	}
	if len(snapshot.answers) < 2 || snapshot.answers[len(snapshot.answers)-1].Text != "Проверка пройдена." {
		t.Fatalf("answers = %+v", snapshot.answers)
	}
	passed, err := repository.Get(ctx, sessionID)
	if err != nil || passed.Status != SessionStatusPassed {
		t.Fatalf("session after correct answer = %+v, err=%v", passed, err)
	}

	if err := service.HandleCallback(ctx, testCallback(123, correctData)); err != nil {
		t.Fatalf("repeated HandleCallback: %v", err)
	}
	snapshot = telegram.snapshot()
	if len(snapshot.approvals) != 1 {
		t.Fatalf("repeated callback approved %d times, want 1", len(snapshot.approvals))
	}
	if len(snapshot.deletes) != 1 {
		t.Fatalf("repeated callback deleted captcha %d times, want 1", len(snapshot.deletes))
	}
	if last := snapshot.answers[len(snapshot.answers)-1]; last.Text != "Задание уже завершено." {
		t.Fatalf("repeated callback answer = %+v", last)
	}
}

func TestServiceWrongAnswersReplaceChallengeThenExhaustAttempts(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	service, repository, provider, telegram, _ := newCaptchaTestService(t, 2, 3*time.Minute)
	if err := service.HandleJoinRequest(
		ctx,
		testJoinRequest(testProtectedChatID, 123, 555),
	); err != nil {
		t.Fatalf("HandleJoinRequest: %v", err)
	}
	snapshot := telegram.snapshot()
	sessionID, _ := keyboardSessionAndData(t, snapshot.sent[0].Keyboard, 4)
	before, err := repository.Get(ctx, sessionID)
	if err != nil {
		t.Fatalf("Get initial session: %v", err)
	}

	firstWrong := fmt.Sprintf("%s%s:%d", CallbackPrefix, sessionID, (before.CorrectIdx+1)%4)
	if err := service.HandleCallback(ctx, testCallback(123, firstWrong)); err != nil {
		t.Fatalf("first wrong HandleCallback: %v", err)
	}
	replacement := provider.LastChallenge()
	afterFirst, err := repository.Get(ctx, sessionID)
	if err != nil {
		t.Fatalf("Get session after first wrong: %v", err)
	}
	if afterFirst.Status != SessionStatusPending || afterFirst.Attempts != 1 {
		t.Fatalf("session after first wrong = %+v", afterFirst)
	}
	if afterFirst.ClassID == before.ClassID {
		t.Fatalf("replacement class %q did not change from %q", afterFirst.ClassID, before.ClassID)
	}
	if afterFirst.ClassID != replacement.ClassID ||
		afterFirst.CorrectIdx != replacement.CorrectIndex {
		t.Fatalf("replacement challenge mismatch: session=%+v provider=%+v", afterFirst, replacement)
	}
	snapshot = telegram.snapshot()
	if len(snapshot.edits) != 1 || len(snapshot.sent) != 1 {
		t.Fatalf("edits=%d sent=%d, want 1 and 1", len(snapshot.edits), len(snapshot.sent))
	}
	edit := snapshot.edits[0]
	if edit.ChatID != 555 || edit.MessageID != before.MessageID ||
		edit.RelativePath != replacement.ImagePath ||
		edit.Caption != "Неверно. Что изображено на фото? Осталось попыток: 1." {
		t.Fatalf("replacement edit = %+v", edit)
	}
	keyboardSessionAndData(t, edit.Keyboard, 4)
	if last := snapshot.answers[len(snapshot.answers)-1]; last.Text != "Неверно. Осталось попыток: 1." {
		t.Fatalf("first wrong answer = %+v", last)
	}

	secondWrong := fmt.Sprintf("%s%s:%d", CallbackPrefix, sessionID, (afterFirst.CorrectIdx+1)%4)
	if err := service.HandleCallback(ctx, testCallback(123, secondWrong)); err != nil {
		t.Fatalf("second wrong HandleCallback: %v", err)
	}
	failed, err := repository.Get(ctx, sessionID)
	if err != nil {
		t.Fatalf("Get failed session: %v", err)
	}
	if failed.Status != SessionStatusFailed {
		t.Fatalf("session status = %q, want failed", failed.Status)
	}
	if failed.Attempts != 2 {
		t.Fatalf("failed session attempts = %d, want 2", failed.Attempts)
	}
	snapshot = telegram.snapshot()
	if len(snapshot.declines) != 1 ||
		snapshot.declines[0] != (joinRequestCall{ChatID: testProtectedChatID, UserID: 123}) {
		t.Fatalf("declines = %+v", snapshot.declines)
	}
	if len(snapshot.edits) != 1 {
		t.Fatalf("edits after exhausted attempts = %d, want 1", len(snapshot.edits))
	}
	if len(snapshot.captions) != 1 {
		t.Fatalf("caption edits after exhausted attempts = %d, want 1", len(snapshot.captions))
	}
	captionEdit := snapshot.captions[0]
	if captionEdit.Caption != failedCaption || captionEdit.MessageID != before.MessageID {
		t.Fatalf("failed caption edit = %+v", captionEdit)
	}
	assertEmptyKeyboard(t, captionEdit.Keyboard)
	if last := snapshot.answers[len(snapshot.answers)-1]; last.Text != "Неверно. Попытки закончились, заявка отклонена." {
		t.Fatalf("exhausted answer = %+v", last)
	}

	if err := service.HandleCallback(ctx, testCallback(123, secondWrong)); err != nil {
		t.Fatalf("callback after failure: %v", err)
	}
	snapshot = telegram.snapshot()
	if len(snapshot.declines) != 1 {
		t.Fatalf("callback after failure declined again: %+v", snapshot.declines)
	}
}

func TestServiceReplacementPhotoFallsBackToNewMessage(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	service, repository, provider, telegram, _ := newCaptchaTestService(t, 3, 3*time.Minute)
	if err := service.HandleJoinRequest(
		ctx,
		testJoinRequest(testProtectedChatID, 123, 555),
	); err != nil {
		t.Fatalf("HandleJoinRequest: %v", err)
	}
	telegram.editPhotoErr = errors.New("Bad Request: message to edit not found")

	initial := telegram.snapshot()
	sessionID, _ := keyboardSessionAndData(t, initial.sent[0].Keyboard, 4)
	stored, err := repository.Get(ctx, sessionID)
	if err != nil {
		t.Fatalf("Get session: %v", err)
	}
	wrongData := fmt.Sprintf("%s%s:%d", CallbackPrefix, sessionID, (stored.CorrectIdx+1)%4)
	if err := service.HandleCallback(ctx, testCallback(123, wrongData)); err != nil {
		t.Fatalf("wrong HandleCallback: %v", err)
	}

	snapshot := telegram.snapshot()
	if len(snapshot.edits) != 1 || len(snapshot.sent) != 2 || len(snapshot.deletes) != 1 {
		t.Fatalf("edits=%d sent=%d deletes=%d, want 1, 2 and 1",
			len(snapshot.edits), len(snapshot.sent), len(snapshot.deletes))
	}
	if snapshot.deletes[0] != (deleteMessageCall{ChatID: 555, MessageID: initial.sent[0].MessageID}) {
		t.Fatalf("delete call = %+v", snapshot.deletes[0])
	}
	replacement := snapshot.sent[1]
	if replacement.ChatID != 555 || replacement.RelativePath != provider.LastChallenge().ImagePath {
		t.Fatalf("replacement message = %+v", replacement)
	}
	keyboardSessionAndData(t, replacement.Keyboard, 4)
	updated, err := repository.Get(ctx, sessionID)
	if err != nil {
		t.Fatalf("Get updated session: %v", err)
	}
	if updated.MessageID != replacement.MessageID || updated.Attempts != 1 {
		t.Fatalf("updated session = %+v", updated)
	}
}

func TestServiceReplacementProviderFailureDeclinesAndPersistsAttempt(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	service, repository, provider, telegram, _ := newCaptchaTestService(t, 3, 3*time.Minute)
	provider.failAtCall = 2
	if err := service.HandleJoinRequest(
		ctx,
		testJoinRequest(testProtectedChatID, 123, 555),
	); err != nil {
		t.Fatalf("HandleJoinRequest: %v", err)
	}
	initial := telegram.snapshot()
	sessionID, _ := keyboardSessionAndData(t, initial.sent[0].Keyboard, 4)
	stored, err := repository.Get(ctx, sessionID)
	if err != nil {
		t.Fatalf("Get session: %v", err)
	}
	wrongData := fmt.Sprintf("%s%s:%d", CallbackPrefix, sessionID, (stored.CorrectIdx+1)%4)
	if err := service.HandleCallback(ctx, testCallback(123, wrongData)); err == nil {
		t.Fatal("expected a provider failure from HandleCallback")
	}

	failed, err := repository.Get(ctx, sessionID)
	if err != nil {
		t.Fatalf("Get failed session: %v", err)
	}
	if failed.Status != SessionStatusFailed || failed.Attempts != 1 {
		t.Fatalf("failed session = %+v, want failed with 1 attempt", failed)
	}
	snapshot := telegram.snapshot()
	if len(snapshot.declines) != 1 {
		t.Fatalf("declines = %d, want 1", len(snapshot.declines))
	}
	if len(snapshot.answers) != 1 || !snapshot.answers[0].Alert {
		t.Fatalf("answers = %+v, want alert", snapshot.answers)
	}
}

func TestServiceProcessExpiredDeclinesAndRemovesKeyboard(t *testing.T) {
	t.Parallel()

	tests := []struct {
		name       string
		declineErr error
	}{
		{name: "normal timeout"},
		{name: "hide requester missing", declineErr: errors.New("Bad Request: HIDE_REQUESTER_MISSING")},
		{name: "user already participant", declineErr: errors.New("Bad Request: USER_ALREADY_PARTICIPANT")},
	}
	for _, test := range tests {
		test := test
		t.Run(test.name, func(t *testing.T) {
			t.Parallel()

			ctx := context.Background()
			service, repository, _, telegram, clock := newCaptchaTestService(t, 2, 3*time.Minute)
			telegram.declineErr = test.declineErr
			if err := service.HandleJoinRequest(
				ctx,
				testJoinRequest(testProtectedChatID, 123, 555),
			); err != nil {
				t.Fatalf("HandleJoinRequest: %v", err)
			}
			initial := telegram.snapshot()
			sessionID, _ := keyboardSessionAndData(t, initial.sent[0].Keyboard, 4)
			stored, err := repository.Get(ctx, sessionID)
			if err != nil {
				t.Fatalf("Get session: %v", err)
			}

			clock.Advance(3 * time.Minute)
			service.ProcessExpired(ctx)

			expired, err := repository.Get(ctx, sessionID)
			if err != nil {
				t.Fatalf("Get expired session: %v", err)
			}
			if expired.Status != SessionStatusExpired {
				t.Fatalf("session status = %q, want expired", expired.Status)
			}
			snapshot := telegram.snapshot()
			if len(snapshot.declines) != 1 ||
				snapshot.declines[0] != (joinRequestCall{ChatID: testProtectedChatID, UserID: 123}) {
				t.Fatalf("declines = %+v", snapshot.declines)
			}
			if len(snapshot.captions) != 1 {
				t.Fatalf("caption edits = %d, want 1", len(snapshot.captions))
			}
			caption := snapshot.captions[0]
			if caption.ChatID != 555 || caption.MessageID != stored.MessageID ||
				caption.Caption != expiredCaption {
				t.Fatalf("expired caption edit = %+v", caption)
			}
			assertEmptyKeyboard(t, caption.Keyboard)
		})
	}
}

func TestServiceCallbackAfterExpiryClosesSession(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	service, repository, _, telegram, clock := newCaptchaTestService(t, 2, 3*time.Minute)
	if err := service.HandleJoinRequest(
		ctx,
		testJoinRequest(testProtectedChatID, 123, 555),
	); err != nil {
		t.Fatalf("HandleJoinRequest: %v", err)
	}
	initial := telegram.snapshot()
	sessionID, _ := keyboardSessionAndData(t, initial.sent[0].Keyboard, 4)
	stored, err := repository.Get(ctx, sessionID)
	if err != nil {
		t.Fatalf("Get session: %v", err)
	}
	clock.Advance(3 * time.Minute)

	correctData := fmt.Sprintf("%s%s:%d", CallbackPrefix, sessionID, stored.CorrectIdx)
	if err := service.HandleCallback(ctx, testCallback(123, correctData)); err != nil {
		t.Fatalf("expired HandleCallback: %v", err)
	}
	expired, err := repository.Get(ctx, sessionID)
	if err != nil || expired.Status != SessionStatusExpired {
		t.Fatalf("session after expired callback = %+v, err=%v", expired, err)
	}
	snapshot := telegram.snapshot()
	if len(snapshot.approvals) != 0 || len(snapshot.declines) != 1 {
		t.Fatalf("approvals=%d declines=%d, want 0 and 1",
			len(snapshot.approvals), len(snapshot.declines))
	}
	if len(snapshot.captions) != 1 || snapshot.captions[0].Caption != expiredCaption {
		t.Fatalf("expired captions = %+v", snapshot.captions)
	}
	assertEmptyKeyboard(t, snapshot.captions[0].Keyboard)
	if last := snapshot.answers[len(snapshot.answers)-1]; last.Text != "Время проверки истекло." {
		t.Fatalf("expired callback answer = %+v", last)
	}
}

func TestServiceRunWorkerExpiresSessionsAndStopsWithContext(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	service, repository, _, telegram, clock := newCaptchaTestService(t, 2, 3*time.Minute)
	if err := service.HandleJoinRequest(
		ctx,
		testJoinRequest(testProtectedChatID, 123, 555),
	); err != nil {
		t.Fatalf("HandleJoinRequest: %v", err)
	}
	initial := telegram.snapshot()
	sessionID, _ := keyboardSessionAndData(t, initial.sent[0].Keyboard, 4)
	clock.Advance(3 * time.Minute)

	runCtx, cancel := context.WithCancel(context.Background())
	done := make(chan struct{})
	go func() {
		service.Run(runCtx)
		close(done)
	}()

	deadline := time.After(2 * time.Second)
	for {
		stored, err := repository.Get(context.Background(), sessionID)
		captionCount := len(telegram.snapshot().captions)
		if err == nil && stored.Status == SessionStatusExpired && captionCount == 1 {
			break
		}
		select {
		case <-deadline:
			t.Fatalf("worker did not expire session: session=%+v err=%v captions=%d",
				stored, err, captionCount)
		case <-time.After(10 * time.Millisecond):
		}
	}

	cancel()
	select {
	case <-done:
	case <-time.After(time.Second):
		t.Fatal("captcha worker did not stop after context cancellation")
	}

	alreadyCanceled, cancelImmediately := context.WithCancel(context.Background())
	cancelImmediately()
	stopped := make(chan struct{})
	go func() {
		service.Run(alreadyCanceled)
		close(stopped)
	}()
	select {
	case <-stopped:
	case <-time.After(time.Second):
		t.Fatal("captcha worker ignored an already canceled context")
	}
}

func TestServiceBuildKeyboardAndCallbackParsing(t *testing.T) {
	t.Parallel()

	challenge := Challenge{Options: []Option{
		{Label: "Рыба"},
		{Label: "Собака"},
		{Label: "Магнитофон"},
		{Label: "Бензопила"},
		{Label: "Церковь"},
	}}
	keyboard := buildKeyboard("session-id-123", challenge)
	if len(keyboard.InlineKeyboard) != 3 ||
		len(keyboard.InlineKeyboard[0]) != 2 ||
		len(keyboard.InlineKeyboard[1]) != 2 ||
		len(keyboard.InlineKeyboard[2]) != 1 {
		t.Fatalf("keyboard rows = %+v", keyboard.InlineKeyboard)
	}
	if keyboard.InlineKeyboard[0][0].CallbackData != "cap:session-id-123:0" ||
		keyboard.InlineKeyboard[2][0].CallbackData != "cap:session-id-123:4" {
		t.Fatalf("keyboard callback data = %+v", keyboard.InlineKeyboard)
	}
	assertEmptyKeyboard(t, emptyKeyboard())

	valid := []struct {
		data string
		id   string
		idx  int
	}{
		{data: "cap:abcdefgh:0", id: "abcdefgh", idx: 0},
		{data: "cap:Session_ID-1234567890ABCDEF:99", id: "Session_ID-1234567890ABCDEF", idx: 99},
	}
	for _, test := range valid {
		id, idx, ok := ParseCallbackData(test.data)
		if !ok || id != test.id || idx != test.idx {
			t.Fatalf("ParseCallbackData(%q) = (%q, %d, %v), want (%q, %d, true)",
				test.data, id, idx, ok, test.id, test.idx)
		}
	}
	invalid := []string{
		"",
		"cap",
		"cap:",
		"cap::0",
		"cap:short:0",
		"cap:" + strings.Repeat("a", 33) + ":0",
		"cap:abcdefgh:-1",
		"cap:abcdefgh:+1",
		"cap:abcdefgh:100",
		"cap:abcdefgh:1x",
		"cap:abcdefgh:000",
		"cap:abcdefgh",
		"cap:abcdefgh:1:2",
		"other:abcdefgh:0",
		"cap:abcdefgh$:0",
		"cap:abcdefgh:" + strings.Repeat("1", 52),
	}
	for _, data := range invalid {
		if id, idx, ok := ParseCallbackData(data); ok {
			t.Fatalf("ParseCallbackData(%q) = (%q, %d, true), want invalid", data, id, idx)
		}
	}
}

func TestServiceInitialCaptionUsesRussianPlurals(t *testing.T) {
	t.Parallel()

	tests := []struct {
		attempts int
		timeout  time.Duration
		want     string
	}{
		{
			attempts: 2,
			timeout:  3 * time.Minute,
			want:     challengePrompt + " У вас есть 2 попытки и 3 минуты.",
		},
		{
			attempts: 1,
			timeout:  time.Minute,
			want:     challengePrompt + " У вас есть 1 попытка и 1 минута.",
		},
		{
			attempts: 3,
			timeout:  90 * time.Second,
			want:     challengePrompt + " У вас есть 3 попытки и 2 минуты.",
		},
	}
	for _, test := range tests {
		service := &Service{options: ServiceOptions{
			MaxAttempts: test.attempts,
			Timeout:     test.timeout,
		}}
		if got := service.initialCaption(); got != test.want {
			t.Fatalf("initialCaption(%d, %v) = %q, want %q",
				test.attempts, test.timeout, got, test.want)
		}
	}
}
