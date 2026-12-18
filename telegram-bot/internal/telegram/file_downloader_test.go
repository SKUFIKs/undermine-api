package telegram

import (
	"context"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"testing"

	"github.com/go-telegram/bot"
)

func TestBotMessenger_DownloadFileStreamsAndRedactsToken(t *testing.T) {
	t.Parallel()

	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/bot123:test/getFile":
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"ok":true,"result":{"file_id":"f1","file_unique_id":"u1","file_size":5,"file_path":"documents/proof.txt"}}`))
		case "/file/bot123:test/documents/proof.txt":
			_, _ = w.Write([]byte("hello"))
		default:
			http.NotFound(w, r)
		}
	}))
	defer server.Close()

	sdkBot, err := bot.New("123:test", bot.WithSkipGetMe(), bot.WithServerURL(server.URL))
	if err != nil {
		t.Fatalf("bot.New: %v", err)
	}
	messenger := &botMessenger{bot: sdkBot, token: "123:test", fileClient: server.Client()}

	reader, err := messenger.DownloadFile(context.Background(), "f1", 10)
	if err != nil {
		t.Fatalf("DownloadFile: %v", err)
	}
	data, err := io.ReadAll(reader)
	_ = reader.Close()
	if err != nil || string(data) != "hello" {
		t.Fatalf("downloaded data = %q err=%v", data, err)
	}

	reader, err = messenger.DownloadFile(context.Background(), "f1", 4)
	if err != nil {
		t.Fatalf("DownloadFile limit setup: %v", err)
	}
	_, err = io.ReadAll(reader)
	_ = reader.Close()
	if err == nil || !strings.Contains(err.Error(), "exceeds 4 bytes") {
		t.Fatalf("expected size limit error, got %v", err)
	}

	// A transport error that includes the tokenized URL must be redacted.
	leakyTransport := roundTripFunc(func(req *http.Request) (*http.Response, error) {
		return nil, &url.Error{Op: http.MethodGet, URL: req.URL.String(), Err: errors.New("boom")}
	})
	sdkBot2, err := bot.New("123:test", bot.WithSkipGetMe(), bot.WithServerURL(server.URL))
	if err != nil {
		t.Fatalf("bot.New: %v", err)
	}
	leaky := &botMessenger{
		bot:        sdkBot2,
		token:      "123:test",
		fileClient: &http.Client{Transport: leakyTransport},
	}
	_, err = leaky.DownloadFile(context.Background(), "f1", 10)
	if err == nil {
		t.Fatal("expected transport error")
	}
	if strings.Contains(err.Error(), "123:test") {
		t.Fatalf("token leaked in error: %v", err)
	}
	if !strings.Contains(err.Error(), "[redacted]") {
		t.Fatalf("error did not contain redaction marker: %v", err)
	}
}

type roundTripFunc func(*http.Request) (*http.Response, error)

func (f roundTripFunc) RoundTrip(request *http.Request) (*http.Response, error) {
	return f(request)
}
