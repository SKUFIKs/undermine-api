package telegram

import (
	"testing"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/telegram/handlers"
)

func TestBotMessengerForceReplyInSupportGroupAppliesToAllAdmins(t *testing.T) {
	t.Parallel()

	messenger := &botMessenger{}
	params := messenger.optionsParams(-100500, handlers.SupportMessageOptions{
		ThreadID:         55,
		ReplyToMessageID: 42,
		ForceReply:       true,
	})

	reply, ok := params.ReplyMarkup.(*models.ForceReply)
	if !ok {
		t.Fatalf("ReplyMarkup = %T, want *models.ForceReply", params.ReplyMarkup)
	}
	if !reply.ForceReply {
		t.Fatal("ForceReply flag must be enabled")
	}
	if reply.Selective {
		t.Fatal("selective ForceReply does not target group admins when replying to the bot's own card")
	}
	if params.MessageThreadID != 55 || params.ReplyParameters == nil || params.ReplyParameters.MessageID != 42 {
		t.Fatalf("prompt parameters = %+v", params)
	}
}

func TestGroupBotCommandsOnlyExposeServers(t *testing.T) {
	t.Parallel()

	commands := groupBotCommands()
	if len(commands) != 1 || commands[0].Command != "servers" {
		t.Fatalf("group bot commands = %+v, want only /servers", commands)
	}
}
