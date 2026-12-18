package telegram

import (
	"bytes"
	"context"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/go-telegram/bot"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/captcha"
)

type captchaAdapterTestProvider struct {
	mu        sync.Mutex
	fileIDs   map[string]string
	openCount int
	photo     []byte
}

func (p *captchaAdapterTestProvider) NewChallenge(string) (captcha.Challenge, error) {
	return captcha.Challenge{}, errors.New("not used")
}

func (p *captchaAdapterTestProvider) OpenPhoto(string) (io.ReadCloser, error) {
	p.mu.Lock()
	defer p.mu.Unlock()
	p.openCount++
	return io.NopCloser(bytes.NewReader(p.photo)), nil
}

func (p *captchaAdapterTestProvider) GetFileID(path string) (string, bool) {
	p.mu.Lock()
	defer p.mu.Unlock()
	fileID, ok := p.fileIDs[path]
	return fileID, ok
}

func (p *captchaAdapterTestProvider) SetFileID(path, fileID string) {
	p.mu.Lock()
	defer p.mu.Unlock()
	p.fileIDs[path] = fileID
}

func (p *captchaAdapterTestProvider) DeleteFileID(path string) {
	p.mu.Lock()
	defer p.mu.Unlock()
	delete(p.fileIDs, path)
}

type captchaPhotoRequest struct {
	photoValue   string
	uploadedName string
	uploadedSize int
}

func TestCaptchaAdapterCachesFileIDAndFallsBackToDiskUpload(t *testing.T) {
	t.Parallel()

	const photoPath = "n01440764/photo.JPEG"
	photoBytes := []byte("test-jpeg-bytes")
	provider := &captchaAdapterTestProvider{
		fileIDs: make(map[string]string),
		photo:   photoBytes,
	}

	var calls atomic.Int32
	var mu sync.Mutex
	requests := make([]captchaPhotoRequest, 0, 3)
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !strings.HasSuffix(r.URL.Path, "/sendPhoto") {
			http.NotFound(w, r)
			return
		}
		call := calls.Add(1)
		if err := r.ParseMultipartForm(1 << 20); err != nil {
			http.Error(w, err.Error(), http.StatusBadRequest)
			return
		}
		record := captchaPhotoRequest{photoValue: r.FormValue("photo")}
		if files := r.MultipartForm.File["photo"]; len(files) > 0 {
			file, err := files[0].Open()
			if err == nil {
				data, _ := io.ReadAll(file)
				_ = file.Close()
				record.uploadedName = files[0].Filename
				record.uploadedSize = len(data)
			}
		}
		mu.Lock()
		requests = append(requests, record)
		mu.Unlock()

		w.Header().Set("Content-Type", "application/json")
		switch call {
		case 1:
			_, _ = w.Write([]byte(`{"ok":true,"result":{"message_id":41,"date":0,"chat":{"id":555,"type":"private"},"photo":[{"file_id":"cached-file-id","file_unique_id":"unique-1","width":320,"height":320}]}}`))
		case 2:
			_, _ = w.Write([]byte(`{"ok":false,"error_code":400,"description":"Bad Request: wrong file identifier/HTTP URL specified"}`))
		default:
			_, _ = w.Write([]byte(`{"ok":true,"result":{"message_id":42,"date":0,"chat":{"id":555,"type":"private"},"photo":[{"file_id":"new-file-id","file_unique_id":"unique-2","width":320,"height":320}]}}`))
		}
	}))
	t.Cleanup(server.Close)

	sdkBot, err := bot.New(
		"123:test-token",
		bot.WithServerURL(server.URL),
		bot.WithSkipGetMe(),
	)
	if err != nil {
		t.Fatalf("bot.New: %v", err)
	}
	adapter := newCaptchaTelegramAdapter(sdkBot, provider, "123:test-token", discardLogger())
	ctx := context.Background()

	messageID, err := adapter.SendPhoto(ctx, 555, photoPath, "caption", nil)
	if err != nil {
		t.Fatalf("first SendPhoto: %v", err)
	}
	if messageID != 41 {
		t.Fatalf("first message id = %d, want 41", messageID)
	}
	if fileID, ok := provider.GetFileID(photoPath); !ok || fileID != "cached-file-id" {
		t.Fatalf("cached file_id = (%q, %v), want cached-file-id", fileID, ok)
	}

	messageID, err = adapter.SendPhoto(ctx, 555, photoPath, "caption", nil)
	if err != nil {
		t.Fatalf("second SendPhoto: %v", err)
	}
	if messageID != 42 {
		t.Fatalf("second message id = %d, want 42", messageID)
	}
	if fileID, ok := provider.GetFileID(photoPath); !ok || fileID != "new-file-id" {
		t.Fatalf("replacement file_id = (%q, %v), want new-file-id", fileID, ok)
	}
	if calls.Load() != 3 {
		t.Fatalf("Telegram requests = %d, want 3", calls.Load())
	}

	provider.mu.Lock()
	openCount := provider.openCount
	provider.mu.Unlock()
	if openCount != 2 {
		t.Fatalf("OpenPhoto calls = %d, want 2 (initial upload and invalid-cache fallback)", openCount)
	}

	mu.Lock()
	defer mu.Unlock()
	if len(requests) != 3 {
		t.Fatalf("recorded requests = %d, want 3", len(requests))
	}
	if requests[0].uploadedName != "photo.JPEG" || requests[0].uploadedSize != len(photoBytes) {
		t.Fatalf("first request = %+v, want uploaded disk photo", requests[0])
	}
	if requests[1].photoValue != "cached-file-id" || requests[1].uploadedName != "" {
		t.Fatalf("second request = %+v, want cached file_id", requests[1])
	}
	if requests[2].uploadedName != "photo.JPEG" || requests[2].uploadedSize != len(photoBytes) {
		t.Fatalf("third request = %+v, want fallback disk upload", requests[2])
	}
}

func TestCaptchaAdapterEditPhotoFallsBackWhenCachedFileIDInvalid(t *testing.T) {
	t.Parallel()

	const photoPath = "n01440764/photo.JPEG"
	photoBytes := []byte("edited-jpeg-bytes")
	provider := &captchaAdapterTestProvider{
		fileIDs: map[string]string{photoPath: "stale-file-id"},
		photo:   photoBytes,
	}

	type editRequest struct {
		mediaJSON    string
		uploadedName string
		uploadedSize int
	}
	var calls atomic.Int32
	var mu sync.Mutex
	requests := make([]editRequest, 0, 2)
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !strings.HasSuffix(r.URL.Path, "/editMessageMedia") {
			http.NotFound(w, r)
			return
		}
		call := calls.Add(1)
		if err := r.ParseMultipartForm(1 << 20); err != nil {
			http.Error(w, err.Error(), http.StatusBadRequest)
			return
		}
		record := editRequest{mediaJSON: r.FormValue("media")}
		if files := r.MultipartForm.File["photo.JPEG"]; len(files) > 0 {
			file, err := files[0].Open()
			if err == nil {
				data, _ := io.ReadAll(file)
				_ = file.Close()
				record.uploadedName = files[0].Filename
				record.uploadedSize = len(data)
			}
		}
		mu.Lock()
		requests = append(requests, record)
		mu.Unlock()

		w.Header().Set("Content-Type", "application/json")
		if call == 1 {
			_, _ = w.Write([]byte(`{"ok":false,"error_code":400,"description":"Bad Request: wrong file identifier/HTTP URL specified"}`))
			return
		}
		_, _ = w.Write([]byte(`{"ok":true,"result":{"message_id":77,"date":0,"chat":{"id":555,"type":"private"},"photo":[{"file_id":"edited-file-id","file_unique_id":"edited-unique","width":320,"height":320}]}}`))
	}))
	t.Cleanup(server.Close)

	sdkBot, err := bot.New(
		"123:test-token",
		bot.WithServerURL(server.URL),
		bot.WithSkipGetMe(),
	)
	if err != nil {
		t.Fatalf("bot.New: %v", err)
	}
	adapter := newCaptchaTelegramAdapter(sdkBot, provider, "123:test-token", discardLogger())
	if err := adapter.EditPhoto(
		context.Background(), 555, 77, photoPath, "new caption", nil); err != nil {
		t.Fatalf("EditPhoto: %v", err)
	}

	if calls.Load() != 2 {
		t.Fatalf("Telegram requests = %d, want 2", calls.Load())
	}
	if fileID, ok := provider.GetFileID(photoPath); !ok || fileID != "edited-file-id" {
		t.Fatalf("cached file_id = (%q, %v), want edited-file-id", fileID, ok)
	}
	provider.mu.Lock()
	openCount := provider.openCount
	provider.mu.Unlock()
	if openCount != 1 {
		t.Fatalf("OpenPhoto calls = %d, want 1", openCount)
	}

	mu.Lock()
	defer mu.Unlock()
	if len(requests) != 2 ||
		!strings.Contains(requests[0].mediaJSON, "stale-file-id") ||
		requests[0].uploadedName != "" {
		t.Fatalf("first edit request = %+v, want cached stale file_id", requests)
	}
	if requests[1].uploadedName != "photo.JPEG" ||
		requests[1].uploadedSize != len(photoBytes) ||
		!strings.Contains(requests[1].mediaJSON, "attach://photo.JPEG") {
		t.Fatalf("second edit request = %+v, want disk upload fallback", requests[1])
	}
}

func TestCaptchaTelegramRetryStopsWhenContextIsCanceled(t *testing.T) {
	t.Parallel()

	var calls atomic.Int32
	firstCall := make(chan struct{})
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()

	done := make(chan error, 1)
	go func() {
		done <- retryTelegram(ctx, func() error {
			if calls.Add(1) == 1 {
				close(firstCall)
				return &bot.TooManyRequestsError{
					Message:    "Too Many Requests",
					RetryAfter: 30,
				}
			}
			return nil
		})
	}()

	select {
	case <-firstCall:
	case <-time.After(2 * time.Second):
		t.Fatal("first request was not sent")
	}
	cancel()

	select {
	case err := <-done:
		if !errors.Is(err, context.Canceled) {
			t.Fatalf("retryTelegram error = %v, want context.Canceled", err)
		}
	case <-time.After(time.Second):
		t.Fatal("retryTelegram did not stop after context cancellation")
	}
	if calls.Load() != 1 {
		t.Fatalf("requests = %d, want 1 before cancellation", calls.Load())
	}
}

func TestIsInvalidFileIDError(t *testing.T) {
	t.Parallel()

	for _, err := range []error{
		errors.New("Bad Request: wrong file identifier/HTTP URL specified"),
		errors.New("Bad Request: file_id is invalid"),
		errors.New("BAD REQUEST: file_reference expired"),
	} {
		if !isInvalidFileIDError(err) {
			t.Fatalf("isInvalidFileIDError(%v) = false, want true", err)
		}
	}
	for _, err := range []error{
		nil,
		errors.New("Bad Request: message to edit not found"),
		context.Canceled,
	} {
		if isInvalidFileIDError(err) {
			t.Fatalf("isInvalidFileIDError(%v) = true, want false", err)
		}
	}
}
