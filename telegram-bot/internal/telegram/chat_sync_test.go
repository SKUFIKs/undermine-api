package telegram

import (
	"context"
	"errors"
	"io"
	"log/slog"
	"testing"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	botapi "github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

type fakeChatSyncClient struct {
	requests []botapi.TelegramKnownChatSyncRequest
	err      error
}

func (f *fakeChatSyncClient) SyncChat(
	_ context.Context,
	request botapi.TelegramKnownChatSyncRequest,
) (*botapi.TelegramKnownChat, error) {
	f.requests = append(f.requests, request)
	if f.err != nil {
		return nil, f.err
	}
	return &botapi.TelegramKnownChat{ChatID: request.ChatID}, nil
}

func TestMyChatMemberMappingAndGuardPassThrough(t *testing.T) {
	t.Parallel()

	logger := slog.New(slog.NewTextHandler(io.Discard, nil))
	update := &models.ChatMemberUpdated{
		Chat: models.Chat{
			ID:       -100500,
			Type:     models.ChatTypeSupergroup,
			Title:    "UnderMine News",
			Username: "@undermine_news",
		},
		NewChatMember: models.ChatMember{Type: models.ChatMemberTypeAdministrator},
	}

	request, ok := syncRequestFromChatMember(update)
	if !ok {
		t.Fatal("administrator my_chat_member must be mapped")
	}
	if request.ChatID != -100500 || request.ChatType != "supergroup" ||
		request.Title != "UnderMine News" || request.BotStatus != "administrator" ||
		request.Username == nil || *request.Username != "undermine_news" ||
		request.IsSupportGroup {
		t.Fatalf("sync request = %+v", request)
	}
	supportRequest, _ := syncRequestFromChatMember(update, -100500)
	if !supportRequest.IsSupportGroup {
		t.Fatalf("support group flag = false: %+v", supportRequest)
	}

	client := &fakeChatSyncClient{}
	syncMyChatMember(context.Background(), client, update, logger)
	if len(client.requests) != 1 || client.requests[0].ChatID != -100500 {
		t.Fatalf("sync requests = %+v", client.requests)
	}

	failing := &fakeChatSyncClient{err: errors.New("api unavailable")}
	syncMyChatMember(context.Background(), failing, update, logger)

	for memberType, want := range map[models.ChatMemberType]string{
		models.ChatMemberTypeOwner:         "administrator",
		models.ChatMemberTypeAdministrator: "administrator",
		models.ChatMemberTypeMember:        "member",
		models.ChatMemberTypeRestricted:    "member",
		models.ChatMemberTypeLeft:          "left",
		models.ChatMemberTypeBanned:        "kicked",
	} {
		if got := mapTelegramBotStatus(memberType); got != want {
			t.Fatalf("mapTelegramBotStatus(%q) = %q, want %q", memberType, got, want)
		}
	}

	private := &models.ChatMemberUpdated{
		Chat:          models.Chat{ID: 42, Type: models.ChatTypePrivate},
		NewChatMember: models.ChatMember{Type: models.ChatMemberTypeMember},
	}
	if _, ok := syncRequestFromChatMember(private); ok {
		t.Fatal("private chat updates must be ignored")
	}

	called := false
	guard := ChatScopeGuard(logger, 0, 999)(func(context.Context, *bot.Bot, *models.Update) {
		called = true
	})
	guard(context.Background(), nil, &models.Update{ID: 1, MyChatMember: update})
	if !called {
		t.Fatal("ChatScopeGuard must pass my_chat_member updates to the service handler")
	}

	// /survey is private-only: ordinary groups accept only /servers.
	surveyGroup := privateUpdate("/survey")
	surveyGroup.Message.Chat = models.Chat{ID: -100500, Type: models.ChatTypeSupergroup}
	called = false
	guard(context.Background(), nil, surveyGroup)
	if called {
		t.Fatal("ChatScopeGuard must ignore /survey in groups")
	}
}
