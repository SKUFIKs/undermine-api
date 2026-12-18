package notifications

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/metrics"
)

func TestWorker_RunUpdatesHeartbeatOnEmptyPollAndLeaseError(t *testing.T) {
	t.Parallel()

	var nowUnix atomic.Int64
	nowUnix.Store(1_700_000_000)

	ctx, cancel := context.WithCancel(context.Background())
	apiClient := &fakeWorkerAPI{
		leaseErrs: []error{errors.New("temporary API error")},
	}
	apiClient.onLease = func(call int) {
		if call == 1 {
			nowUnix.Store(1_700_000_100)
			return
		}
		if call == 2 {
			cancel()
		}
	}
	collector := metrics.New()
	worker := NewWorker(
		apiClient, HTMLRenderer{}, &fakeWorkerLimiter{}, &fakeWorkerSender{}, collector,
		slog.New(slog.NewTextHandler(io.Discard, nil)), 5*time.Millisecond, 20,
	)
	worker.now = func() time.Time { return time.Unix(nowUnix.Load(), 0) }

	done := make(chan struct{})
	go func() {
		worker.Run(ctx)
		close(done)
	}()
	select {
	case <-done:
	case <-time.After(time.Second):
		t.Fatal("worker did not stop after lease error and cancellation")
	}

	recorder := httptest.NewRecorder()
	collector.Handler().ServeHTTP(recorder, httptest.NewRequest(http.MethodGet, "/metrics", nil))
	body := recorder.Body.String()
	if !strings.Contains(body, "undermine_tg_bot_notifications_worker_enabled 1") {
		t.Fatalf("worker enabled gauge missing or not 1:\n%s", body)
	}
	found := false
	for _, line := range strings.Split(body, "\n") {
		if strings.HasPrefix(line, "undermine_tg_bot_notifications_worker_last_heartbeat_timestamp_seconds ") {
			found = true
			value := strings.TrimSpace(strings.TrimPrefix(line,
				"undermine_tg_bot_notifications_worker_last_heartbeat_timestamp_seconds "))
			parsed, err := strconv.ParseFloat(value, 64)
			if err != nil {
				t.Fatalf("parse heartbeat %q: %v", value, err)
			}
			if int64(parsed) != 1_700_000_100 {
				t.Fatalf("heartbeat = %v, want 1700000100", parsed)
			}
		}
	}
	if !found {
		t.Fatalf("heartbeat metric missing:\n%s", body)
	}
}

type fakeWorkerLimiter struct {
	calls []int64
}

func (f *fakeWorkerLimiter) Wait(_ context.Context, chatID int64) error {
	f.calls = append(f.calls, chatID)
	return nil
}

type fakeWorkerSender struct {
	outcomes []SendOutcome
	calls    []int64
	threads  []int
	markups  []*models.InlineKeyboardMarkup
	cancel   context.CancelFunc
}

func (f *fakeWorkerSender) Send(
	_ context.Context,
	chatID int64,
	threadID int,
	_ string,
	replyMarkup *models.InlineKeyboardMarkup,
) SendOutcome {
	f.calls = append(f.calls, chatID)
	f.threads = append(f.threads, threadID)
	f.markups = append(f.markups, replyMarkup)
	outcome := SendOutcome{Outcome: "sent"}
	if len(f.outcomes) > 0 {
		outcome = f.outcomes[0]
		f.outcomes = f.outcomes[1:]
	}
	if f.cancel != nil {
		f.cancel()
	}
	return outcome
}

type fakeWorkerAPI struct {
	mu         sync.Mutex
	responses  []*api.LeaseNotificationsResponse
	leaseErrs  []error
	leaseCalls int
	acked      [][]api.NotificationAckResult
	ackCtxErrs []error
	onLease    func(call int)
}

func (f *fakeWorkerAPI) LeaseNotifications(_ context.Context, _, _ int) (*api.LeaseNotificationsResponse, error) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.leaseCalls++
	if f.onLease != nil {
		f.onLease(f.leaseCalls)
	}
	if len(f.leaseErrs) > 0 {
		err := f.leaseErrs[0]
		f.leaseErrs = f.leaseErrs[1:]
		return nil, err
	}
	if len(f.responses) == 0 {
		return &api.LeaseNotificationsResponse{}, nil
	}
	response := f.responses[0]
	f.responses = f.responses[1:]
	return response, nil
}

func (f *fakeWorkerAPI) AckNotifications(ctx context.Context, results []api.NotificationAckResult) (*api.AckNotificationsResponse, error) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.ackCtxErrs = append(f.ackCtxErrs, ctx.Err())
	f.acked = append(f.acked, append([]api.NotificationAckResult(nil), results...))
	return &api.AckNotificationsResponse{Processed: len(results)}, nil
}

func TestWorker_ProcessBatchOutcomesAckAndMetrics(t *testing.T) {
	t.Parallel()

	now := time.Date(2026, 12, 16, 14, 5, 0, 0, time.UTC)
	items := []api.NotificationItem{
		{
			ID: 1, ChatID: 101, EventType: "unknown.event",
			Payload: json.RawMessage(`{}`), CreatedAt: now.Add(-5 * time.Second),
		},
		{
			ID: 2, ChatID: 101, EventType: "auth.password_changed",
			Payload:   json.RawMessage(`{"username":"steve","realName":"Steve","initiatedBy":"self","occurredAt":1797429900}`),
			CreatedAt: now.Add(-5 * time.Second),
		},
		{
			ID: 3, ChatID: 101, EventType: "server.down",
			Payload:   json.RawMessage(`{"serverId":1,"serverName":"Main","address":"127.0.0.1","occurredAt":1797429900}`),
			CreatedAt: now.Add(-5 * time.Second),
		},
		{
			ID: 4, ChatID: -100500, EventType: "server.up",
			Payload:   json.RawMessage(`{"serverId":1,"serverName":"Main","downtimeSeconds":60,"latencyMs":20,"occurredAt":1797429900}`),
			CreatedAt: now.Add(-5 * time.Second),
		},
		{
			ID: 5, ChatID: 102, EventType: "build.failed",
			Payload:   json.RawMessage(`{"buildId":48,"name":"Tech Pack","mcVersion":"1.21.1","loaderType":"neoforge","attempts":3,"error":"boom","occurredAt":1797429900}`),
			CreatedAt: now.Add(-5 * time.Second),
		},
	}

	apiClient := &fakeWorkerAPI{}
	limiter := &fakeWorkerLimiter{}
	sender := &fakeWorkerSender{outcomes: []SendOutcome{
		{Outcome: "sent"},
		{Outcome: "retry", RetryAfterSeconds: 7, ErrorCode: "telegram_429"},
		{Outcome: "blocked", ErrorCode: "bot_blocked_by_user"},
		{Outcome: "failed", ErrorCode: "telegram_400"},
	}}
	collector := metrics.New()
	worker := NewWorker(
		apiClient, HTMLRenderer{}, limiter, sender, collector,
		slog.New(slog.NewTextHandler(io.Discard, nil)), time.Second, 20,
	)
	worker.now = func() time.Time { return now }

	worker.processBatch(context.Background(), items)

	if len(apiClient.acked) != 1 {
		t.Fatalf("ack calls = %d, want 1", len(apiClient.acked))
	}
	results := apiClient.acked[0]
	if len(results) != 5 {
		t.Fatalf("ack results = %+v", results)
	}
	if results[0].ID != 1 || results[0].Outcome != "failed" || results[0].Error != "unknown_event" {
		t.Fatalf("unknown event result = %+v", results[0])
	}
	if results[1].Outcome != "sent" {
		t.Fatalf("sent result = %+v", results[1])
	}
	if results[2].Outcome != "retry" || results[2].RetryAfterSeconds != 7 || results[2].Error != "telegram_429" {
		t.Fatalf("retry result = %+v", results[2])
	}
	if results[3].Outcome != "blocked" || results[3].Error != "bot_blocked_by_user" {
		t.Fatalf("blocked result = %+v", results[3])
	}
	if results[4].Outcome != "failed" || results[4].Error != "telegram_400" {
		t.Fatalf("failed result = %+v", results[4])
	}
	if len(sender.calls) != 4 {
		t.Fatalf("sender calls = %v", sender.calls)
	}
	if len(limiter.calls) != 4 || limiter.calls[0] != 101 || limiter.calls[2] != -100500 {
		t.Fatalf("limiter calls = %v", limiter.calls)
	}

	recorder := httptest.NewRecorder()
	collector.Handler().ServeHTTP(recorder, httptest.NewRequest(http.MethodGet, "/metrics", nil))
	body := recorder.Body.String()
	for _, want := range []string{
		`undermine_tg_bot_notifications_total`,
		`event_type="unknown"`,
		`event_type="auth.password_changed",result="sent"`,
		`event_type="server.down",result="retry"`,
		`event_type="server.up",result="blocked"`,
		`event_type="build.failed",result="failed"`,
		`undermine_tg_bot_notification_lag_seconds_count 4`,
	} {
		if !strings.Contains(body, want) {
			t.Fatalf("metrics missing %q:\n%s", want, body)
		}
	}
	if strings.Contains(body, "unknown.event") {
		t.Fatalf("unbounded event type leaked into metrics:\n%s", body)
	}
}

func TestWorker_ShutdownAcksSentMessagesWithBackgroundContext(t *testing.T) {
	t.Parallel()

	ctx, cancel := context.WithCancel(context.Background())
	sender := &fakeWorkerSender{cancel: cancel}
	apiClient := &fakeWorkerAPI{}
	collector := metrics.New()
	worker := NewWorker(
		apiClient, HTMLRenderer{}, &fakeWorkerLimiter{}, sender, collector,
		slog.New(slog.NewTextHandler(io.Discard, nil)), time.Second, 20,
	)

	items := []api.NotificationItem{
		{
			ID: 10, ChatID: 101, EventType: "auth.password_changed",
			Payload:   json.RawMessage(`{"username":"steve","realName":"Steve","initiatedBy":"self","occurredAt":1797429900}`),
			CreatedAt: time.Now().Add(-time.Second),
		},
		{
			ID: 11, ChatID: 101, EventType: "auth.password_changed",
			Payload:   json.RawMessage(`{"username":"steve","realName":"Steve","initiatedBy":"self","occurredAt":1797429900}`),
			CreatedAt: time.Now().Add(-time.Second),
		},
	}

	worker.processBatch(ctx, items)

	if len(apiClient.acked) != 1 || len(apiClient.acked[0]) != 1 || apiClient.acked[0][0].ID != 10 ||
		apiClient.acked[0][0].Outcome != "sent" {
		t.Fatalf("ack after shutdown = %+v", apiClient.acked)
	}
	if len(apiClient.ackCtxErrs) != 1 || apiClient.ackCtxErrs[0] != nil {
		t.Fatalf("ack context must not be canceled: %v", apiClient.ackCtxErrs)
	}
}

func TestWorker_RunPollsEmptyQueueAndImmediatelyLoopsAfterNonEmptyBatch(t *testing.T) {
	t.Parallel()

	now := time.Now()
	apiClient := &fakeWorkerAPI{
		responses: []*api.LeaseNotificationsResponse{
			{Items: []api.NotificationItem{{
				ID: 1, ChatID: 101, EventType: "auth.password_changed",
				Payload:   json.RawMessage(`{"username":"steve","realName":"Steve","initiatedBy":"self","occurredAt":1797429900}`),
				CreatedAt: now,
			}}},
			{Items: nil},
		},
	}
	ctx, cancel := context.WithCancel(context.Background())
	apiClient.onLease = func(call int) {
		if call == 2 {
			cancel()
		}
	}
	sender := &fakeWorkerSender{}
	worker := NewWorker(
		apiClient, HTMLRenderer{}, &fakeWorkerLimiter{}, sender, metrics.New(),
		slog.New(slog.NewTextHandler(io.Discard, nil)), 5*time.Second, 20,
	)

	done := make(chan struct{})
	started := time.Now()
	go func() {
		worker.Run(ctx)
		close(done)
	}()

	select {
	case <-done:
	case <-time.After(time.Second):
		t.Fatal("worker did not stop after cancellation")
	}
	if elapsed := time.Since(started); elapsed > time.Second {
		t.Fatalf("worker waited for poll after non-empty batch: %v", elapsed)
	}
	if apiClient.leaseCalls != 2 || len(apiClient.acked) != 1 {
		t.Fatalf("lease calls=%d ack=%+v", apiClient.leaseCalls, apiClient.acked)
	}
}

func TestWorker_LeaseErrorLogsAndContinuesPollingUntilCanceled(t *testing.T) {
	t.Parallel()

	ctx, cancel := context.WithCancel(context.Background())
	apiClient := &fakeWorkerAPI{leaseErrs: []error{errors.New("temporary API error")}}
	apiClient.onLease = func(call int) {
		if call >= 2 {
			cancel()
		}
	}
	worker := NewWorker(
		apiClient, HTMLRenderer{}, &fakeWorkerLimiter{}, &fakeWorkerSender{}, metrics.New(),
		slog.New(slog.NewTextHandler(io.Discard, nil)), 5*time.Millisecond, 20,
	)
	done := make(chan struct{})
	go func() {
		worker.Run(ctx)
		close(done)
	}()
	select {
	case <-done:
	case <-time.After(time.Second):
		t.Fatal("worker did not stop after lease error and cancellation")
	}
}
