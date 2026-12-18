package handlers

import (
	"context"
	"fmt"
	"io"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

type fakeFileDownloader struct {
	mu    sync.Mutex
	files map[string]string
	err   error
	calls []string
	maxes []int64
}

func (f *fakeFileDownloader) DownloadFile(
	_ context.Context,
	fileID string,
	maxBytes int64,
) (io.ReadCloser, error) {
	f.mu.Lock()
	f.calls = append(f.calls, fileID)
	f.maxes = append(f.maxes, maxBytes)
	err := f.err
	data, ok := f.files[fileID]
	f.mu.Unlock()
	if err != nil {
		return nil, err
	}
	if !ok {
		return nil, fmt.Errorf("fake downloader has no file %q", fileID)
	}
	return io.NopCloser(strings.NewReader(data)), nil
}

func (f *fakeFileDownloader) snapshotCalls() ([]string, []int64) {
	f.mu.Lock()
	defer f.mu.Unlock()
	return append([]string(nil), f.calls...), append([]int64(nil), f.maxes...)
}

func newAdminTestHandler(
	t *testing.T,
) (*Handler, *fakeAPI, *fakeMessenger, *fakeObserver, *fakeFileDownloader) {
	t.Helper()
	handler, apiClient, messenger, observer := newTestHandler()
	downloader := &fakeFileDownloader{files: map[string]string{}}
	handler.ConfigureAdmin(10*time.Minute, downloader)
	t.Cleanup(handler.Close)
	return handler, apiClient, messenger, observer, downloader
}

func fixAdminClock(handler *Handler) time.Time {
	now := time.Date(2026, 12, 16, 12, 34, 56, 0, time.UTC)
	handler.now = func() time.Time { return now }
	return now
}

func updateWithPhoto(fileID string, size int) *models.Update {
	update := updateWithText("")
	update.Message.Photo = []models.PhotoSize{{
		FileID:   fileID,
		FileSize: size,
		Width:    1920,
		Height:   1080,
	}}
	return update
}

func updateWithDocument(fileID, fileName string, size int64) *models.Update {
	update := updateWithText("")
	update.Message.Document = &models.Document{
		FileID:   fileID,
		FileName: fileName,
		FileSize: size,
	}
	return update
}

func updateInGroup(text string) *models.Update {
	update := updateWithText(text)
	update.Message.Chat = models.Chat{ID: -100777, Type: models.ChatTypeSupergroup}
	return update
}

func latestSent(t *testing.T, messenger *fakeMessenger) sentMessage {
	t.Helper()
	if len(messenger.messages) == 0 {
		t.Fatal("expected at least one sent message")
	}
	return messenger.messages[len(messenger.messages)-1]
}

func requireAdminEvent(t *testing.T, observer *fakeObserver, action, result string) {
	t.Helper()
	for i := len(observer.adminEvents) - 1; i >= 0; i-- {
		event := observer.adminEvents[i]
		if event.action == action && event.result == result {
			return
		}
	}
	t.Fatalf("admin event %s/%s missing from %+v", action, result, observer.adminEvents)
}

func standardAdminCard() *api.AdminUserCard {
	return &api.AdminUserCard{
		UserID:         42,
		Username:       "steve",
		RealName:       "Steve",
		UUID:           "uuid-42",
		Role:           "user",
		RegisteredAt:   1797000000,
		LastLoginAt:    int64Ptr(1797429600),
		PlayTime:       151500,
		Murders:        18,
		Deaths:         7,
		TotalBansCount: 1,
		CanBan:         true,
		CanUnban:       false,
	}
}

func advanceBanToConfirm(
	t *testing.T,
	handler *Handler,
	apiClient *fakeAPI,
	reason string,
) {
	t.Helper()
	ctx := context.Background()
	apiClient.adminUserCard = standardAdminCard()
	start := handler.HandleAdminUserCallback(ctx, 123, "ban", "42")
	if start.Result != "success" || !strings.Contains(start.Text, "Шаг 2 из 5") {
		t.Fatalf("ban start screen = %+v", start)
	}
	duration := handler.HandleAdminBanCallback(ctx, 123, "dur", "24h")
	if duration.Result != "success" || !strings.Contains(duration.Text, "Шаг 3 из 5") {
		t.Fatalf("ban reason prompt = %+v", duration)
	}
	handler.Default(ctx, nil, updateWithText(reason))
	handler.Default(ctx, nil, updateWithPhoto("photo-1", 1024))
	done := handler.HandleAdminBanCallback(ctx, 123, "done_files", "")
	if done.Result != "success" || !strings.Contains(done.Text, "Подтверждение блокировки") {
		t.Fatalf("ban confirm screen = %+v", done)
	}
}
