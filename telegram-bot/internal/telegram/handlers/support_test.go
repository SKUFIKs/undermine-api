package handlers

import (
	"context"
	"errors"
	"strings"
	"testing"
	"time"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

const testSupportGroupID int64 = -100500
const testSupportThreadID int64 = 55
const testSelfBotID int64 = 777

func newSupportTestHandler() (*Handler, *fakeAPI, *fakeMessenger, *fakeObserver) {
	h, apiClient, messenger, observer := newTestHandler()
	h.ConfigureSupport(testSupportGroupID, testSupportThreadID, 10*time.Minute, testSelfBotID)
	return h, apiClient, messenger, observer
}

func supportUpdate(chatID int64, chatType models.ChatType, text string, fromID int64, mediaGroup string) *models.Update {
	return &models.Update{
		ID: 30,
		Message: &models.Message{
			ID:           31,
			Text:         text,
			MediaGroupID: mediaGroup,
			Chat:         models.Chat{ID: chatID, Type: chatType},
			From:         &models.User{ID: fromID, Username: "player", IsBot: false},
		},
	}
}

func TestSupportButtonsHiddenWhenGroupNotConfiguredAndManualSupportUnavailable(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newTestHandler()
	apiClient.profile = &api.UserProfile{RealName: "Player", Username: "player"}

	handler.Start(context.Background(), nil, updateWithText("/start"))
	if hasCallbackButton(lastSent(t, messenger).keyboard, supportButtonLabel, "sup:start") {
		t.Fatal("support button must be hidden when SUPPORT_GROUP_ID=0")
	}

	messenger.messages = nil
	handler.Profile(context.Background(), nil, updateWithText("/profile"))
	if hasCallbackButton(lastSent(t, messenger).keyboard, supportButtonLabel, "sup:start") {
		t.Fatal("profile keyboard must not contain support button when disabled")
	}

	messenger.messages = nil
	handler.Support(context.Background(), nil, updateWithText("/support"))
	msg := lastSent(t, messenger)
	if !strings.Contains(msg.text, "Техподдержка временно недоступна") {
		t.Fatalf("unexpected unavailable message: %s", msg.text)
	}
	if apiClient.supportCalls != 0 {
		t.Fatal("/support must not call API when SUPPORT_GROUP_ID=0")
	}

	enabled, enabledAPI, enabledMessenger, _ := newSupportTestHandler()
	enabledAPI.profile = &api.UserProfile{RealName: "Player", Username: "player"}
	enabled.Start(context.Background(), nil, updateWithText("/start"))
	if !hasCallbackButton(lastSent(t, enabledMessenger).keyboard, supportButtonLabel, "sup:start") {
		t.Fatal("start must include support button when enabled")
	}
	enabledMessenger.messages = nil
	enabled.Profile(context.Background(), nil, updateWithText("/profile"))
	if !hasCallbackButton(lastSent(t, enabledMessenger).keyboard, supportButtonLabel, "sup:start") {
		t.Fatal("profile must include support button when enabled")
	}
	enabledAPI.downloads = sampleDownloadsCatalog()
	enabledMessenger.messages = nil
	enabled.Download(context.Background(), nil, updateWithText("/download"))
	if !hasCallbackButton(lastSent(t, enabledMessenger).keyboard, supportButtonLabel, "sup:start") {
		t.Fatal("download must include support button when enabled")
	}
}

func TestSupportPlayerCreateFlowAndFSMValidation(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newSupportTestHandler()
	apiClient.supportStatus = &api.SupportStatus{SupportEnabled: true}
	apiClient.createSupport = &api.CreateSupportTicketResponse{
		TicketID:  42,
		Status:    "open",
		CreatedAt: time.Date(2026, 12, 16, 15, 10, 0, 0, time.UTC),
		User: api.SupportUserProfile{
			Linked: true, Username: stringPtr("steve"), Role: stringPtr("user"), PlayTime: 45000,
		},
	}

	handler.Support(context.Background(), nil, updateWithText("/support"))
	if !strings.Contains(lastSent(t, messenger).text, "Опишите вашу проблему") {
		t.Fatalf("missing support prompt: %s", lastSent(t, messenger).text)
	}
	if !hasCallbackButton(lastSent(t, messenger).keyboard, supportCancelLabel, "sup:cancel") {
		t.Fatalf("missing cancel button: %+v", lastSent(t, messenger).keyboard)
	}
	callsAfterStatus := apiClient.supportCalls

	// Too short: stays in FSM and does not call API.
	messenger.messages = nil
	handler.Default(context.Background(), nil, updateWithText("hi"))
	if apiClient.supportCalls != callsAfterStatus || !strings.Contains(lastSent(t, messenger).text, "от 5 до 2000") {
		t.Fatalf("short message must be rejected, calls=%d msg=%s", apiClient.supportCalls, lastSent(t, messenger).text)
	}

	// Sticker is rejected while staying in FSM.
	messenger.messages = nil
	sticker := updateWithText("")
	sticker.Message.Sticker = &models.Sticker{FileID: "sticker"}
	handler.Default(context.Background(), nil, sticker)
	if apiClient.supportCalls != callsAfterStatus {
		t.Fatal("sticker must not create ticket")
	}

	// Valid message creates ticket, publishes escaped card and replies to player.
	messenger.messages = nil
	callsBeforeCreate := apiClient.supportCalls
	handler.Default(context.Background(), nil, updateWithText("Не запускается лаунчер <b>совсем</b>"))
	if apiClient.supportCalls == callsBeforeCreate {
		t.Fatal("expected create ticket API call")
	}
	createReq, ok := apiClient.lastSupportRequest.(api.CreateSupportTicketRequest)
	if !ok || createReq.MessageText == "" || createReq.TelegramID != 123 {
		t.Fatalf("unexpected create request: %+v", apiClient.lastSupportRequest)
	}
	var groupCard *sentMessage
	for i := range messenger.messages {
		if messenger.messages[i].chatID == testSupportGroupID {
			groupCard = &messenger.messages[i]
			break
		}
	}
	if groupCard == nil {
		t.Fatalf("missing group card: %+v", messenger.messages)
	}
	if !strings.Contains(groupCard.text, "Обращение #42 [Открыто]") ||
		!strings.Contains(groupCard.text, "&lt;b&gt;совсем&lt;/b&gt;") ||
		strings.Contains(groupCard.text, "<b>совсем</b>") {
		t.Fatalf("unexpected card text: %s", groupCard.text)
	}
	if groupCard.threadID != int(testSupportThreadID) || groupCard.keyboard == nil ||
		!hasCallbackButton(groupCard.keyboard, "Ответить", "sup:adm:reply:42") ||
		!hasCallbackButton(groupCard.keyboard, "Закрыть", "sup:adm:close:42") {
		t.Fatalf("unexpected card delivery: %+v", groupCard)
	}
	userReply := messenger.messages[len(messenger.messages)-1]
	if userReply.chatID != 42 ||
		!strings.Contains(userReply.text, "Спасибо за обращение") ||
		strings.Contains(userReply.text, "администраторам") ||
		strings.Contains(userReply.text, "рассмотрит") {
		t.Fatalf("unexpected player confirmation: %+v", userReply)
	}
	if len(observer.supportEvents) != 1 || observer.supportEvents[0] != (observedSupportEvent{"create", "success"}) {
		t.Fatalf("support events = %+v", observer.supportEvents)
	}

	// FSM is closed: the same message is now an unknown command, not a second ticket.
	messenger.messages = nil
	calls := apiClient.supportCalls
	handler.Default(context.Background(), nil, updateWithText("Ещё одно сообщение после закрытия FSM"))
	if apiClient.supportCalls != calls {
		t.Fatal("FSM must close after successful creation")
	}
}

func TestSupportMediaAlbumAndCancel(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newSupportTestHandler()
	apiClient.supportStatus = &api.SupportStatus{SupportEnabled: true}
	apiClient.createSupport = &api.CreateSupportTicketResponse{TicketID: 43, Status: "open", CreatedAt: time.Now(), User: api.SupportUserProfile{Linked: false}}

	// Reject oversized photo and remain in FSM.
	handler.Support(context.Background(), nil, updateWithText("/support"))
	callsAfterStatus := apiClient.supportCalls
	bigPhoto := updateWithText("")
	bigPhoto.Message.Photo = []models.PhotoSize{{FileID: "big", FileSize: 11 * 1024 * 1024, Width: 100, Height: 100}}
	handler.Default(context.Background(), nil, bigPhoto)
	if apiClient.supportCalls != callsAfterStatus {
		t.Fatal("oversized photo must be rejected")
	}

	// Album first message accepted and FSM cleared; second album message ignored.
	messenger.messages = nil
	album := updateWithText("")
	album.Message.MediaGroupID = "album-1"
	album.Message.Caption = "Скриншот проблемы"
	album.Message.Photo = []models.PhotoSize{{FileID: "small-photo", FileSize: 1024, Width: 10, Height: 10}}
	handler.Default(context.Background(), nil, album)
	if apiClient.supportCalls == callsAfterStatus {
		t.Fatal("expected ticket creation for album first message")
	}
	createReq, _ := apiClient.lastSupportRequest.(api.CreateSupportTicketRequest)
	if !createReq.HasAttachment {
		t.Fatal("attachment flag must be sent")
	}
	var media *sentMessage
	for i := range messenger.messages {
		if messenger.messages[i].mediaKind == "photo" {
			media = &messenger.messages[i]
		}
	}
	if media == nil || media.replyTo == 0 || media.fileID != "small-photo" {
		t.Fatalf("expected photo reply to card: %+v", messenger.messages)
	}
	callsAfterFirst := apiClient.supportCalls
	messenger.messages = nil
	album2 := updateWithText("")
	album2.Message.MediaGroupID = "album-1"
	album2.Message.Caption = "Второе фото альбома"
	album2.Message.Photo = []models.PhotoSize{{FileID: "small-photo-2", FileSize: 1024, Width: 10, Height: 10}}
	handler.Default(context.Background(), nil, album2)
	if apiClient.supportCalls != callsAfterFirst {
		t.Fatal("second album message must not create duplicate")
	}

	// /cancel clears FSM.
	handler.Support(context.Background(), nil, updateWithText("/support"))
	messenger.messages = nil
	handler.Default(context.Background(), nil, updateWithText("/cancel"))
	if !strings.Contains(lastSent(t, messenger).text, "отменено") {
		t.Fatalf("unexpected cancel message: %s", lastSent(t, messenger).text)
	}
	calls := apiClient.supportCalls
	handler.Default(context.Background(), nil, updateWithText("Текст после отмены"))
	if apiClient.supportCalls != calls {
		t.Fatal("message after cancel must not create ticket")
	}
}

func TestSupportStartOpenTicketAppendAndCooldown(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newSupportTestHandler()
	apiClient.supportStatus = &api.SupportStatus{SupportEnabled: true, OpenTicketID: intPtr(42)}

	handler.Support(context.Background(), nil, updateWithText("/support"))
	if !hasCallbackButton(lastSent(t, messenger).keyboard, "Дополнить обращение #42", "sup:append:42") {
		t.Fatalf("must offer append button: %+v", lastSent(t, messenger).keyboard)
	}
	if strings.Contains(lastSent(t, messenger).text, "открытое") {
		t.Fatalf("open ticket screen must hide status: %s", lastSent(t, messenger).text)
	}

	appendScreen := handler.HandleSupportCallback(context.Background(), 123, "append", "42")
	if !strings.Contains(appendScreen.Text, "Дополнение к обращению #42") {
		t.Fatalf("unexpected append prompt: %+v", appendScreen)
	}

	groupID := testSupportGroupID
	cardID := 77
	apiClient.appendSupport = &api.AppendSupportUserMessageResponse{
		TicketID: 42, Status: "open", ConsecutiveUserMessages: 1, MessageID: 5,
		GroupChatID: &groupID, GroupMessageID: &cardID,
		Ticket: &api.SupportTicketDetails{
			ID: 42, TelegramID: 123, Status: "open", GroupChatID: &groupID, GroupMessageID: &cardID,
			CreatedAt: time.Now(), UpdatedAt: time.Now(),
			User: api.SupportUserProfile{Linked: false},
			Messages: []api.SupportTicketMessage{
				{ID: 1, SenderRole: "user", MessageText: "Первое сообщение", CreatedAt: time.Now()},
				{ID: 5, SenderRole: "user", MessageText: "Уточнение по проблеме", CreatedAt: time.Now()},
			},
		},
	}
	messenger.messages = nil
	handler.Default(context.Background(), nil, updateWithText("Уточнение по проблеме"))
	req, ok := apiClient.lastSupportRequest.(api.AppendSupportUserMessageRequest)
	if !ok || req.TelegramID != 123 || req.MessageText != "Уточнение по проблеме" {
		t.Fatalf("unexpected append request: %+v", apiClient.lastSupportRequest)
	}
	var groupReply *sentMessage
	for i := range messenger.messages {
		if messenger.messages[i].chatID == testSupportGroupID {
			groupReply = &messenger.messages[i]
		}
	}
	if groupReply == nil || groupReply.replyTo != cardID || !strings.Contains(groupReply.text, "Дополнение к обращению #42") {
		t.Fatalf("unexpected group append message: %+v", messenger.messages)
	}
	if len(messenger.edits) == 0 || !strings.Contains(messenger.edits[len(messenger.edits)-1].text, "[Открыто]") {
		t.Fatalf("group card was not refreshed to open after append: %+v", messenger.edits)
	}
	if len(observer.supportEvents) != 1 || observer.supportEvents[0] != (observedSupportEvent{"append", "success"}) {
		t.Fatalf("events=%+v", observer.supportEvents)
	}
	var appendConfirmation *sentMessage
	for i := range messenger.messages {
		if messenger.messages[i].chatID == 42 {
			appendConfirmation = &messenger.messages[i]
		}
	}
	if appendConfirmation == nil || !strings.Contains(appendConfirmation.text, "Спасибо") ||
		strings.Contains(appendConfirmation.text, "закрыто") {
		t.Fatalf("unexpected append confirmation: %+v", appendConfirmation)
	}

	apiClient.supportStatus = &api.SupportStatus{SupportEnabled: true, CooldownSecondsLeft: 120}
	messenger.messages = nil
	handler.Support(context.Background(), nil, updateWithText("/support"))
	if !strings.Contains(lastSent(t, messenger).text, "через 120 сек") {
		t.Fatalf("unexpected cooldown screen: %s", lastSent(t, messenger).text)
	}
}

func TestSupportGroupForceReplyStatelessAndPrivacy(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newSupportTestHandler()
	groupID := testSupportGroupID
	cardID := 50
	apiClient.supportTicket = &api.SupportTicketDetails{
		ID: 42, TelegramID: 123, TelegramUsername: stringPtr("steve_tg"), Status: "open",
		GroupChatID: &groupID, GroupMessageID: &cardID,
		CreatedAt: time.Now(), UpdatedAt: time.Now(),
		User: api.SupportUserProfile{
			Linked: true, UserID: int64Ptr(7), Username: stringPtr("steve"), RealName: stringPtr("Steve"),
			Role: stringPtr("user"), PlayTime: 3600, IsBanned: true, BanReason: stringPtr("cheat <x>"),
		},
		Messages: []api.SupportTicketMessage{{ID: 1, SenderRole: "user", MessageText: "Помогите <срочно>", CreatedAt: time.Now()}},
	}

	// Forbidden actor: toast response, no ForceReply message in group.
	apiClient.supportTicketErr = apiError(403, "FORBIDDEN", "no")
	before := len(messenger.messages)
	forbidden := handler.HandleSupportAdminCallback(context.Background(), testSupportGroupID, cardID, 999, "reply", "42")
	if !forbidden.SkipEdit || !forbidden.Alert || !strings.Contains(forbidden.AnswerText, "Недостаточно прав") {
		t.Fatalf("unexpected forbidden result: %+v", forbidden)
	}
	if len(messenger.messages) != before {
		t.Fatal("forbidden admin must not send ForceReply prompt to group")
	}

	apiClient.supportTicketErr = nil
	promptResult := handler.HandleSupportAdminCallback(context.Background(), testSupportGroupID, cardID, 900, "reply", "42")
	if !promptResult.SkipEdit || promptResult.Result != "success" {
		t.Fatalf("unexpected prompt result: %+v", promptResult)
	}
	var prompt *sentMessage
	for i := range messenger.messages {
		m := &messenger.messages[i]
		if m.chatID == testSupportGroupID && m.forceReply {
			prompt = m
		}
	}
	if prompt == nil || prompt.threadID != int(testSupportThreadID) || prompt.replyTo != cardID ||
		!strings.Contains(strings.ToLower(prompt.text), "напишите ответ на это сообщение") ||
		!strings.Contains(prompt.text, "#42") {
		t.Fatalf("unexpected ForceReply prompt: %+v", messenger.messages)
	}
	promptID := 9000 + len(messenger.messages)

	// Reply to card must be ignored even though card also contains #42.
	apiClient.adminReply = &api.AdminReplySupportTicketResponse{
		TicketID: 42, MessageID: 701, Status: "answered", Delivered: true,
		UserTelegramID: 123, GroupChatID: &groupID, GroupMessageID: &cardID,
		LastAdminName: stringPtr("admin"), UpdatedAt: time.Now(),
	}
	cardReply := groupReplyUpdate(cardID, "Обращение #42 [Открыто]", "Не должно уйти")
	handler.Default(context.Background(), nil, cardReply)
	if apiClient.replyCalls != 0 {
		t.Fatal("reply to card must not call admin-reply")
	}

	// Prompt map mismatch (another admin) is ignored.
	wrongAdmin := groupReplyUpdate(promptID, BuildSupportPromptText(42), "Чужой ответ")
	wrongAdmin.Message.From.ID = 901
	handler.Default(context.Background(), nil, wrongAdmin)
	if apiClient.replyCalls != 0 {
		t.Fatal("another admin must not hijack active prompt")
	}

	// Normal reply: delivery to player has no admin identity, card is updated, prompt deleted.
	messenger.messages = nil
	replyUpdate := groupReplyUpdate(promptID, BuildSupportPromptText(42), "Попробуйте перезапустить <b>лаунчер</b>")
	handler.Default(context.Background(), nil, replyUpdate)

	req, ok := apiClient.lastSupportRequest.(api.AdminReplySupportTicketRequest)
	if !ok || req.ActorTelegramID != 900 || req.MessageText != "Попробуйте перезапустить <b>лаунчер</b>" {
		t.Fatalf("unexpected admin reply request: %+v", apiClient.lastSupportRequest)
	}
	var playerMsg *sentMessage
	for i := range messenger.messages {
		if messenger.messages[i].chatID == 123 {
			playerMsg = &messenger.messages[i]
		}
	}
	if playerMsg == nil || !strings.Contains(playerMsg.text, "Ответ поддержки по вашему обращению") ||
		!strings.Contains(playerMsg.text, "&lt;b&gt;лаунчер&lt;/b&gt;") || strings.Contains(playerMsg.text, "<b>лаунчер</b>") {
		t.Fatalf("unexpected player delivery: %+v", playerMsg)
	}
	if strings.Contains(playerMsg.text, "admin") || strings.Contains(playerMsg.text, "900") ||
		strings.Contains(playerMsg.text, "777") {
		t.Fatalf("admin identity leaked to player: %s", playerMsg.text)
	}
	if !hasCallbackButton(playerMsg.keyboard, "Дополнить обращение #42", "sup:append:42") {
		t.Fatalf("missing append button for player: %+v", playerMsg.keyboard)
	}
	if len(messenger.edits) == 0 {
		t.Fatal("group card was not edited after admin reply")
	}
	lastEdit := messenger.edits[len(messenger.edits)-1]
	if lastEdit.messageID != cardID || !strings.Contains(lastEdit.text, "[Отвечено · @admin]") {
		t.Fatalf("unexpected card edit: %+v", lastEdit)
	}
	if len(messenger.deletes) == 0 || messenger.deletes[len(messenger.deletes)-1].messageID != promptID {
		t.Fatalf("prompt message was not deleted: %+v", messenger.deletes)
	}
	if len(observer.supportEvents) == 0 || observer.supportEvents[len(observer.supportEvents)-1] != (observedSupportEvent{"admin_reply", "success"}) {
		t.Fatalf("support events = %+v", observer.supportEvents)
	}

	// Stateless after restart: prompt map is empty, quoted prompt text still routes.
	fresh, freshAPI, freshMessenger, _ := newSupportTestHandler()
	freshAPI.supportTicket = apiClient.supportTicket
	freshAPI.adminReply = apiClient.adminReply
	fresh.Default(context.Background(), nil, groupReplyUpdate(promptID, BuildSupportPromptText(42), "Ответ после рестарта"))
	if freshAPI.replyCalls != 1 {
		t.Fatal("stateless ForceReply parsing must work after restart")
	}
	if len(freshMessenger.edits) == 0 {
		t.Fatal("card must be refreshed after stateless reply")
	}

	// Reply to prompt with /cancel clears and does not call API.
	handler.Default(context.Background(), nil, groupReplyUpdate(promptID+10, BuildSupportPromptText(42), "/cancel"))
	if apiClient.replyCalls != 1 {
		t.Fatal("/cancel reply must not call admin reply")
	}
}

func TestSupportAdminReplyBlockedUserAndClose(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newSupportTestHandler()
	groupID := testSupportGroupID
	cardID := 50
	apiClient.supportTicket = &api.SupportTicketDetails{
		ID: 42, TelegramID: 123, Status: "open",
		GroupChatID: &groupID, GroupMessageID: &cardID,
		CreatedAt: time.Now(), UpdatedAt: time.Now(),
		User:     api.SupportUserProfile{Linked: false},
		Messages: []api.SupportTicketMessage{{ID: 1, SenderRole: "user", MessageText: "Help", CreatedAt: time.Now()}},
	}
	apiClient.adminReply = &api.AdminReplySupportTicketResponse{
		TicketID: 42, MessageID: 702, Status: "answered", Delivered: true,
		UserTelegramID: 123, GroupChatID: &groupID, GroupMessageID: &cardID,
		UpdatedAt: time.Now(),
	}
	messenger.sendErrByChat = map[int64]error{
		123: errors.New("send telegram message: forbidden"),
	}

	handler.Default(context.Background(), nil, groupReplyUpdate(60, BuildSupportPromptText(42), "Ответ заблокированному"))
	if apiClient.deliveryCalls != 1 || apiClient.lastDelivery {
		t.Fatalf("delivered=false was not recorded: calls=%d last=%v", apiClient.deliveryCalls, apiClient.lastDelivery)
	}
	foundBlockedNotice := false
	for _, m := range messenger.messages {
		if m.chatID == testSupportGroupID && strings.Contains(m.text, "пользователь заблокировал бота") {
			foundBlockedNotice = true
		}
	}
	if !foundBlockedNotice {
		t.Fatalf("group did not receive blocked notice: %+v", messenger.messages)
	}
	if len(observer.supportEvents) == 0 || observer.supportEvents[len(observer.supportEvents)-1] != (observedSupportEvent{"admin_reply", "user_blocked"}) {
		t.Fatalf("support events = %+v", observer.supportEvents)
	}

	// Close callback notifies player and removes card buttons.
	messenger.sendErrByChat = nil
	closeName := "admin"
	apiClient.closeSupport = &api.CloseSupportTicketResponse{
		TicketID: 42, Status: "closed", ClosedAt: time.Now(), UserTelegramID: 123,
		GroupChatID: &groupID, GroupMessageID: &cardID, LastAdminName: &closeName,
	}
	apiClient.supportTicket.Status = "closed"
	messenger.messages = nil
	closeResult := handler.HandleSupportAdminCallback(context.Background(), testSupportGroupID, cardID, 900, "close", "42")
	if !closeResult.SkipEdit || closeResult.Result != "success" || apiClient.closeCalls != 1 {
		t.Fatalf("unexpected close result: %+v calls=%d", closeResult, apiClient.closeCalls)
	}
	foundCloseNotice := false
	for _, m := range messenger.messages {
		if m.chatID == 123 && strings.Contains(m.text, "Спасибо за обращение") {
			foundCloseNotice = true
		}
		if m.chatID == 123 && strings.Contains(m.text, "закрыто") {
			t.Fatalf("close notice must hide status: %s", m.text)
		}
	}
	if !foundCloseNotice {
		t.Fatalf("player close notice missing: %+v", messenger.messages)
	}
	if len(messenger.edits) == 0 {
		t.Fatal("closed card was not edited")
	}
	lastEdit := messenger.edits[len(messenger.edits)-1]
	if !strings.Contains(lastEdit.text, "Закрыто") || lastEdit.keyboard == nil || len(lastEdit.keyboard.InlineKeyboard) != 0 {
		t.Fatalf("unexpected closed card: %+v", lastEdit)
	}
}

func TestSupportCardEscapingAndStateTTL(t *testing.T) {
	t.Parallel()

	card := renderSupportCard(9, "open", 55, "nick<script>", time.Date(2026, 12, 16, 15, 0, 0, 0, time.UTC),
		api.SupportUserProfile{
			Linked: true, UserID: int64Ptr(7), Username: stringPtr("u<&>"), RealName: stringPtr("Name<b>"),
			Role: stringPtr("moderator"), PlayTime: 3660, IsBanned: true, BanReason: stringPtr("bad<tag>"),
		},
		"text <i>msg</i>", "adm<&>", "answer <u>text</u>", false)
	for _, want := range []string{
		"Обращение #9 [Открыто]",
		"&lt;b&gt;", "&lt;i&gt;msg&lt;/i&gt;", "ЗАБЛОКИРОВАН", "bad&lt;tag&gt;",
		"answer &lt;u&gt;text&lt;/u&gt;", "(не доставлено)",
	} {
		if !strings.Contains(card, want) {
			t.Fatalf("card does not contain %q: %s", want, card)
		}
	}
	if strings.Contains(card, "<b>") || strings.Contains(card, "nick<script>") {
		t.Fatalf("unescaped content in card: %s", card)
	}

	store := newSupportStateStore()
	now := time.Now()
	store.setState(1, supportFSMCreate, 0, time.Second, now)
	if _, ok := store.getState(1, now.Add(500*time.Millisecond)); !ok {
		t.Fatal("state must be alive within TTL")
	}
	if _, ok := store.getState(1, now.Add(2*time.Second)); ok {
		t.Fatal("state must expire after TTL")
	}
}

func groupReplyUpdate(replyToID int, replyText, text string) *models.Update {
	return &models.Update{
		ID: 40,
		Message: &models.Message{
			ID:   41,
			Text: text,
			Chat: models.Chat{ID: testSupportGroupID, Type: models.ChatTypeSupergroup},
			From: &models.User{ID: 900, Username: "admin", IsBot: false},
			ReplyToMessage: &models.Message{
				ID:   replyToID,
				Text: replyText,
				From: &models.User{ID: testSelfBotID, IsBot: true},
			},
		},
	}
}

func intPtr(v int) *int { return &v }
